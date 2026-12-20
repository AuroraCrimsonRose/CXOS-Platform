// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using CXEX.Lang.IR;

namespace CXEX.Lang.CodeGen;

/// <summary>
/// The x86-64 back end (roadmap step 6b3): the typed IR (IR.md) to GNU-syntax
/// assembly for the System V AMD64 ABI, which clang assembles and ld.lld
/// links into an ELF64.
///
/// <para>It reads IR.md, never the tree: every decision about width, sign and
/// order was made by the lowering, and all that is left here is choosing
/// instructions. It chooses them the simplest way that is right. Every
/// instruction loads its operands into scratch registers (rax, rcx, rdx,
/// rsi, rdi, r8-r11), works, and puts its result where its value lives: a
/// register when <see cref="AllocateRegs"/> gave it one (a callee-saved one saved
/// in the prologue, given back before each return), else a home in the
/// frame, written once by the instruction that defines it.</para>
///
/// <para>A value narrower than 64 bits is kept in the low bits of its home;
/// the bits above are unspecified, and every instruction that could see them
/// (compare, divide, shift, widen, store) works at the value's own width.</para>
///
/// <para>Calls follow System V, in <see cref="Assign"/> for both sides: six
/// integer registers, an i128 in two of them, an aggregate of up to 16 bytes
/// in one or two (X has no floating point, so every eightbyte is INTEGER), a
/// larger one copied onto the stack; a result in rax (rdx), or for an
/// aggregate over 16 bytes through a pointer the caller passes in rdi.</para>
/// </summary>
public sealed class X64Emitter
{
    private readonly IrModule _m;
    private readonly StringBuilder _o = new();
    private bool _usesDiv128;

    /* As X86Emitter: `compile --object` exports every function and global
       and has no entry point. */
    public bool Library { get; init; }

    /* Enter the kernel through the system page (CX_SYSCALLS_IPC.md §4, §9.5):
       the loader hands _start the base in rsi, _start keeps it in
       __cx_sysbase, and a syscall calls the stub at base + n * 16 with the
       arguments in rdi, rsi, rdx, r10 and r8. Off for a program built
       without the prelude - the Linux host - where it is Linux's own
       `syscall`, with the same registers. */
    public bool SyscallPage { get; init; } = true;
    public const int SyscallStubShift = 4;   // log2 SYSPAGE_STUB_SIZE

    /* The register report (roadmap 2.8a′4c; language/CX_X_CODEGEN.md §3):
       when set, a line per function is appended here as it is emitted:

         fn NAME vregs V regs P spills S reloads R loads L stores T depth D

       V virtual registers given a frame home; P callee-saved registers used;
       S stores to a home and R loads from one; L and T IR loads and stores
       whose address is a frame slot (what §4.1 (b) can allocate); D the
       deepest loop. S, R, L and T are weighted by 8 to the loop depth of the
       block they are in (at most 8^7), so a count inside a loop outweighs one
       outside it. Counted from what is emitted, so the report cannot drift
       from the code. */
    public StringBuilder? Regs { get; init; }

    /* Register allocation (roadmap 2.8a′4c; CX_X_CODEGEN.md §4): on by
       default; off, every value lives in the frame as before the step, so a
       wrong result can be bisected to the allocator (`--no-regalloc`). */
    public bool Allocate { get; init; } = true;

    /* The emitter's local improvements (CX_X_CODEGEN.md §3.5 to 3.7), on by
       default; off (`--no-peephole`), the code is as before them:
         - a fixed copy or clear of up to SmallCopy bytes is movs through rax
           rather than rep movsb / rep stosb (§3.5);
         - + - * & | ^ neg not on a value of 32 bits or fewer work at 32
           bits: the low 32 bits are the same, and the bits above a narrow
           value are unspecified anyway (§3.6);
         - a compare that ends its block, read by nothing but the block's
           brif, leaves its flags for the branch rather than a 0/1 value with
           a home (FindFused); and a brif whose then-block comes next jumps
           to its else-block on the opposite condition (§3.7). */
    public bool Peephole { get; init; } = true;
    private const int SmallCopy = 64;

    /* Results passed on in rax (CX_X_CODEGEN.md §3.9), on by default; off
       (`--no-forward`), every result is put where it lives as before: a
       value of up to 64 bits that only the next instruction reads (or its
       block's terminator, after the last), where that instruction fetches it
       before anything writes rax, is left in rax by the instruction that
       makes it and fetched from there (FindForward). It has no home and no
       register. */
    public bool Forward { get; init; } = true;

    private static readonly string[] ArgRegs = { "rdi", "rsi", "rdx", "rcx", "r8", "r9" };
    private static readonly string[] SyscallRegs = { "rdi", "rsi", "rdx", "r10", "r8" };
    /* What the allocator hands out: System V's callee-saved registers but
       rbp, the frame pointer. No scratch register is among them, so nothing
       the emitter does between two uses of a value can clobber it, and a
       call keeps them, so a value lives across one at no cost (§4.2). */
    private static readonly string[] Callee = { "rbx", "r12", "r13", "r14", "r15" };
    /* ... and after them the caller-saved registers that are not always
       scratch (§4.2): a value may live in one only where no instruction
       from its first use to its last, those two included, touches it
       (Clobbers). rax, rcx and rdx every instruction may use. */
    private static readonly string[] Pool = { "rbx", "r12", "r13", "r14", "r15", "rsi", "rdi", "r8", "r9", "r10", "r11" };
    private const int CallerFirst = 5;   // Pool[CallerFirst..] are caller-saved
    private const int AllCaller = 0x3F, Si = 1, Di = 2;   // Clobbers' bits, from Pool[CallerFirst]

    public X64Emitter(IrModule m)
    {
        if (m.PointerBytes != 8) throw new ArgumentException("the x86-64 back end needs a module lowered for 8-byte pointers");
        _m = m;
    }

    public string Emit()
    {
        L(".text");
        if (!Library) L(".globl _start");
        foreach (var f in _m.Functions)
            if (!f.IsExtern) EmitFn(f);
        if (_usesDiv128) EmitDiv128();

        foreach (var g in _m.Globals) EmitGlobal(g);
        foreach (var s in _m.Strings)
        {
            /* Strings live in .data, as the x86-32 emitter puts them. */
            L(".data");
            L($"{s.Name}:");
            Bytes(s.Bytes);
        }
        if (SyscallPage && !Library)
        {
            L(".bss");
            L("    .balign 8");
            L("__cx_sysbase:");
            L("    .zero 8");
        }
        return _o.ToString();
    }

    // ---- data ----
    private void EmitGlobal(IrGlobal g)
    {
        if (g.Section != null) L($".section {g.Section},\"aw\",@progbits");   // allocated + writable
        else L(g.Init == null ? ".bss" : ".data");
        L($"    .balign {g.Align}");
        if (Library) L($".globl {g.Name}");
        L($"{g.Name}:");
        if (g.Init == null) { L($"    .zero {g.Size}"); return; }
        foreach (var d in g.Init)
            switch (d)
            {
                case IrDataBytes b: Bytes(b.Bytes); break;
                case IrDataAddr a: L($"    .quad {a.Symbol}"); break;
                case IrDataZero z: L($"    .zero {z.Size}"); break;
            }
    }

    private void Bytes(byte[] b)
    {
        for (int i = 0; i < b.Length; i += 16)
            L("    .byte " + string.Join(",", b.Skip(i).Take(16)));
    }

    // ---- the frame ----
    private IrFunction _f = null!;
    private Dictionary<int, int> _home = null!;   // register id -> rbp offset
    private int[] _slot = null!;                  // slot id -> rbp offset
    private int _stage, _scratch, _sret;          // the call staging area, a 16-byte scratch, the result pointer
    private bool _hasSret;

    /* Where one argument goes: in Words registers from Reg, or (Reg < 0) at
       Stack bytes into the argument area, which starts at the caller's rsp
       and so at the callee's 16(%rbp). */
    private readonly record struct ArgLoc(int Reg, int Words, int Stack, int Size);

    /* The System V assignment, one function for caller and callee so the two
       cannot disagree. An argument that does not fit in the registers left
       goes on the stack whole, and a later one that fits still takes a
       register. */
    private static List<ArgLoc> Assign(IEnumerable<(IrType Type, int Agg)> args, bool sret, out int stackBytes)
    {
        var locs = new List<ArgLoc>();
        int reg = sret ? 1 : 0, stack = 0;
        foreach (var (t, agg) in args)
        {
            int words = agg > 0 ? (agg + 7) / 8 : t == IrType.I128 ? 2 : 1;
            bool memory = agg > 16;
            int size = agg > 0 ? agg : words * 8;
            if (!memory && reg + words <= ArgRegs.Length)
            {
                locs.Add(new ArgLoc(reg, words, 0, size));
                reg += words;
                continue;
            }
            stack = Round(stack, agg == 0 && t == IrType.I128 ? 16 : 8);
            locs.Add(new ArgLoc(-1, words, stack, size));
            stack += Round(size, 8);
        }
        stackBytes = Round(stack, 16);
        return locs;
    }

    private static int Round(int n, int a) => (n + a - 1) / a * a;
    private bool ReturnsViaPointer(IrFunction f) => f.Return.AggSize > 16;

