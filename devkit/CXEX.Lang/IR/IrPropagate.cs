// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System;
using System.Collections.Generic;
using System.Linq;

namespace CXEX.Lang.IR;

/* Constant and copy propagation and dead code (roadmap 2.8a′4c,
 * docs/language/CX_X_CODEGEN.md §3.4 and §5). An IR pass: it runs between the
 * lowering and the back end, in both compilers (os/xc/irprop.xfxn is its port,
 * held to this by the Differential tests). `cxk ir` prints the IR before it,
 * `cxk ir --propagate` after; `--no-propagate` on `asm` and `compile` turns it
 * off (§2 rule 4).
 *
 * A function is rewritten in rounds until a round changes nothing. Each round:
 *
 *   1. A slot is "private" when every mention of its address is a load's or a
 *      store's address: nothing else can read or write it. The value of a
 *      private slot is known after a store to it (the value stored) or a load
 *      from it (the loaded register), until the block ends; a load of the same
 *      type is then that value. A private slot stored exactly once in the
 *      whole function, in the entry block, which nothing jumps back to, holds
 *      that value in every other block too (the entry runs whole before any
 *      of them; the value is a constant or a register defined in the entry).
 *   2. An operation whose operands are all constants is folded, for types of
 *      up to 64 bits (not ptr or i128); a divide or remainder by zero, or a
 *      signed one by -1, is left to the back end, which traps or wraps.
 *   3. A `brif` or a `switch` on a constant becomes a `br`, and the blocks no
 *      longer reached are dropped and the rest renumbered, as the lowering
 *      does.
 *   4. Dead code goes: an instruction with no effect whose result is unused,
 *      a store to a private slot that is overwritten in the same block before
 *      anything reads it, and every store to a private slot nothing loads.
 *
 * Every change removes an instruction or a branch, so the rounds end. What is
 * not done: memory other than private slots (a load through a pointer may be
 * a device register), the slots themselves (an unused one stays declared), and
 * algebra on non-constants. Ties and orders are the blocks' and instructions'
 * own, so the result is the same to the byte in both compilers. */
public static class IrPropagate
{
    public static void Run(IrModule m)
    {
        foreach (var f in m.Functions)
            if (!f.IsExtern) Run(f);
    }

    public static void Run(IrFunction f)
    {
        while (Round(f)) { }
    }