    private void EmitFn(IrFunction f)
    {
        _f = f;
        _home = new();
        _hasSret = ReturnsViaPointer(f);
        int size = 0;
        int Alloc(int n, int align) { size = Round(size + n, align); return -size; }

        var ends = LoopEnds(f);
        var depth = Depths(ends);
        FindFused(f);
        FindForward(f);
        _putId = -1;
        _clob = PositionClobbers(f);
        AllocateRegs(f, ends, depth);
        _slot = new int[f.Slots.Count];
        foreach (var s in f.Slots)
            if (_sreg[s.Id] < 0) _slot[s.Id] = Alloc(s.Size, Math.Max(s.Align, 1));
        void Home(IrReg r) { if (!_home.ContainsKey(r.Id) && !_vreg.ContainsKey(r.Id) && !_fused.Contains(r.Id) && !_fwd.Contains(r.Id)) _home[r.Id] = r.Type == IrType.I128 ? Alloc(16, 16) : Alloc(8, 8); }
        foreach (var r in f.ParamRegs) Home(r);
        foreach (var b in f.Blocks)
            foreach (var i in b.Instrs)
                if (DstOf(i) is IrReg d) Home(d);
        _stage = Alloc(8 * ArgRegs.Length, 8);
        _scratch = Alloc(16, 16);
        _sret = Alloc(8, 8);
        _save = new int[Callee.Length];
        for (int k = 0; k < Callee.Length; k++)
            if (_used[k]) _save[k] = Alloc(8, 8);

        var locs = Assign(f.Params.Select(p => (p.Type, p.AggSize)), _hasSret, out _);
        var copies = new int[f.Params.Count];
        for (int i = 0; i < f.Params.Count; i++)
            if (f.Params[i].AggSize > 0 && locs[i].Reg >= 0) copies[i] = Alloc(locs[i].Words * 8, 8);
        int frame = Round(size, 16);

        L(f.Section != null ? $".section {f.Section},\"ax\",@progbits" : ".text");   // allocated + executable
        if (Library) L($".globl {f.Name}");
        L($"{f.Name}:");
        bool entry = !Library && f.Name == "_start";
        if (entry && SyscallPage) T("movq %rsi, __cx_sysbase(%rip)");   // before anything uses rsi
        T("pushq %rbp");
        T("movq %rsp, %rbp");
        if (frame > 0) T($"subq ${frame}, %rsp");
        /* Nothing calls _start: the stack is 16-aligned at entry, so after
           the push it is not, and a call from here would be misaligned. */
        if (entry) T("andq $-16, %rsp");
        for (int k = 0; k < Callee.Length; k++)
            if (_used[k]) T($"movq %{Callee[k]}, {_save[k]}(%rbp)");
        if (_hasSret) T($"movq %rdi, {_sret}(%rbp)");

        for (int i = 0; i < f.Params.Count; i++)
        {
            var p = f.Params[i];
            var loc = locs[i];
            var r = f.ParamRegs[i];
            if (p.AggSize > 0)
            {
                /* The function's own copy: what came in registers, spilled
                   to the frame; what came on the stack is the callee's
                   already. */
                if (loc.Reg >= 0)
                {
                    for (int w = 0; w < loc.Words; w++) T($"movq %{ArgRegs[loc.Reg + w]}, {copies[i] + 8 * w}(%rbp)");
                    T($"leaq {copies[i]}(%rbp), %rax");
                }
                else T($"leaq {16 + loc.Stack}(%rbp), %rax");
                Put(r, "rax");
                continue;
            }
            if (loc.Reg >= 0 && _vreg.TryGetValue(r.Id, out int pr)) T($"movq %{ArgRegs[loc.Reg]}, %{Pool[pr]}");
            else if (loc.Reg >= 0)
            {
                T($"movq %{ArgRegs[loc.Reg]}, {H(r)}");
                _spills += _w;
                if (loc.Words == 2) { T($"movq %{ArgRegs[loc.Reg + 1]}, {H(r, 8)}"); _spills += _w; }
            }
            else
            {
                T($"movq {16 + loc.Stack}(%rbp), %rax");
                Put(r, "rax");
                if (loc.Words == 2) { T($"movq {16 + loc.Stack + 8}(%rbp), %rax"); PutHi(r, "rax"); }
            }
        }

        int pos = 0;
        for (int bi = 0; bi < f.Blocks.Count; bi++)
        {
            var b = f.Blocks[bi];
            _w = 1L << (3 * Math.Min(depth[bi], 7));
            L($"{Label(b.Id)}:");
            foreach (var i in b.Instrs)
            {
                int from = _o.Length;
                EmitInstr(i);
                CheckClobbers(++pos, from, Operands(i).Append(DstOf(i)));
            }
            int tfrom = _o.Length;
            EmitTerm(b.Term!, bi + 1 < f.Blocks.Count ? f.Blocks[bi + 1].Id : -1);
            CheckClobbers(++pos, tfrom, TermOperands(b.Term!));
        }
        Regs?.Append($"fn {f.Name} vregs {_home.Count} regs {_used.Count(u => u)} spills {_spills} reloads {_reloads} loads {_loads} stores {_stores} depth {depth.DefaultIfEmpty(0).Max()}\n");
        _w = 1; _spills = _reloads = _loads = _stores = 0;
    }

    // ---- the register report's counts ----
    private long _w = 1, _spills, _reloads, _loads, _stores;

    /* Each block's loop depth, from the back edges (CX_X_CODEGEN.md §4.3):
       an edge to a block at or before its source, in the order the blocks
       are laid out, closes a loop from that header to the furthest block
       that jumps back to it. A block's depth is the number of such loops
       containing it. X has no goto, so every back edge closes a natural loop
       whose header comes first; grouping by header keeps a `continue`, a
       second edge back to the same header, from counting as a second loop. */
    private static int[] LoopEnds(IrFunction f)
    {
        var pos = new Dictionary<int, int>();
        for (int i = 0; i < f.Blocks.Count; i++) pos[f.Blocks[i].Id] = i;
        var end = new int[f.Blocks.Count];   // per header: the furthest block jumping back to it, or -1
        Array.Fill(end, -1);
        for (int i = 0; i < f.Blocks.Count; i++)
            foreach (int t in Targets(f.Blocks[i].Term!))
            {
                int j = pos[t];
                if (j <= i && i > end[j]) end[j] = i;
            }
        return end;
    }

    private static int[] Depths(int[] end)
    {
        var depth = new int[end.Length];
        for (int j = 0; j < end.Length; j++)
            for (int k = j; k <= end[j]; k++) depth[k]++;
        return depth;
    }

    // ---- register allocation (CX_X_CODEGEN.md §4) ----
    private Dictionary<int, int> _vreg = null!;   // register id -> its Callee index, when it has one
    private int[] _sreg = null!;                  // slot id -> its Callee index, or -1
    private bool[] _used = null!;                 // per Callee register: given to some value
    private HashSet<int> _fused = new();          // compare results left in the flags (FindFused)
    private string? _flags;                       // the condition the last fused compare left

    /* The compares whose result only the brif after them reads (§3.7): a
       compare that is its block's last instruction, whose result is that
       block's brif condition and is read nowhere else. Such a result has no
       home and no register; the branch jumps on the compare's flags. */
    private void FindFused(IrFunction f)
    {
        _fused = new();
        if (!Peephole) return;
        var uses = new Dictionary<int, int>();
        void Use(IrValue? v) { if (v is IrReg r) uses[r.Id] = uses.GetValueOrDefault(r.Id) + 1; }
        foreach (var b in f.Blocks)
        {
            foreach (var i in b.Instrs) foreach (var v in Operands(i)) Use(v);
            foreach (var v in TermOperands(b.Term!)) Use(v);
        }
        foreach (var b in f.Blocks)
            if (b.Term is IrBranch { Cond: IrReg c } && b.Instrs.Count > 0
                && b.Instrs[^1] is IrCompare cmp && cmp.Dst.Id == c.Id && uses[c.Id] == 1)
                _fused.Add(c.Id);
    }

    private HashSet<int> _fwd = new();            // results left in rax for the next instruction (FindForward)

    /* The results passed on in rax (§3.9): a register of up to 64 bits, not
       a fused compare's, read once in the function, by the instruction after
       the one that makes it (the terminator after the last), in an operand
       that instruction fetches before it writes rax. Every instruction
       with such a result puts it from rax last, so rax holds it until then.
       Get fetches every operand into its own register and touches no other,
       so what matters is the operand's place:
         - fetched into rax first, or into another register with only Gets
           and Consts into other registers before it: a unary's, a
           convert's, a load's address, a store's value and address, a copy's
           and a clear's pointers, any syscall argument, an atomic's address
           and first value, a branch's condition, a switch's value, what a
           return returns;
         - the second operand of a binary, a compare or a pointer add, which
           is then fetched before the first (Binary, Compare, PtrAdd);
         - a call's first argument (later ones come after rax is used).
       An atomic's second value is fetched after its first went into rax, so
       it is not. */
    private void FindForward(IrFunction f)
    {
        _fwd = new();
        if (!Forward) return;
        var uses = new Dictionary<int, int>();
        void Use(IrValue? v) { if (v is IrReg r) uses[r.Id] = uses.GetValueOrDefault(r.Id) + 1; }
        foreach (var b in f.Blocks)
        {
            foreach (var i in b.Instrs) foreach (var v in Operands(i)) Use(v);
            foreach (var v in TermOperands(b.Term!)) Use(v);
        }
        foreach (var b in f.Blocks)
            for (int k = 0; k < b.Instrs.Count; k++)
            {
                if (DstOf(b.Instrs[k]) is not IrReg d || d.Type == IrType.I128 || _fused.Contains(d.Id)) continue;
                if (uses.GetValueOrDefault(d.Id) != 1) continue;
                bool ok = k + 1 < b.Instrs.Count ? Takes(b.Instrs[k + 1], d) : TermTakes(b.Term!, d);
                if (ok) _fwd.Add(d.Id);
            }
    }

    private static bool Is(IrValue? v, IrReg d) => v is IrReg r && r.Id == d.Id;

    private bool Passed(IrValue v) => v is IrReg r && _fwd.Contains(r.Id);

    /* Does instruction i fetch d where a result passed on in rax can be
       taken (FindForward)? d is read once, so only one operand can be it. */
    private static bool Takes(IrInstr i, IrReg d) => i switch
    {
        IrBinary x => x.Dst.Type != IrType.I128 && (Is(x.A, d) || Is(x.B, d)),
        IrUnary x => x.Dst.Type != IrType.I128 && Is(x.A, d),
        IrCompare x => TypeOf(x.A) != IrType.I128 && (Is(x.A, d) || Is(x.B, d)),
        IrConvert x => Is(x.A, d),
        IrLoad x => Is(x.Addr, d),
        IrStore x => Is(x.Value, d) || Is(x.Addr, d),
        IrCopy x => Is(x.Dst, d) || Is(x.Src, d),
        IrZero x => Is(x.Dst, d),
        IrPtrAdd x => Is(x.Base, d) || Is(x.Offset, d),
        IrCall x => x.Args.Count > 0 && Is(x.Args[0].Value, d),
        IrSyscall x => x.Args.Any(a => Is(a, d)),
        IrAtomic x => Is(x.Addr, d) || Is(x.A, d),
        _ => false,
    };

    private static bool TermTakes(IrTerm t, IrReg d) => t switch
    {
        IrBranch x => Is(x.Cond, d),
        IrSwitch x => Is(x.Value, d),
        IrRet x => Is(x.Value, d),
        IrRetAgg x => Is(x.Src, d),
        _ => false,
    };
    private int[] _save = null!;                  // per Callee register used: where the caller's value waits
    private int[] _clob = null!;                  // per position (AllocateRegs' numbering): Clobbers

    /* The caller-saved registers of the pool (bits from Pool[CallerFirst])
       an instruction may touch other than as where one of its own operands
       or its result lives: those it uses as scratch, and every one for a
       call, which the callee may change. Kept in step with what EmitInstr
       writes by CheckClobbers, which reads its text. The position before
       the first instruction, the parameters', is the prologue, which moves
       the argument registers: every one. */
    private int[] PositionClobbers(IrFunction f)
    {
        var at = new List<int> { AllCaller };
        foreach (var b in f.Blocks)
        {
            foreach (var i in b.Instrs) at.Add(Clobbers(i));
            at.Add(TermClobbers(b.Term!));
        }
        return at.ToArray();
    }

    private static bool Wide(IEnumerable<IrValue?> vs) => vs.Any(v => v != null && TypeOf(v) == IrType.I128);

    private static int Clobbers(IrInstr i)
    {
        if (i is IrCall or IrSyscall) return AllCaller;
        if (DstOf(i) is { Type: IrType.I128 } || Wide(Operands(i))) return AllCaller;   // two halves, helpers
        return i switch
        {
            IrBinary { Op: IrBinOp.SDiv or IrBinOp.SRem or IrBinOp.UDiv or IrBinOp.URem } => Si,   // DivByConst
            IrCopy => Si | Di,
            IrZero => Di,
            _ => 0,
        };
    }

    private static int TermClobbers(IrTerm t)
    {
        if (t is IrRetAgg) return Si | Di;
        return Wide(TermOperands(t)) ? AllCaller : 0;
    }

    /* Each caller-saved register of the pool by every name it has, in
       Clobbers' bit order. */
    private static readonly string[][] CallerNames =
    {
        new[] { "%rsi", "%esi", "%si" }, new[] { "%rdi", "%edi", "%di" },
        new[] { "%r8" }, new[] { "%r9" }, new[] { "%r10" }, new[] { "%r11" },
    };

    /* The instruction at position pos wrote _o[from..]: every caller-saved
       register of the pool its text names, or a call, rep or syscall in it
       touches, must be in its Clobbers, unless it is where one of the
       instruction's own values lives. A register missing there could be
       given to a value live across the instruction, which would then be
       overwritten: a miscompile, so the compiler stops instead. */
    private void CheckClobbers(int pos, int from, IEnumerable<IrValue?> own)
    {
        int mine = 0;
        foreach (var v in own)
        {
            int p = v switch
            {
                IrReg r when _vreg.TryGetValue(r.Id, out int q) => q,
                IrSlotRef s when _sreg[s.Id] >= 0 => _sreg[s.Id],
                _ => -1,
            };
            if (p >= CallerFirst) mine |= 1 << (p - CallerFirst);
        }
        string text = _o.ToString(from, _o.Length - from);
        int seen = 0;
        foreach (var line in text.Split('\n'))
        {
            var s = line.TrimStart();
            if (s.StartsWith("call") || s.StartsWith("syscall")) seen |= AllCaller;
            else if (s.StartsWith("rep movs")) seen |= Si | Di;
            else if (s.StartsWith("rep stos")) seen |= Di;
            else if (s.StartsWith("rep")) seen |= AllCaller;   // one not known here
        }
        for (int j = 0; j < CallerNames.Length; j++)
            foreach (var n in CallerNames[j])
                if (text.Contains(n, StringComparison.Ordinal)) seen |= 1 << j;
        int stray = seen & ~mine & ~_clob[pos];
        if (stray != 0)
            throw new InvalidOperationException($"{_f.Name}: position {pos} uses %{Pool[CallerFirst + BitOperations.TrailingZeroCount(stray)]}, which its Clobbers leaves out");
    }

    /* What may be allocated (§4.1 (b)): a virtual register of up to 64 bits,
       and a slot whose address never escapes: every use of it is the address
       of a load or a store, all of one width, the slot's whole size. Anything
       else naming the slot (a copy, a pointer add, an argument, an atomic, a
       stored value) lets its address out, and a register would then disagree
       with the memory that address reads: a miscompile.

       Linear scan (Poletto and Sarkar, 1999): every instruction and
       terminator is numbered in block order (the parameters are 0), and each
       candidate's interval runs from where it is first named to where it is
       last. An interval reaching into a loop from outside is stretched over
       the whole loop, since the back edge carries the value round; a slot's
       interval is stretched over any loop it touches at all, since a slot
       can be read in one iteration before it is written in it. Repeated
       until nothing grows, for loops inside loops. Then by start (ties by the
       order first named) each interval takes the lowest free caller-saved
       register no position of it clobbers (_clob), else the lowest free
       callee-saved one, those ending before it starts being freed; with none
       free, the interval of least weight (its uses, each 8 to its loop depth)
       among the new one and those live in a register it may take lives in
       memory instead, whole (ties: the new one). */
    private void AllocateRegs(IrFunction f, int[] ends, int[] depth)
    {
        _vreg = new();
        _sreg = new int[f.Slots.Count];
        Array.Fill(_sreg, -1);
        _used = new bool[Pool.Length];
        if (!Allocate) return;

        var size = new int[f.Slots.Count];
        foreach (var s in f.Slots) size[s.Id] = s.Size;
        var width = new int[f.Slots.Count];   // 0 not seen, -1 escapes, else every access's width
        void Escape(IrValue? v) { if (v is IrSlotRef s) width[s.Id] = -1; }
        void Access(IrValue v, IrType t)
        {
            if (v is not IrSlotRef s) return;
            int n = t == IrType.I128 ? -1 : Bytes(t);
            if (n != size[s.Id] || (width[s.Id] != 0 && width[s.Id] != n)) width[s.Id] = -1;
            else width[s.Id] = n;
        }
        foreach (var b in f.Blocks)
        {
            foreach (var i in b.Instrs)
                switch (i)
                {
                    case IrLoad ld: Access(ld.Addr, ld.Dst.Type); break;
                    case IrStore st: Escape(st.Value); Access(st.Addr, TypeOf(st.Value)); break;
                    default: foreach (var v in Operands(i)) Escape(v); break;
                }
            foreach (var v in TermOperands(b.Term!)) Escape(v);
        }

        // The candidates, numbered in the order first named.
        var vIndex = new Dictionary<int, int>();
        var sIndex = new int[f.Slots.Count];
        Array.Fill(sIndex, -1);
        var start = new List<int>();
        var end = new List<int>();
        var weight = new List<long>();
        var isSlot = new List<bool>();
        var id = new List<int>();
        long w = 1;
        void Touch(IrValue? v, int pos)
        {
            int k;
            if (v is IrReg r && r.Type != IrType.I128 && !_fused.Contains(r.Id) && !_fwd.Contains(r.Id))
            {
                if (!vIndex.TryGetValue(r.Id, out k))
                {
                    k = start.Count; vIndex[r.Id] = k;
                    start.Add(pos); end.Add(pos); weight.Add(0); isSlot.Add(false); id.Add(r.Id);
                }
            }
            else if (v is IrSlotRef s && width[s.Id] > 0)
            {
                k = sIndex[s.Id];
                if (k < 0)
                {
                    k = start.Count; sIndex[s.Id] = k;
                    start.Add(pos); end.Add(pos); weight.Add(0); isSlot.Add(true); id.Add(s.Id);
                }
            }
            else return;
            end[k] = pos;
            weight[k] += w;
        }
        foreach (var r in f.ParamRegs) Touch(r, 0);
        var bStart = new int[f.Blocks.Count];
        var bEnd = new int[f.Blocks.Count];
        int at = 0;
        for (int bi = 0; bi < f.Blocks.Count; bi++)
        {
            var b = f.Blocks[bi];
            w = 1L << (3 * Math.Min(depth[bi], 7));
            bStart[bi] = at + 1;
            foreach (var i in b.Instrs)
            {
                at++;
                foreach (var v in Operands(i)) Touch(v, at);
                Touch(DstOf(i), at);
            }
            at++;
            foreach (var v in TermOperands(b.Term!)) Touch(v, at);
            bEnd[bi] = at;
        }

        if (_clob.Length != at + 1) throw new InvalidOperationException($"{f.Name}: {_clob.Length} clobber positions for {at + 1}");
        int n = start.Count;
        for (bool grew = true; grew;)
        {
            grew = false;
            for (int j = 0; j < ends.Length; j++)
            {
                if (ends[j] < 0) continue;
                int ls = bStart[j], le = bEnd[ends[j]];
                for (int k = 0; k < n; k++)
                {
                    if (start[k] > le || end[k] < ls) continue;                    // apart
                    if (!isSlot[k] && start[k] >= ls && end[k] <= le) continue;   // a register wholly inside
                    if (start[k] > ls) { start[k] = ls; grew = true; }
                    if (end[k] < le) { end[k] = le; grew = true; }
                }
            }
        }

        // By start, ties by number: an insertion sort, which is stable.
        var order = new int[n];
        for (int k = 0; k < n; k++)
        {
            int q = k;
            while (q > 0 && start[order[q - 1]] > start[k]) { order[q] = order[q - 1]; q--; }
            order[q] = k;
        }

        /* Per caller-saved register, how many positions before each clobber it. */
        var pre = new int[Pool.Length - CallerFirst][];
        for (int j = 0; j < pre.Length; j++)
        {
            pre[j] = new int[at + 2];
            for (int q = 0; q <= at; q++) pre[j][q + 1] = pre[j][q] + ((_clob[q] >> j) & 1);
        }
        bool Fits(int k, int r) => r < CallerFirst || pre[r - CallerFirst][end[k] + 1] == pre[r - CallerFirst][start[k]];

        var phys = new int[n];
        Array.Fill(phys, -1);
        var active = new List<int>();
        var busy = new bool[Pool.Length];
        foreach (int k in order)
        {
            for (int q = 0; q < active.Count;)
            {
                int a = active[q];
                if (end[a] < start[k]) { busy[phys[a]] = false; active.RemoveAt(q); }
                else q++;
            }
            int free = -1;
            for (int r = CallerFirst; r < Pool.Length && free < 0; r++) if (!busy[r] && Fits(k, r)) free = r;
            for (int r = 0; r < CallerFirst && free < 0; r++) if (!busy[r]) free = r;
            if (free >= 0)
            {
                phys[k] = free; busy[free] = true; _used[free] = true; active.Add(k);
                continue;
            }
            int victim = k;
            foreach (int a in active) if (weight[a] < weight[victim] && Fits(k, phys[a])) victim = a;
            if (victim == k) continue;
            phys[k] = phys[victim];
            phys[victim] = -1;
            active.Remove(victim);
            active.Add(k);
        }
        for (int k = 0; k < n; k++)
        {
            if (phys[k] < 0) continue;
            if (isSlot[k]) _sreg[id[k]] = phys[k];
            else _vreg[id[k]] = phys[k];
        }
    }