    private static bool Round(IrFunction f)
    {
        int nslots = f.Slots.Count;
        bool changed = false;

        // 1. the private slots, and those stored once in an entry nothing jumps back to
        var esc = new bool[nslots];
        var stores = new int[nslots];
        var once = new IrValue?[nslots];
        bool entryReached = false;
        foreach (var b in f.Blocks)
        {
            foreach (var ins in b.Instrs)
            {
                if (ins is IrLoad) continue;
                if (ins is IrStore st)
                {
                    Escape(esc, st.Value);
                    if (st.Addr is IrSlotRef s && b.Id == 0) { stores[s.Id]++; once[s.Id] = st.Value; }
                    else if (st.Addr is IrSlotRef s2) stores[s2.Id] += 2;
                    continue;
                }
                foreach (var v in Operands(ins)) Escape(esc, v);
            }
            foreach (var v in TermOperands(b.Term!)) Escape(esc, v);
            foreach (int t in IrLowering.Successors(b.Term!)) if (t == 0) entryReached = true;
        }
        for (int s = 0; s < nslots; s++)
            if (esc[s] || stores[s] != 1 || entryReached) once[s] = null;

        // 2. the walk: forward, fold, drop the overwritten stores
        var map = new Dictionary<int, IrValue>();
        var known = new IrValue?[nslots];
        var knownAt = Enumerable.Repeat(-1, nslots).ToArray();
        var pend = new int[nslots];
        var pendAt = Enumerable.Repeat(-1, nslots).ToArray();
        bool termsChanged = false;
        for (int bi = 0; bi < f.Blocks.Count; bi++)
        {
            var b = f.Blocks[bi];
            var list = b.Instrs;
            for (int i = 0; i < list.Count; i++)
            {
                var x = Rewrite(list[i], map);
                list[i] = x;
                var k = Fold(x);
                if (k != null) { map[DstOf(x)!.Id] = k; list[i] = null!; changed = true; continue; }
                if (x is IrLoad ld && ld.Addr is IrSlotRef ls && !esc[ls.Id])
                {
                    int s = ls.Id;
                    IrValue? v = knownAt[s] == bi ? known[s] : null;
                    if (v == null && bi != 0 && once[s] != null) v = Resolve(once[s]!, map);
                    if (v != null && TypeOf(v) == ld.Dst.Type) { map[ld.Dst.Id] = v; list[i] = null!; changed = true; continue; }
                    known[s] = ld.Dst; knownAt[s] = bi;
                    pendAt[s] = -1;
                }
                else if (x is IrStore st && st.Addr is IrSlotRef ss && !esc[ss.Id])
                {
                    int s = ss.Id;
                    if (pendAt[s] == bi && TypeOf(((IrStore)list[pend[s]]).Value) == TypeOf(st.Value)) { list[pend[s]] = null!; changed = true; }
                    known[s] = st.Value; knownAt[s] = bi;
                    pend[s] = i; pendAt[s] = bi;
                }
            }
            b.Term = RewriteTerm(b.Term!, map);
            var nt = FoldTerm(b.Term);
            if (nt != null) { b.Term = nt; termsChanged = true; }
        }
        /* A use in a block before the one that defined it, in block order (a
           loop's exit can come first), was rewritten before its definition
           was forwarded: every operand once more. */
        foreach (var b in f.Blocks)
        {
            b.Instrs.RemoveAll(x => x == null);
            for (int i = 0; i < b.Instrs.Count; i++) b.Instrs[i] = Rewrite(b.Instrs[i], map);
            b.Term = RewriteTerm(b.Term!, map);
        }
        if (termsChanged) { IrLowering.PruneAndNumber(f); changed = true; }

        // 3. dead code, last block first, so a chain goes in one sweep
        var uses = new Dictionary<int, int>();
        var loads = new int[nslots];
        foreach (var b in f.Blocks)
        {
            foreach (var ins in b.Instrs)
            {
                foreach (var v in Operands(ins)) Use(uses, v, 1);
                if (ins is IrLoad ld && ld.Addr is IrSlotRef s) loads[s.Id]++;
            }
            foreach (var v in TermOperands(b.Term!)) Use(uses, v, 1);
        }
        for (int bi = f.Blocks.Count - 1; bi >= 0; bi--)
        {
            var list = f.Blocks[bi].Instrs;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                var x = list[i];
                bool dead;
                if (x is IrStore st && st.Addr is IrSlotRef ss) dead = !esc[ss.Id] && loads[ss.Id] == 0;
                else { var d = DstOf(x); dead = d != null && Pure(x) && uses.GetValueOrDefault(d.Id) == 0; }
                if (!dead) continue;
                foreach (var v in Operands(x)) Use(uses, v, -1);
                if (x is IrLoad ld && ld.Addr is IrSlotRef s) loads[s.Id]--;
                list.RemoveAt(i);
                changed = true;
            }
        }
        return changed;
    }

    private static void Escape(bool[] esc, IrValue v)
    {
        if (v is IrSlotRef s) esc[s.Id] = true;
    }

    private static void Use(Dictionary<int, int> uses, IrValue v, int by)
    {
        if (v is IrReg r) uses[r.Id] = uses.GetValueOrDefault(r.Id) + by;
    }

    private static IrValue Resolve(IrValue v, Dictionary<int, IrValue> map)
    {
        while (v is IrReg r && map.TryGetValue(r.Id, out var n)) v = n;
        return v;
    }

    private static IrType TypeOf(IrValue v) => v switch
    {
        IrReg r => r.Type,
        IrConst c => c.Type,
        _ => IrType.Ptr,
    };

    private static IrReg? DstOf(IrInstr x) => x switch
    {
        IrBinary b => b.Dst,
        IrUnary u => u.Dst,
        IrCompare c => c.Dst,
        IrConvert c => c.Dst,
        IrLoad l => l.Dst,
        IrPtrAdd p => p.Dst,
        IrCall c => c.Dst,
        IrSyscall s => s.Dst,
        IrAtomic a => a.Dst,
        IrTlsBase t => t.Dst,
        _ => null,
    };

    /* An instruction that only computes its result: gone when the result is
       unused. A load only from a slot (memory elsewhere may be a device); a
       divide only by a constant that cannot trap. */
    private static bool Pure(IrInstr x) => x switch
    {
        IrBinary b when b.Op is IrBinOp.SDiv or IrBinOp.UDiv or IrBinOp.SRem or IrBinOp.URem =>
            b.B is IrConst c && c.Value != 0
            && (b.Op is IrBinOp.UDiv or IrBinOp.URem || c.Value != IrTypes.Mask(IrTypes.Bits(c.Type, 8))),
        IrBinary or IrUnary or IrCompare or IrConvert or IrPtrAdd or IrTlsBase => true,
        IrLoad l => l.Addr is IrSlotRef,
        _ => false,
    };

    /* Every operand, in the order the printer shows them. */
    private static IEnumerable<IrValue> Operands(IrInstr x)
    {
        switch (x)
        {
            case IrBinary b: yield return b.A; yield return b.B; break;
            case IrUnary u: yield return u.A; break;
            case IrCompare c: yield return c.A; yield return c.B; break;
            case IrConvert c: yield return c.A; break;
            case IrLoad l: yield return l.Addr; break;
            case IrStore s: yield return s.Value; yield return s.Addr; break;
            case IrCopy c: yield return c.Dst; yield return c.Src; break;
            case IrZero z: yield return z.Dst; break;
            case IrPtrAdd p: yield return p.Base; yield return p.Offset; break;
            case IrCall c:
                yield return c.Callee;
                foreach (var a in c.Args) yield return a.Value;
                if (c.AggDst != null) yield return c.AggDst;
                break;
            case IrSyscall s: foreach (var a in s.Args) yield return a; break;
            case IrAtomic a:
                yield return a.Addr;
                if (a.A != null) yield return a.A;
                if (a.B != null) yield return a.B;
                break;
        }
    }

    private static IEnumerable<IrValue> TermOperands(IrTerm t)
    {
        switch (t)
        {
            case IrBranch b: yield return b.Cond; break;
            case IrSwitch s: yield return s.Value; break;
            case IrRet r: if (r.Value != null) yield return r.Value; break;
            case IrRetAgg r: yield return r.Src; break;
        }
    }

    private static IrInstr Rewrite(IrInstr x, Dictionary<int, IrValue> map)
    {
        IrValue V(IrValue v) => Resolve(v, map);
        return x switch
        {
            IrBinary b => b with { A = V(b.A), B = V(b.B) },
            IrUnary u => u with { A = V(u.A) },
            IrCompare c => c with { A = V(c.A), B = V(c.B) },
            IrConvert c => c with { A = V(c.A) },
            IrLoad l => l with { Addr = V(l.Addr) },
            IrStore s => new IrStore(V(s.Value), V(s.Addr)),
            IrCopy c => c with { Dst = V(c.Dst), Src = V(c.Src) },
            IrZero z => z with { Dst = V(z.Dst) },
            IrPtrAdd p => p with { Base = V(p.Base), Offset = V(p.Offset) },
            IrCall c => c with
            {
                Callee = V(c.Callee),
                Args = c.Args.Select(a => a with { Value = V(a.Value) }).ToList(),
                AggDst = c.AggDst == null ? null : V(c.AggDst),
            },
            IrSyscall s => s with { Args = s.Args.Select(V).ToList() },
            IrAtomic a => a with { Addr = V(a.Addr), A = a.A == null ? null : V(a.A), B = a.B == null ? null : V(a.B) },
            _ => x,
        };
    }

    private static IrTerm RewriteTerm(IrTerm t, Dictionary<int, IrValue> map) => t switch
    {
        IrBranch b => b with { Cond = Resolve(b.Cond, map) },
        IrSwitch s => s with { Value = Resolve(s.Value, map) },
        IrRet r => r.Value == null ? r : new IrRet(Resolve(r.Value, map)),
        IrRetAgg r => r with { Src = Resolve(r.Src, map) },
        _ => t,
    };

    private static IrTerm? FoldTerm(IrTerm t)
    {
        if (t is IrBranch b && b.Cond is IrConst c) return new IrJump(c.Value != 0 ? b.Then : b.Else);
        if (t is IrSwitch s && s.Value is IrConst k)
        {
            foreach (var (v, target) in s.Cases)
                if (v == k.Value) return new IrJump(target);
            return new IrJump(s.Default);
        }
        return null;
    }

    // ---- folding ----

    /* The types folded: integers of up to 64 bits; bool too where it is an
       operand of a compare or a conversion. */
    private static bool Small(IrType t) => t is IrType.I8 or IrType.I16 or IrType.I32 or IrType.I64;
    private static bool SmallOrBool(IrType t) => Small(t) || t == IrType.Bool;

    private static ulong Mask(int bits) => bits >= 64 ? ulong.MaxValue : (1UL << bits) - 1;

    /* a, `bits` wide, with its sign bit copied up through 64. */
    private static ulong Sx(ulong a, int bits) =>
        bits >= 64 || ((a >> (bits - 1)) & 1) == 0 ? a : a | ~Mask(bits);

    private static IrConst? Fold(IrInstr x)
    {
        switch (x)
        {
            case IrBinary b when b.A is IrConst ka && b.B is IrConst kb
                                && Small(b.Dst.Type) && Small(ka.Type) && Small(kb.Type):
            {
                int bits = IrTypes.Bits(b.Dst.Type, 8);
                ulong m = Mask(bits), a = (ulong)ka.Value, c = (ulong)kb.Value;
                int sh = (int)(c % (ulong)bits);
                ulong r;
                unchecked
                {
                    switch (b.Op)
                    {
                        case IrBinOp.Add: r = a + c; break;
                        case IrBinOp.Sub: r = a - c; break;
                        case IrBinOp.Mul: r = a * c; break;
                        case IrBinOp.And: r = a & c; break;
                        case IrBinOp.Or: r = a | c; break;
                        case IrBinOp.Xor: r = a ^ c; break;
                        case IrBinOp.Shl: r = a << sh; break;
                        case IrBinOp.LShr: r = a >> sh; break;
                        case IrBinOp.AShr: r = (ulong)((long)Sx(a, bits) >> sh); break;
                        case IrBinOp.UDiv: if (c == 0) return null; r = a / c; break;
                        case IrBinOp.URem: if (c == 0) return null; r = a % c; break;
                        case IrBinOp.SDiv:
                            if (c == 0 || c == m) return null;
                            r = (ulong)((long)Sx(a, bits) / (long)Sx(c, bits)); break;
                        case IrBinOp.SRem:
                            if (c == 0 || c == m) return null;
                            r = (ulong)((long)Sx(a, bits) % (long)Sx(c, bits)); break;
                        default: return null;
                    }
                }
                return new IrConst(b.Dst.Type, r & m);
            }
            case IrUnary u when u.A is IrConst ka && Small(u.Dst.Type) && Small(ka.Type):
            {
                ulong m = Mask(IrTypes.Bits(u.Dst.Type, 8)), a = (ulong)ka.Value;
                ulong r = unchecked(u.Op == IrUnOp.Neg ? 0 - a : ~a);
                return new IrConst(u.Dst.Type, r & m);
            }
            case IrCompare c when c.A is IrConst ka && c.B is IrConst kb && SmallOrBool(ka.Type) && SmallOrBool(kb.Type):
            {
                int bits = IrTypes.Bits(ka.Type, 8);
                ulong a = (ulong)ka.Value, d = (ulong)kb.Value;
                long sa = (long)Sx(a, bits), sd = (long)Sx(d, bits);
                bool r = c.Cc switch
                {
                    IrCmp.Eq => a == d,
                    IrCmp.Ne => a != d,
                    IrCmp.Slt => sa < sd,
                    IrCmp.Sle => sa <= sd,
                    IrCmp.Sgt => sa > sd,
                    IrCmp.Sge => sa >= sd,
                    IrCmp.Ult => a < d,
                    IrCmp.Ule => a <= d,
                    IrCmp.Ugt => a > d,
                    _ => a >= d,
                };
                return new IrConst(IrType.Bool, r ? 1u : 0u);
            }
            case IrConvert v when v.A is IrConst ka && SmallOrBool(ka.Type) && SmallOrBool(v.Dst.Type):
            {
                ulong a = (ulong)ka.Value, m = Mask(IrTypes.Bits(v.Dst.Type, 8));
                switch (v.Kind)
                {
                    case IrConv.Trunc: case IrConv.ZExt: return new IrConst(v.Dst.Type, a & m);
                    case IrConv.SExt:
                        if (ka.Type == IrType.Bool) return null;
                        return new IrConst(v.Dst.Type, Sx(a, IrTypes.Bits(ka.Type, 8)) & m);
                }
                return null;
            }
        }
        return null;
    }
}