    /* The values an instruction reads, in a fixed order, the one candidates
       are numbered in (x64.xfxn's x6_scan visits them in the same). */
    private static IEnumerable<IrValue?> Operands(IrInstr i) => i switch
    {
        IrBinary x => new[] { x.A, x.B },
        IrUnary x => new[] { x.A },
        IrCompare x => new[] { x.A, x.B },
        IrConvert x => new[] { x.A },
        IrLoad x => new[] { x.Addr },
        IrStore x => new[] { x.Value, x.Addr },
        IrCopy x => new[] { x.Dst, x.Src },
        IrZero x => new[] { x.Dst },
        IrPtrAdd x => new[] { x.Base, x.Offset },
        IrCall x => new[] { x.Callee }.Concat(x.Args.Select(a => a.Value)).Append(x.AggDst),
        IrSyscall x => x.Args,
        IrAtomic x => new[] { x.Addr, x.A, x.B },
        _ => Array.Empty<IrValue?>(),
    };

    private static IEnumerable<IrValue?> TermOperands(IrTerm t) => t switch
    {
        IrBranch b => new[] { b.Cond },
        IrSwitch s => new[] { s.Value },
        IrRet r => new[] { r.Value },
        IrRetAgg r => new[] { r.Src },
        _ => Array.Empty<IrValue?>(),
    };

    /* The callee-saved registers this function used, given back before it
       returns. */
    private void Restore()
    {
        for (int k = 0; k < Callee.Length; k++)
            if (_used[k]) T($"movq {_save[k]}(%rbp), %{Callee[k]}");
    }

    private static IEnumerable<int> Targets(IrTerm t) => t switch
    {
        IrJump j => new[] { j.Target },
        IrBranch b => new[] { b.Then, b.Else },
        IrSwitch s => s.Cases.Select(c => c.Item2).Append(s.Default),
        _ => Array.Empty<int>(),
    };

    private string Label(int block) => $".L{_f.Name}.b{block}";

    private static IrReg? DstOf(IrInstr i) => i switch
    {
        IrBinary x => x.Dst, IrUnary x => x.Dst, IrCompare x => x.Dst, IrConvert x => x.Dst,
        IrLoad x => x.Dst, IrPtrAdd x => x.Dst, IrCall x => x.Dst, IrSyscall x => x.Dst,
        IrAtomic x => x.Dst, IrTlsBase x => x.Dst,
        _ => null,
    };

    // ---- operands ----
    private string H(IrReg r, int plus = 0) => $"{_home[r.Id] + plus}(%rbp)";

    private static IrType TypeOf(IrValue v) => v switch
    {
        IrReg r => r.Type,
        IrConst c => c.Type,
        _ => IrType.Ptr,
    };

    /* The low 64 bits of v into a register. Touches no other register. */
    private void Get(IrValue v, string reg)
    {
        switch (v)
        {
            case IrReg r when _fwd.Contains(r.Id): if (reg != "rax") T($"movq %rax, %{reg}"); break;
            /* put from rax with nothing written since: there still (§3.9) */
            case IrReg r when reg == "rax" && r.Id == _putId && _putAt == _o.Length: break;
            case IrReg r when _vreg.TryGetValue(r.Id, out int p): T($"movq %{Pool[p]}, %{reg}"); break;
            case IrReg r: T($"movq {H(r)}, %{reg}"); _reloads += _w; break;
            case IrConst c: Const((ulong)(c.Value & ulong.MaxValue), reg); break;
            case IrSym s: T($"leaq {s.Name}(%rip), %{reg}"); break;
            case IrSlotRef s:
                /* AllocateRegs gives no slot whose address is taken a
                   register; one that had one would be a miscompile. */
                if (_sreg[s.Id] >= 0) throw new InvalidOperationException($"{_f.Name}: slot {s.Id} has a register and its address is taken");
                T($"leaq {_slot[s.Id]}(%rbp), %{reg}");
                break;
        }
    }

    /* The high 64 bits of an i128 into a register. */
    private void GetHi(IrValue v, string reg)
    {
        switch (v)
        {
            case IrReg { Type: IrType.I128 } r: T($"movq {H(r, 8)}, %{reg}"); _reloads += _w; break;
            case IrConst c: Const((ulong)(c.Value >> 64), reg); break;
            default: Const(0, reg); break;
        }
    }

    private void Const(ulong v, string reg)
    {
        if (v == 0) T($"xorl {R(reg, 4)}, {R(reg, 4)}");
        else if (v <= uint.MaxValue) T($"movl ${v}, {R(reg, 4)}");   // zero-extends
        else T($"movabsq ${v}, %{reg}");
    }

    private void Put(IrReg d, string reg)
    {
        if (_fwd.Contains(d.Id))
        {
            if (reg != "rax") throw new InvalidOperationException($"{_f.Name}: %{d.Id} is passed on in rax but put from %{reg}");
            return;
        }
        if (_vreg.TryGetValue(d.Id, out int p)) T($"movq %{reg}, %{Pool[p]}");
        else { T($"movq %{reg}, {H(d)}"); _spills += _w; }
        if (Forward && reg == "rax") { _putId = d.Id; _putAt = _o.Length; }
    }
    private int _putId = -1, _putAt = -1;   // the last value put from rax, and where the text then ended (Get)
    private void PutHi(IrReg d, string reg) { T($"movq %{reg}, {H(d, 8)}"); _spills += _w; }

    /* A scratch register by width: R("rax", 1) is %al. */
    private static string R(string reg, int bytes)
    {
        if (reg.StartsWith("r") && char.IsDigit(reg[1]))
            return "%" + reg + bytes switch { 1 => "b", 2 => "w", 4 => "d", _ => "" };
        string x = reg.Substring(1);   // "ax", "cx", "si" ...
        return "%" + bytes switch
        {
            1 => x is "si" or "di" ? x + "l" : x[0] + "l",
            2 => x,
            4 => "e" + x,
            _ => reg,
        };
    }

    private int Bytes(IrType t) => IrTypes.Bytes(t, 8);
    private static string Suffix(int bytes) => bytes switch { 1 => "b", 2 => "w", 4 => "l", _ => "q" };

    // ---- instructions ----
    private void EmitInstr(IrInstr i)
    {
        switch (i)
        {
            case IrBinary b when b.Dst.Type == IrType.I128: Binary128(b); break;
            case IrBinary b: Binary(b); break;
            case IrUnary u: Unary(u); break;
            case IrCompare c: Compare(c); break;
            case IrConvert c: Convert(c); break;

            case IrLoad { Addr: IrSlotRef rs } ld when _sreg[rs.Id] >= 0:
            {
                /* Widened as a load from memory is, so a reader sees what it
                   saw before the step. */
                string pr = Pool[_sreg[rs.Id]];
                switch (Bytes(ld.Dst.Type))
                {
                    case 1: T($"movzbl {R(pr, 1)}, %eax"); break;
                    case 2: T($"movzwl {R(pr, 2)}, %eax"); break;
                    case 4: T($"movl {R(pr, 4)}, %eax"); break;
                    default: T($"movq %{pr}, %rax"); break;
                }
                Put(ld.Dst, "rax");
                break;
            }

            case IrStore { Addr: IrSlotRef rs } st when _sreg[rs.Id] >= 0:
                Get(st.Value, "rax");
                T($"movq %rax, %{Pool[_sreg[rs.Id]]}");
                break;

            case IrLoad ld:
                if (ld.Addr is IrSlotRef) _loads += _w;
                /* the address where it is (§3.9): in rax, passed on, or its
                   register of the pool; an i128's is needed again after */
                string ad = "rcx";
                if (ld.Dst.Type != IrType.I128 && Passed(ld.Addr)) ad = "rax";
                else if (ld.Dst.Type != IrType.I128 && Base(ld.Addr) is string bp) ad = bp;
                else Get(ld.Addr, "rcx");
                switch (ld.Dst.Type)
                {
                    case IrType.Bool or IrType.I8: T($"movzbl (%{ad}), %eax"); break;
                    case IrType.I16: T($"movzwl (%{ad}), %eax"); break;
                    case IrType.I32: T($"movl (%{ad}), %eax"); break;
                    default: T($"movq (%{ad}), %rax"); break;
                }
                Put(ld.Dst, "rax");
                if (ld.Dst.Type == IrType.I128) { T("movq 8(%rcx), %rax"); PutHi(ld.Dst, "rax"); }
                break;

            case IrStore st:
            {
                if (st.Addr is IrSlotRef) _stores += _w;
                var t = TypeOf(st.Value);
                int n = Bytes(t);
                if (t != IrType.I128 && Forward)
                {
                    /* the address and the value where they are (§3.9) */
                    string sd = Passed(st.Addr) && Opnd(st.Value, n) != null ? "rax" : Base(st.Addr) ?? "rcx";
                    if (sd == "rcx") Get(st.Addr, "rcx");
                    string v = Opnd(st.Value, n) ?? Fetch2(st.Value, n);
                    T($"mov{Suffix(n)} {v}, (%{sd})");
                    break;
                }
                Get(st.Addr, "rcx");
                Get(st.Value, "rax");
                T($"mov{Suffix(Math.Min(n, 8))} {R("rax", Math.Min(n, 8))}, (%rcx)");
                if (t == IrType.I128) { GetHi(st.Value, "rax"); T("movq %rax, 8(%rcx)"); }
                break;
            }

            case IrCopy cp:
                Get(cp.Dst, "rdi");
                Get(cp.Src, "rsi");
                CopyBytes(cp.Size);
                break;

            case IrZero z:
                Get(z.Dst, "rdi");
                if (Peephole && z.Size <= SmallCopy)
                {
                    T("xorl %eax, %eax");
                    for (int at = 0; at < z.Size;)
                    {
                        int k = Chunk(z.Size - at);
                        T($"mov{Suffix(k)} {R("rax", k)}, {at}(%rdi)");
                        at += k;
                    }
                    break;
                }
                T($"movl ${z.Size}, %ecx");
                T("xorl %eax, %eax");
                T("rep stosb");
                break;

            case IrPtrAdd pa:
            {
                /* an offset passed on in rax stays there, the base added to
                   it (§3.9) */
                string o;
                if (Passed(pa.Offset)) o = Opnd(pa.Base, 8) ?? Fetch(pa.Base, 8);
                else
                {
                    Get(pa.Base, "rax");
                    o = Opnd(pa.Offset, 8) ?? Fetch(pa.Offset, 8);
                }
                T($"addq {o}, %rax");
                Put(pa.Dst, "rax");
                break;
            }

            case IrCall c: Call(c); break;
            case IrSyscall s: Syscall(s); break;
            case IrAtomic a: Atomic(a); break;
            /* The word at FS_BASE + 0, the block's address of itself: one
               load, with no FSGSBASE (rdfsbase) on the FX-8350. */
            case IrTlsBase t: T("movq %fs:0, %rax"); Put(t.Dst, "rax"); break;
            default: throw new InvalidOperationException($"the x86-64 back end has no rule for {i.GetType().Name}");
        }
    }

    /* N bytes from (%rsi) to (%rdi): up to SmallCopy as movs through rax,
       widest first (§3.5); more, or with Peephole off, rep movsb, which also
       takes rcx and moves rsi and rdi. */
    private void CopyBytes(int size)
    {
        if (Peephole && size <= SmallCopy)
        {
            for (int at = 0; at < size;)
            {
                int k = Chunk(size - at);
                T($"mov{Suffix(k)} {at}(%rsi), {R("rax", k)}");
                T($"mov{Suffix(k)} {R("rax", k)}, {at}(%rdi)");
                at += k;
            }
            return;
        }
        T($"movl ${size}, %ecx");
        T("rep movsb");
    }

    private static int Chunk(int left) => left >= 8 ? 8 : left >= 4 ? 4 : left >= 2 ? 2 : 1;

    private void Binary(IrBinary b)
    {
        var t = b.Dst.Type;
        int n = Bytes(t);
        if (Forward && b.Op is IrBinOp.Add or IrBinOp.Sub or IrBinOp.Mul or IrBinOp.And or IrBinOp.Or or IrBinOp.Xor)
        {
            Simple(b, n);
            return;
        }
        /* a second operand passed on in rax is fetched before the first
           overwrites it (§3.9) */
        bool bFirst = Passed(b.B);
        if (bFirst) Get(b.B, "rcx");
        Get(b.A, "rax");
        if (b.B is IrConst k && b.Op is IrBinOp.SDiv or IrBinOp.SRem or IrBinOp.UDiv or IrBinOp.URem
            && DivByConst(b.Op, n, k.Value))
        {
            Put(b.Dst, "rax");
            return;
        }
        if (!bFirst) Get(b.B, "rcx");
        /* The low bits of + - * & | ^ do not depend on the bits above, so a
           value of 32 bits or fewer is worked on at 32 (§3.6). */
        string w = Peephole && n <= 4 ? "l %ecx, %eax" : "q %rcx, %rax";
        switch (b.Op)
        {
            case IrBinOp.Add: T("add" + w); break;
            case IrBinOp.Sub: T("sub" + w); break;
            case IrBinOp.Mul: T("imul" + w); break;
            case IrBinOp.And: T("and" + w); break;
            case IrBinOp.Or: T("or" + w); break;
            case IrBinOp.Xor: T("xor" + w); break;

            case IrBinOp.SDiv or IrBinOp.SRem or IrBinOp.UDiv or IrBinOp.URem:
            {
                bool signed = b.Op is IrBinOp.SDiv or IrBinOp.SRem;
                if (n == 8)
                {
                    T(signed ? "cqto" : "xorl %edx, %edx");
                    T(signed ? "idivq %rcx" : "divq %rcx");
                }
                else
                {
                    if (n < 4) { Extend("rax", n, signed); Extend("rcx", n, signed); }
                    /* Below 32 bits the most negative value over -1 fits in a
                       32-bit idiv, which would not trap; IR.md says it does. */
                    if (n < 4 && signed)
                    {
                        string ok = NewLocal();
                        T("cmpl $-1, %ecx");
                        T($"jne {ok}");
                        T($"cmpl ${-(1 << (n * 8 - 1))}, %eax");
                        T($"jne {ok}");
                        T("ud2");
                        L($"{ok}:");
                    }
                    T(signed ? "cltd" : "xorl %edx, %edx");
                    T(signed ? "idivl %ecx" : "divl %ecx");
                }
                if (b.Op is IrBinOp.SRem or IrBinOp.URem) T("movq %rdx, %rax");
                break;
            }

            case IrBinOp.Shl or IrBinOp.LShr or IrBinOp.AShr:
            {
                /* The count is taken modulo the width. The CPU masks it to 5
                   bits at 32 and 6 at 64, which is that; narrower types mask
                   it here and shift a value widened by the right sign. */
                string op = b.Op switch { IrBinOp.Shl => "shl", IrBinOp.LShr => "shr", _ => "sar" };
                if (n == 8) { T($"{op}q %cl, %rax"); break; }
                if (n < 4)
                {
                    T($"andl ${n * 8 - 1}, %ecx");
                    if (b.Op != IrBinOp.Shl) Extend("rax", n, b.Op == IrBinOp.AShr);
                }
                T($"{op}l %cl, %eax");
                break;
            }
        }
        Put(b.Dst, "rax");
    }

    /* + - * & | ^ with Forward (§3.9): the second operand taken where it is,
       a register of the pool or a constant that fits the instruction, else
       fetched into rcx; and one passed on in rax stays there when the
       operation commutes, the first operand then taken as the second would
       be. */
    private void Simple(IrBinary b, int n)
    {
        int wb = Peephole && n <= 4 ? 4 : 8;
        string op = b.Op switch
        {
            IrBinOp.Add => "add", IrBinOp.Sub => "sub", IrBinOp.Mul => "imul",
            IrBinOp.And => "and", IrBinOp.Or => "or", _ => "xor",
        };
        string? o;
        if (Passed(b.B) && b.Op != IrBinOp.Sub) o = Opnd(b.A, wb) ?? Fetch(b.A, wb);
        else
        {
            if (Passed(b.B)) Get(b.B, "rcx");
            Get(b.A, "rax");
            o = Passed(b.B) ? R("rcx", wb) : Opnd(b.B, wb) ?? Fetch(b.B, wb);
        }
        string acc = R("rax", wb);
        if (op == "imul" && o[0] == '$') T($"imul{Suffix(wb)} {o}, {acc}, {acc}");
        else T($"{op}{Suffix(wb)} {o}, {acc}");
        Put(b.Dst, "rax");
    }

    /* A value as an instruction's source operand of `bytes` bytes, where it
       already is (§3.9): its register of the pool, or a constant the
       instruction takes as an immediate (64 bits: one that sign-extends from
       32); else null. */
    private string? Opnd(IrValue v, int bytes)
    {
        if (!Forward) return null;
        if (v is IrReg r && !_fwd.Contains(r.Id) && _vreg.TryGetValue(r.Id, out int p)) return R(Pool[p], bytes);
        if (v is IrConst c && c.Type != IrType.I128)
        {
            ulong x = (ulong)(c.Value & ulong.MaxValue);
            switch (bytes)
            {
                case 1: return $"${(sbyte)(byte)x}";
                case 2: return $"${(short)(ushort)x}";
                case 4: return $"${(int)(uint)x}";
                default: if ((long)x >= int.MinValue && (long)x <= int.MaxValue) return $"${(long)x}"; break;
            }
        }
        return null;
    }

    /* v fetched into rcx, named at `bytes` bytes. */
    private string Fetch(IrValue v, int bytes) { Get(v, "rcx"); return R("rcx", bytes); }
    /* ... into rax. */
    private string Fetch2(IrValue v, int bytes) { Get(v, "rax"); return R("rax", bytes); }

    /* The register of the pool a pointer value lives in, to address through
       where it is (§3.9); else null. */
    private string? Base(IrValue v) =>
        Forward && v is IrReg r && !_fwd.Contains(r.Id) && _vreg.TryGetValue(r.Id, out int p) ? Pool[p] : null;

    /* Division by a constant (CX_X_CODEGEN.md §5), the dividend in rax: a
       shift for a power of two, otherwise a multiply by a magic number m and
       a shift (Granlund and Montgomery, "Division by invariant integers
       using multiplication", 1994; Hacker's Delight ch. 10; cited from
       memory). The quotient or remainder is left in rax. Returns false,
       having emitted nothing, for a divisor that keeps the divide: 0 keeps
       its fault and a signed -1 its overflow trap.

       The dividend is first widened to 64 bits by its sign, so a narrow
       division is done on a 64-bit value that fits N bits. The bound used
       throughout: with m = ceil(2^E / d) and e = m·d - 2^E (0 <= e < d),
       floor(m·x / 2^E) = floor(x / d) for every 0 <= x <= 2^N when
       e <= 2^(E-N), the error e·x / (d·2^E) then being at most 1/d. A
       signed x has |x| <= 2^(N-1), so the same holds with N - 1; when x is
       negative the quotient is that floor plus one (d is no power of two, so
       e > 0 and the product always falls short of an exact quotient). The
       remainder is x - q·d. */
    private bool DivByConst(IrBinOp op, int n, UInt128 value)
    {
        bool signed = op is IrBinOp.SDiv or IrBinOp.SRem, rem = op is IrBinOp.SRem or IrBinOp.URem;
        int bits = n * 8;
        ulong raw = (ulong)(value & ulong.MaxValue);
        if (bits < 64) raw &= (1UL << bits) - 1;
        long sd = bits == 64 ? (long)raw : (long)(raw << (64 - bits)) >> (64 - bits);
        if (raw == 0 || (signed && sd == -1)) return false;
        ulong d = !signed ? raw : sd < 0 ? 0UL - (ulong)sd : (ulong)sd;   // |d|: 2^63 for the most negative
        bool pow2 = (d & (d - 1)) == 0;

        if (n < 4) Extend("rax", n, signed);
        if (signed && n <= 4) T("cltq");
        else if (!signed && n == 4) T("movl %eax, %eax");

        if (d == 1)
        {
            if (rem) T("xorl %eax, %eax");   // a signed -1 never comes here
            return true;
        }
        if (pow2 && !signed)
        {
            int k = BitOperations.TrailingZeroCount(d);
            if (!rem) T($"shrq ${k}, %rax");
            else if (d - 1 <= int.MaxValue) T($"andq ${d - 1}, %rax");
            else { Const(d - 1, "rcx"); T("andq %rcx, %rax"); }
            return true;
        }

        bool kept = rem || signed;   // x in rsi, for the remainder and the corrections
        if (kept) T("movq %rax, %rsi");
        if (pow2)
        {
            /* A negative x is biased by |d| - 1 so the shift rounds to zero. */
            int k = BitOperations.TrailingZeroCount(d);
            if (k == 1) { T("movq %rax, %rdx"); T("shrq $63, %rdx"); }
            else { T("cqto"); T($"shrq ${64 - k}, %rdx"); }
            T("addq %rdx, %rax");
            T($"sarq ${k}, %rax");
        }
        else if (!signed) UDivMagic(d, n == 8 ? 64 : 32, kept);
        else SDivMagic(d, n == 8 ? 64 : 32);
        if (sd < 0 && signed) T("negq %rax");

        if (rem)
        {
            /* d as a 64-bit value, so q·d and the remainder are exact. */
            ulong by = signed ? (ulong)sd : raw;
            if ((long)by >= int.MinValue && (long)by <= int.MaxValue) T($"imulq ${(long)by}, %rax, %rax");
            else { Const(by, "rcx"); T("imulq %rcx, %rax"); }
            T("subq %rax, %rsi");
            T("movq %rsi, %rax");
        }
        return true;
    }

    /* m = ceil(2^e / d) and its excess m·d - 2^e, for e <= 127. */
    private static (UInt128 M, UInt128 Excess) Magic(int e, ulong d)
    {
        UInt128 p = UInt128.One << e;
        UInt128 r = p % d;
        return r == 0 ? (p / d, UInt128.Zero) : (p / d + 1, d - r);
    }

    /* x (rax, and rsi when kept; zero-extended) over d >= 3, no power of two, at
       N bits: mulq leaves floor(m·x / 2^64) in rdx, then a shift by s for
       E = 64 + s, the smallest s meeting the bound with m below 2^64. At
       N = 32 that is s = 0, as e < d < 2^32. At 64 bits there may be none
       up to p = ceil(log2 d): then m is 65 bits and its top bit is put back
       by q = (t + (x - t) / 2) >> (p - 1), t the high half of (m - 2^64)·x.
       A d above 2^63 has a quotient of 0 or 1, x >= d. */
    private void UDivMagic(ulong d, int bits, bool kept)
    {
        if (d > 1UL << 63)
        {
            Const(d, "rcx");
            T("cmpq %rcx, %rax");
            T("setae %al");
            T("movzbl %al, %eax");
            return;
        }
        int p = 64 - BitOperations.LeadingZeroCount(d - 1);
        for (int s = 0; s <= p; s++)
        {
            var (m, ex) = Magic(64 + s, d);
            if (m > ulong.MaxValue || ex > UInt128.One << (64 + s - bits)) continue;
            Const((ulong)m, "rcx");
            T("mulq %rcx");
            if (s > 0) T($"shrq ${s}, %rdx");
            T("movq %rdx, %rax");
            return;
        }
        var (big, _) = Magic(64 + p, d);
        if (!kept) T("movq %rax, %rsi");
        Const((ulong)(big & ulong.MaxValue), "rcx");
        T("mulq %rcx");
        T("movq %rsi, %rax");
        T("subq %rdx, %rax");
        T("shrq $1, %rax");
        T("addq %rdx, %rax");
        T($"shrq ${p - 1}, %rax");
    }

    /* x (rax and rsi, sign-extended) over |d| >= 3, no power of two,
       leaving floor(m·x / 2^E) + (x < 0) in rax, for the smallest s up to
       l = ceil(log2 |d|) meeting the bound. At 32 bits E = 31 + s and the
       product is one 64-bit imul, m < 2^32 keeping it in range. At 64 bits
       imulq leaves floor(m·x / 2^64) in rdx and E = 63 + s, s >= 1, m below
       2^63; failing that, m at s = l lies in [2^63, 2^64), is multiplied as
       m - 2^64, and x is added back. */
    private void SDivMagic(ulong d, int bits)
    {
        int l = 64 - BitOperations.LeadingZeroCount(d - 1);
        bool found = false;
        if (bits == 32)
        {
            for (int s = 0; s <= l && !found; s++)
            {
                var (m, ex) = Magic(31 + s, d);
                if (m >= UInt128.One << 32 || ex > UInt128.One << s) continue;
                if (m <= int.MaxValue) T($"imulq ${(ulong)m}, %rax, %rax");
                else { Const((ulong)m, "rcx"); T("imulq %rcx, %rax"); }
                T($"sarq ${31 + s}, %rax");
                found = true;
            }
        }
        else
        {
            for (int s = 1; s <= l && !found; s++)
            {
                var (m, ex) = Magic(63 + s, d);
                if (m >= UInt128.One << 63 || ex > UInt128.One << s) continue;
                Const((ulong)m, "rcx");
                T("imulq %rcx");
                if (s > 1) T($"sarq ${s - 1}, %rdx");
                found = true;
            }
            if (!found)
            {
                var (m, _) = Magic(63 + l, d);
                Const((ulong)m, "rcx");
                T("imulq %rcx");
                T("addq %rsi, %rdx");
                if (l > 1) T($"sarq ${l - 1}, %rdx");
                found = true;
            }
            T("movq %rdx, %rax");
        }
        if (!found) throw new InvalidOperationException($"no magic number for {d} at {bits} bits");
        T("movq %rsi, %rdx");
        T("shrq $63, %rdx");
        T("addq %rdx, %rax");
    }

    /* Widen the low n bytes of a register to 32 bits by the sign asked for. */
    private void Extend(string reg, int n, bool signed)
    {
        string op = (signed ? "movs" : "movz") + (n == 1 ? "bl" : "wl");
        T($"{op} {R(reg, n)}, {R(reg, 4)}");
    }

    private void Binary128(IrBinary b)
    {
        Get(b.A, "rax"); GetHi(b.A, "rdx");
        Get(b.B, "rcx"); GetHi(b.B, "rsi");
        switch (b.Op)
        {
            case IrBinOp.Add: T("addq %rcx, %rax"); T("adcq %rsi, %rdx"); break;
            case IrBinOp.Sub: T("subq %rcx, %rax"); T("sbbq %rsi, %rdx"); break;
            case IrBinOp.And: T("andq %rcx, %rax"); T("andq %rsi, %rdx"); break;
            case IrBinOp.Or: T("orq %rcx, %rax"); T("orq %rsi, %rdx"); break;
            case IrBinOp.Xor: T("xorq %rcx, %rax"); T("xorq %rsi, %rdx"); break;
            case IrBinOp.Mul:
                /* (ah·2^64 + al)(bh·2^64 + bl) mod 2^128
                   = al·bl + (ah·bl + al·bh)·2^64 */
                T("movq %rdx, %r8");
                T("imulq %rcx, %r8");
                T("movq %rsi, %r9");
                T("imulq %rax, %r9");
                T("addq %r9, %r8");
                T("mulq %rcx");
                T("addq %r8, %rdx");
                break;
            case IrBinOp.SDiv or IrBinOp.SRem or IrBinOp.UDiv or IrBinOp.URem:
                _usesDiv128 = true;
                T(b.Op is IrBinOp.SDiv or IrBinOp.SRem ? "call __cx_sdivmod128" : "call __cx_udivmod128");
                if (b.Op is IrBinOp.SRem or IrBinOp.URem) { T("movq %r8, %rax"); T("movq %r9, %rdx"); }
                break;
            case IrBinOp.Shl or IrBinOp.LShr or IrBinOp.AShr:
            {
                /* shld/shrd and the shift take the count modulo 64; a count
                   of 64 or more then moves one half into the other. */
                string done = NewLocal();
                T("andl $127, %ecx");
                if (b.Op == IrBinOp.Shl)
                {
                    T("shldq %cl, %rax, %rdx");
                    T("shlq %cl, %rax");
                    T("testb $64, %cl");
                    T($"je {done}");
                    T("movq %rax, %rdx");
                    T("xorl %eax, %eax");
                }
                else
                {
                    bool arith = b.Op == IrBinOp.AShr;
                    T("shrdq %cl, %rdx, %rax");
                    T(arith ? "sarq %cl, %rdx" : "shrq %cl, %rdx");
                    T("testb $64, %cl");
                    T($"je {done}");
                    T("movq %rdx, %rax");
                    T(arith ? "sarq $63, %rdx" : "xorl %edx, %edx");
                }
                L($"{done}:");
                break;
            }
        }
        Put(b.Dst, "rax");
        PutHi(b.Dst, "rdx");
    }

    private void Unary(IrUnary u)
    {
        Get(u.A, "rax");
        if (u.Dst.Type != IrType.I128)
        {
            string w = Peephole && Bytes(u.Dst.Type) <= 4 ? "l %eax" : "q %rax";
            T((u.Op == IrUnOp.Neg ? "neg" : "not") + w);
            Put(u.Dst, "rax");
            return;
        }
        GetHi(u.A, "rdx");
        if (u.Op == IrUnOp.Neg)
        {
            T("negq %rax");        // CF: the low half was not zero
            T("adcq $0, %rdx");
            T("negq %rdx");
        }
        else { T("notq %rax"); T("notq %rdx"); }
        Put(u.Dst, "rax");
        PutHi(u.Dst, "rdx");
    }

    private static string Cc(IrCmp c) => c switch
    {
        IrCmp.Eq => "e", IrCmp.Ne => "ne",
        IrCmp.Slt => "l", IrCmp.Sle => "le", IrCmp.Sgt => "g", IrCmp.Sge => "ge",
        IrCmp.Ult => "b", IrCmp.Ule => "be", IrCmp.Ugt => "a", _ => "ae",
    };

    private static string Invert(string cc) => cc switch
    {
        "e" => "ne", "ne" => "e", "l" => "ge", "ge" => "l", "le" => "g", "g" => "le",
        "b" => "ae", "ae" => "b", "be" => "a", _ => "be",
    };

    private void Compare(IrCompare c)
    {
        string cc;
        var t = TypeOf(c.A);
        if (t != IrType.I128)
        {
            int n = Bytes(t);
            bool bFirst = Passed(c.B);
            if (bFirst) Get(c.B, "rcx");
            Get(c.A, "rax");
            string o = bFirst ? R("rcx", n) : Opnd(c.B, n) ?? Fetch(c.B, n);
            T($"cmp{Suffix(n)} {o}, {R("rax", n)}");   // a - b
            cc = Cc(c.Cc);
        }
        else if (c.Cc is IrCmp.Eq or IrCmp.Ne)
        {
            Get(c.A, "rax"); GetHi(c.A, "rdx");
            Get(c.B, "rcx"); GetHi(c.B, "rsi");
            T("xorq %rcx, %rax");
            T("xorq %rsi, %rdx");
            T("orq %rdx, %rax");
            cc = Cc(c.Cc);
        }
        else
        {
            /* The flags of x - y across both halves give x < y: CF unsigned,
               SF != OF signed. a > b and a <= b are b < a and its negation. */
            bool swap = c.Cc is IrCmp.Sgt or IrCmp.Sle or IrCmp.Ugt or IrCmp.Ule;
            var (x, y) = swap ? (c.B, c.A) : (c.A, c.B);
            Get(x, "rax"); GetHi(x, "rdx");
            Get(y, "rcx"); GetHi(y, "rsi");
            T("cmpq %rcx, %rax");
            T("sbbq %rsi, %rdx");
            cc = c.Cc switch
            {
                IrCmp.Slt or IrCmp.Sgt => "l",
                IrCmp.Sge or IrCmp.Sle => "ge",
                IrCmp.Ult or IrCmp.Ugt => "b",
                _ => "ae",
            };
        }
        if (_fused.Contains(c.Dst.Id)) { _flags = cc; return; }   // the brif next reads the flags
        T($"set{cc} %al");
        T("movzbl %al, %eax");
        Put(c.Dst, "rax");
    }

    private void Convert(IrConvert c)
    {
        var from = TypeOf(c.A);
        var to = c.Dst.Type;
        Get(c.A, "rax");
        switch (c.Kind)
        {
            case IrConv.Trunc:
                if (to == IrType.Bool) T("andl $1, %eax");
                break;
            case IrConv.ZExt:
                switch (from)
                {
                    case IrType.Bool or IrType.I8: T("movzbl %al, %eax"); break;
                    case IrType.I16: T("movzwl %ax, %eax"); break;
                    case IrType.I32: T("movl %eax, %eax"); break;
                }
                if (to == IrType.I128) { Put(c.Dst, "rax"); Const(0, "rdx"); PutHi(c.Dst, "rdx"); return; }
                break;
            case IrConv.SExt:
                switch (from)
                {
                    case IrType.I8: T("movsbq %al, %rax"); break;
                    case IrType.I16: T("movswq %ax, %rax"); break;
                    case IrType.I32: T("movslq %eax, %rax"); break;
                }
                if (to == IrType.I128)
                {
                    Put(c.Dst, "rax");
                    T("movq %rax, %rdx");
                    T("sarq $63, %rdx");
                    PutHi(c.Dst, "rdx");
                    return;
                }
                break;
            /* PtrToInt and IntToPtr: the same 64 bits. */
        }
        Put(c.Dst, "rax");
    }

    private void Call(IrCall c)
    {
        int agg = c.AggDst != null ? c.AggSize : 0;
        bool sret = agg > 16;
        var locs = Assign(c.Args.Select(a => (TypeOf(a.Value), a.AggSize)), sret, out int stackBytes);

        /* The stack arguments first, then every register word staged in the
           frame, then the registers loaded together: rep movsb would clobber
           rdi, rsi and rcx if a register were loaded before a copy. */
        if (stackBytes > 0) T($"subq ${stackBytes}, %rsp");
        int regs = sret ? 1 : 0;
        for (int i = 0; i < c.Args.Count; i++)
        {
            var a = c.Args[i];
            var loc = locs[i];
            if (loc.Reg >= 0) regs = Math.Max(regs, loc.Reg + loc.Words);
            if (a.AggSize > 0)
            {
                Get(a.Value, "rsi");
                if (loc.Reg >= 0) T($"leaq {_stage + 8 * loc.Reg}(%rbp), %rdi");
                else T($"leaq {loc.Stack}(%rsp), %rdi");
                CopyBytes(a.AggSize);
                continue;
            }
            Get(a.Value, "rax");
            string at = loc.Reg >= 0 ? $"{_stage + 8 * loc.Reg}(%rbp)" : $"{loc.Stack}(%rsp)";
            T($"movq %rax, {at}");
            if (loc.Words == 2)
            {
                GetHi(a.Value, "rax");
                T($"movq %rax, {(loc.Reg >= 0 ? $"{_stage + 8 * loc.Reg + 8}(%rbp)" : $"{loc.Stack + 8}(%rsp)")}");
            }
        }
        if (sret) { Get(c.AggDst!, "rax"); T($"movq %rax, {_stage}(%rbp)"); }
        for (int r = 0; r < regs; r++) T($"movq {_stage + 8 * r}(%rbp), %{ArgRegs[r]}");

        if (c.Callee is IrSym s) T($"call {s.Name}");
        else { Get(c.Callee, "r11"); T("call *%r11"); }
        if (stackBytes > 0) T($"addq ${stackBytes}, %rsp");

        if (c.Dst != null)
        {
            Put(c.Dst, "rax");
            if (c.Dst.Type == IrType.I128) PutHi(c.Dst, "rdx");
        }
        else if (agg > 0 && !sret)
        {
            /* Up to 16 bytes came back in rax and rdx. */
            T($"movq %rax, {_scratch}(%rbp)");
            T($"movq %rdx, {_scratch + 8}(%rbp)");
            Get(c.AggDst!, "rdi");
            T($"leaq {_scratch}(%rbp), %rsi");
            CopyBytes(agg);
        }
    }

    /* Sequentially consistent on x86-64 (the mapping C11 compilers use): a
       load is a plain mov, and everything that writes is a locked
       instruction - xchg with memory locks by itself - so no load or store
       moves across it. A cmpxchg that succeeds leaves rax as it was, the
       expected value; no reader of a 4-byte value trusts the upper half of
       its home (a zext clears it), so that needs nothing. */
    private void Atomic(IrAtomic a)
    {
        int n = Bytes(a.Type);
        string s = Suffix(n);
        Get(a.Addr, "rcx");
        if (a.A != null) Get(a.A, "rax");
        if (a.B != null) Get(a.B, "rdx");
        switch (a.Op)
        {
            case IrAtomicOp.Load: T($"mov{s} (%rcx), {R("rax", n)}"); break;
            case IrAtomicOp.Store:
            case IrAtomicOp.Xchg: T($"xchg{s} {R("rax", n)}, (%rcx)"); break;
            case IrAtomicOp.Add: T($"lock xadd{s} {R("rax", n)}, (%rcx)"); break;
            case IrAtomicOp.Cas: T($"lock cmpxchg{s} {R("rdx", n)}, (%rcx)"); break;
        }
        if (a.Dst != null) Put(a.Dst, "rax");
    }

    private void Syscall(IrSyscall s)
    {
        for (int i = 0; i < SyscallRegs.Length; i++)
        {
            if (i + 1 < s.Args.Count) Get(s.Args[i + 1], SyscallRegs[i]);
            else Const(0, SyscallRegs[i]);
        }
        Get(s.Args[0], "rax");
        if (SyscallPage)
        {
            T($"shlq ${SyscallStubShift}, %rax");
            T("addq __cx_sysbase(%rip), %rax");
            T("call *%rax");   // the stub puts the number in eax itself
        }
        else T("syscall");
        Put(s.Dst, "rax");
    }

    // ---- terminators ----
    private void EmitTerm(IrTerm t, int next)
    {
        switch (t)
        {
            case IrJump j:
                if (j.Target != next) T($"jmp {Label(j.Target)}");
                break;
            case IrBranch br:
            {
                string cc = "ne";
                if (br.Cond is IrReg c && _fused.Contains(c.Id)) cc = _flags!;
                else { Get(br.Cond, "rax"); T("testb %al, %al"); }
                if (Peephole && br.Then == next) { T($"j{Invert(cc)} {Label(br.Else)}"); break; }
                T($"j{cc} {Label(br.Then)}");
                if (br.Else != next) T($"jmp {Label(br.Else)}");
                break;
            }
            case IrSwitch sw:
            {
                var ty = TypeOf(sw.Value);
                int n = Bytes(ty);
                Get(sw.Value, "rax");
                if (ty == IrType.I128) GetHi(sw.Value, "rdx");
                foreach (var (v, target) in sw.Cases)
                {
                    var k = new IrConst(ty, v);
                    Get(k, "rcx");
                    if (ty != IrType.I128)
                    {
                        T($"cmp{Suffix(n)} {R("rcx", n)}, {R("rax", n)}");
                        T($"je {Label(target)}");
                        continue;
                    }
                    string miss = NewLocal();
                    GetHi(k, "rsi");
                    T("cmpq %rcx, %rax");
                    T($"jne {miss}");
                    T("cmpq %rsi, %rdx");
                    T($"je {Label(target)}");
                    L($"{miss}:");
                }
                if (sw.Default != next) T($"jmp {Label(sw.Default)}");
                break;
            }
            case IrRet r:
                if (r.Value != null)
                {
                    Get(r.Value, "rax");
                    if (TypeOf(r.Value) == IrType.I128) GetHi(r.Value, "rdx");
                }
                Restore();
                T("leave");
                T("ret");
                break;
            case IrRetAgg ra:
                Get(ra.Src, "rsi");
                if (_hasSret)
                {
                    T($"movq {_sret}(%rbp), %rdi");
                    CopyBytes(ra.Size);
                    T($"movq {_sret}(%rbp), %rax");   // System V hands the pointer back
                }
                else
                {
                    T($"leaq {_scratch}(%rbp), %rdi");
                    CopyBytes(ra.Size);
                    T($"movq {_scratch}(%rbp), %rax");
                    T($"movq {_scratch + 8}(%rbp), %rdx");
                }
                Restore();
                T("leave");
                T("ret");
                break;
        }
    }

    /* i128 divide and remainder, emitted once when used. Not System V:
       the dividend comes in rdx:rax, the divisor in rsi:rcx; the quotient
       goes back in rdx:rax and the remainder in r9:r8. A zero divisor
       faults as a native divide does (#DE). */
    private void EmitDiv128()
    {
        L(".text");
        L("__cx_udivmod128:");
        T("movq %rcx, %rdi");
        T("orq %rsi, %rdi");
        T("jnz 1f");
        T("divl %edi");               // by zero: #DE
        L("1:");
        T("xorl %r8d, %r8d");
        T("xorl %r9d, %r9d");
        T("movl $128, %r10d");
        /* Shift-subtract, one quotient bit a round: shift the dividend's top
           bit into the remainder, and subtract the divisor when it fits. The
           shift never carries out of the remainder: before it, the remainder
           is at most the dividend's bits read so far, below 2^127. */
        L("2:");
        T("addq %rax, %rax");
        T("adcq %rdx, %rdx");
        T("adcq %r8, %r8");
        T("adcq %r9, %r9");
        T("movq %r8, %r11");
        T("movq %r9, %rdi");
        T("subq %rcx, %r11");
        T("sbbq %rsi, %rdi");
        T("jb 3f");
        T("movq %r11, %r8");
        T("movq %rdi, %r9");
        T("orq $1, %rax");
        L("3:");
        T("decl %r10d");
        T("jnz 2b");
        T("ret");

        /* Signed: divide the magnitudes; the quotient is negative when the
           signs differ, the remainder takes the dividend's. The most negative
           value over -1 has no quotient, and traps. */
        L("__cx_sdivmod128:");
        T("movq %rcx, %rdi");
        T("andq %rsi, %rdi");
        T("cmpq $-1, %rdi");
        T("jne 1f");
        T("testq %rax, %rax");
        T("jne 1f");
        T("movabsq $0x8000000000000000, %rdi");
        T("cmpq %rdi, %rdx");
        T("jne 1f");
        T("ud2");
        L("1:");
        T("movq %rdx, %r10");
        T("sarq $63, %r10");          // the dividend's sign: 0 or -1
        T("movq %rsi, %r11");
        T("sarq $63, %r11");          // the divisor's
        T("pushq %r10");
        T("pushq %r11");
        T("xorq %r10, %rax");         // |x| = (x ^ s) - s
        T("xorq %r10, %rdx");
        T("subq %r10, %rax");
        T("sbbq %r10, %rdx");
        T("xorq %r11, %rcx");
        T("xorq %r11, %rsi");
        T("subq %r11, %rcx");
        T("sbbq %r11, %rsi");
        T("call __cx_udivmod128");
        T("popq %r11");
        T("popq %r10");
        T("xorq %r10, %r11");         // the quotient's sign
        T("xorq %r11, %rax");
        T("xorq %r11, %rdx");
        T("subq %r11, %rax");
        T("sbbq %r11, %rdx");
        T("xorq %r10, %r8");
        T("xorq %r10, %r9");
        T("subq %r10, %r8");
        T("sbbq %r10, %r9");
        T("ret");
    }

    private int _locals;
    private string NewLocal() => $".Lx{_locals++}";

    private void L(string s) => _o.Append(s).Append('\n');
    private void T(string s) => _o.Append("    ").Append(s).Append('\n');
}
