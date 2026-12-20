// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using CXEX.Lang.Ast;
using CXEX.Lang.Diagnostics;
using CXEX.Lang.IR;
using CXEX.Lang.Lexer;
using CXEX.Lang.Parsing;
using CXEX.Lang.Sema;
using CXEX.Tests.Differential;
using Xunit;

namespace CXEX.Tests.Unit;

/// <summary>
/// The x86-64 target (roadmap step 6b3) where no Linux host is needed: the
/// layout the front end gives each target, the IR at 8-byte pointers pinned
/// by a golden file, and every X program in the tree through the back end and
/// clang's assembler. Running the programs is <see cref="X64RunTests"/>.
/// </summary>
[Trait(Categories.Key, Categories.Unit)]
public class X64BackEndTests
{
    private static (SemaContext Ctx, IrModule Ir) Lower(string source, XTarget target)
    {
        var diag = new DiagnosticBag();
        var unit = new Parser(new Lexer(source, "t.xfxn", diag).Tokenize(), diag).Parse();
        var ctx = new Resolver(diag, target).Resolve(unit);
        var tc = new TypeChecker(ctx, diag);
        if (!diag.HasErrors) tc.Check(unit);
        Assert.False(diag.HasErrors, string.Join('\n', diag.Items.Select(d => $"{d.Span.Line}:{d.Span.Col} {d.Message}")));
        return (ctx, new IrLowering(ctx, tc.LocalTypes, diag).Lower(unit));
    }

    private const string Shapes =
        "struct s { a: u32, b: u64, c: u8 }\n" +
        "struct p { a: u32, q: *u8 }\n" +
        "struct w { a: u32, v: u128 }\n" +
        "enum e { none, one { x: u64 }, two { y: u32 } }\n" +
        "fn main() -> i32 { return 0; }\n";

    /* On x86-32 every field is on 4, as X has always been; on x86-64 a u64
       or a pointer is on 8 and an i128 on 16, as System V lays out C, and a
       sum type's payload starts on its own alignment. */
    [Theory]
    [InlineData("x86_32", 4, 16, 4, 8, 4, 20, 4, 12)]
    [InlineData("x86_64", 8, 24, 8, 16, 16, 32, 8, 16)]
    public void Layout_follows_the_target(string name, int bAt, int sSize, int qAt, int pSize, int vAt, int wSize, int payloadAt, int eSize)
    {
        var (ctx, _) = Lower(Shapes, XTarget.Parse(name)!);
        var s = ctx.Structs["s"];
        Assert.Equal(bAt, ctx.FieldOffset(s, "b"));
        Assert.Equal(bAt + 8, ctx.FieldOffset(s, "c"));
        Assert.Equal(sSize, ctx.StructSize(s.Fields));
        Assert.Equal(qAt, ctx.FieldOffset(ctx.Structs["p"], "q"));
        Assert.Equal(pSize, ctx.StructSize(ctx.Structs["p"].Fields));
        Assert.Equal(vAt, ctx.FieldOffset(ctx.Structs["w"], "v"));
        Assert.Equal(wSize, ctx.StructSize(ctx.Structs["w"].Fields));
        Assert.Equal(payloadAt, ctx.PayloadOffset(ctx.Enums["e"]));
        Assert.Equal(payloadAt, ctx.FieldOffset(ctx.Structs["e"], "$body"));
        Assert.Equal(eSize, ctx.SizeOf(new NamedType("e")));
    }

    [Fact]
    public void A_usize_is_as_wide_as_the_target_pointer()
    {
        const string src = "global g: usize = 0xFFFF_FFFF_FFFFusize;\nfn main() -> i32 { return 0; }\n";
        var (_, ir) = Lower(src, XTarget.X86_64);
        Assert.Equal(8, ir.PointerBytes);
        Assert.Equal(8, ir.Globals.Single(x => x.Name == "g").Size);

        var diag = new DiagnosticBag();
        var unit = new Parser(new Lexer(src, "t.xfxn", diag).Tokenize(), diag).Parse();
        var ctx = new Resolver(diag, XTarget.X86_32).Resolve(unit);
        new TypeChecker(ctx, diag).Check(unit);
        Assert.Contains(diag.Items, d => d.Message.Contains("does not fit in usize", StringComparison.Ordinal));
    }

    /* The golden programs lowered at 8-byte pointers: the text the back end
       reads, pinned. Regenerate with `cxk ir --no-prelude --target x86_64`
       minus its `==` line, and review it by hand. */
    [Fact]
    public void The_x86_64_IR_text_matches_the_golden_file()
    {
        string dir = Path.Combine(Requires.Repo(), "devkit", "tests", "ir", "golden");
        var progs = Directory.GetFiles(dir, "*.xfxn").Where(p => File.Exists(Path.ChangeExtension(p, ".x86_64.ir"))).ToList();
        Assert.NotEmpty(progs);
        foreach (var p in progs)
        {
            var (_, ir) = Lower(File.ReadAllText(p), XTarget.X86_64);
            Assert.Empty(IrVerifier.Verify(ir));
            string want = File.ReadAllText(Path.ChangeExtension(p, ".x86_64.ir")).Replace("\r\n", "\n");
            Assert.Equal(want, IrPrinter.Print(ir));
        }
    }

    /* Every X program in the tree, as IrTests lists them, compiled for x86-64
       to an object: lowered, verified, emitted and assembled by clang for
       x86_64-elf. Nothing runs here; a back end that emits what the
       assembler refuses, or throws on an instruction, fails. */
    [Fact]
    public void Every_X_program_in_the_tree_compiles_for_x86_64()
    {
        string repo = Requires.Repo();
        string cxk = Requires.Cxk();
        Requires.Toolchain();
        string os = Path.Combine(repo, "os");
        string tests = Path.Combine(repo, "devkit", "tests");
        string[] std = { "-I", Path.Combine(os, "std") };
        string[] xc = CXEX.Tests.Differential.HostBuild.XcIncludes(os).Append("--no-prelude").ToArray();
        IEnumerable<string> In(string d) => Directory.Exists(d) ? Directory.GetFiles(d, "*.xfxn").OrderBy(p => p, StringComparer.Ordinal) : Array.Empty<string>();
        var programs = In(Path.Combine(os, "apps")).Concat(In(Path.Combine(os, "std"))).Select(p => (p, std))
            .Concat(In(Path.Combine(os, "xc")).Where(p => Path.GetFileNameWithoutExtension(p) is var n && (n == "xc" || n.EndsWith("dump", StringComparison.Ordinal))).Select(p => (p, xc)))
            .Concat(new[] { "run", "interop", "interop64" }.SelectMany(d => In(Path.Combine(tests, "lang", d)))
                .Concat(In(Path.Combine(tests, "ir", "run"))).Concat(In(Path.Combine(tests, "ir", "golden"))).Concat(In(Path.Combine(tests, "x64", "run")))
                .Select(p => (p, new[] { "--no-prelude" })))
            .ToList();
        Assert.True(programs.Count >= 40, $"only {programs.Count} programs found");

        using var work = new HostBuild.Workspace("x64obj");
        var failures = new List<string>();
        foreach (var (src, args) in programs)
        {
            string obj = Path.Combine(work.Path, Path.GetFileName(Path.GetDirectoryName(src)) + "_" + Path.GetFileNameWithoutExtension(src) + ".o");
            var r = HostBuild.Run(cxk, new[] { "compile", src, obj, "--object", "--target", "x86_64" }.Concat(args), repo);
            if (r.ExitCode != 0 || !File.Exists(obj))
                failures.Add($"{Path.GetRelativePath(repo, src)}: exit {r.ExitCode}\n{string.Join('\n', r.All.Split('\n').Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)).Take(8))}");
        }
        Assert.True(failures.Count == 0, $"{failures.Count} of {programs.Count} did not compile for x86-64:\n" + string.Join("\n\n", failures));
    }

    /* The prelude `cxk` puts in front of a program compiled for x86-64 has
       that machine's wrappers (roadmap step 6d1a): no syscall wrapper cuts a
       pointer or a u64 to 32 bits, which the x86-32 ones do to fill a u32
       register or a pair. Checked through `cxk ir`, so the target has to reach
       the prelude from the command line. */
    [Fact]
    public void The_x86_64_prelude_passes_pointers_and_u64s_whole()
    {
        string repo = Requires.Repo();
        string cxk = Requires.Cxk();
        string os = Path.Combine(repo, "os");
        var r = HostBuild.Run(cxk, new[] { "ir", Path.Combine(os, "apps", "hi.xfxn"), "--target", "x86_64", "-I", Path.Combine(os, "std") }, repo);
        Assert.True(r.ExitCode == 0, r.All);

        string[] wrappers = { "console_write", "file_read", "file_seek", "vm_map", "exec_path" };
        foreach (string w in wrappers)
        {
            int at = r.StdOut.IndexOf($"fn @{w}(", StringComparison.Ordinal);
            Assert.True(at >= 0, $"@{w} is not in the IR");
            int end = r.StdOut.IndexOf("\n}", at, StringComparison.Ordinal);
            string body = r.StdOut[at..end];
            Assert.True(!body.Contains("trunc i64", StringComparison.Ordinal), $"@{w} cuts a 64-bit argument:\n{body}");
        }
    }

    /* The register report (2.8a′4c) on a program worked by hand. In `one`,
       the loop is b1..b4 and b5 follows it: six slot loads in the loop at
       8 and one after it at 1 make 49; three stores before it and two in it
       make 3 + 16. Its `continue` is a second edge back to the same header,
       and must not count as a second loop; `two`'s nested loop does. */
    private const string Looped =
        "fn straight(a: u32) -> u32 { return a + 1; }\n" +
        "fn one(n: u32) -> u32 { let s: u32 = 0; let i: u32 = 0; while (i < n) { i += 1; if (i == 3) { continue; } s += i; } return s; }\n" +
        "fn two(n: u32) -> u32 { let s: u32 = 0; let i: u32 = 0; while (i < n) { let j: u32 = 0; while (j < i) { s += j; j += 1; } i += 1; } return s; }\n" +
        "fn _start() -> void { let x: u32 = straight(1) + one(5) + two(4); }\n";

    [Fact]
    public void The_register_report_counts_homes_and_slots_weighted_by_loop_depth()
    {
        /* With the allocator and the peephole off every value has a home,
           so each count is what the frame-only back end makes. */
        var (_, ir) = Lower(Looped, XTarget.X86_64);
        var regs = new System.Text.StringBuilder();
        string asm = new CXEX.Lang.CodeGen.X64Emitter(ir) { SyscallPage = false, Regs = regs, Allocate = false, Peephole = false, Forward = false }.Emit();
        string plain = new CXEX.Lang.CodeGen.X64Emitter(ir) { SyscallPage = false, Allocate = false, Peephole = false, Forward = false }.Emit();
        Assert.Equal(plain, asm);   // the report changes nothing emitted
        var lines = regs.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("fn straight vregs 3 regs 0 spills 3 reloads 3 loads 1 stores 1 depth 0", lines[0]);
        Assert.Equal("fn one vregs 12 regs 0 spills 82 reloads 82 loads 49 stores 19 depth 1", lines[1]);
        Assert.StartsWith("fn two vregs 15 ", lines[2], StringComparison.Ordinal);
        Assert.EndsWith(" depth 2", lines[2], StringComparison.Ordinal);
        Assert.Equal(4, lines.Length);

        /* Every home access is counted: unweighted, as in `straight`, the
           report's spills and reloads are the movs to and from (%rbp) that
           are not slot traffic or the frame's own. */
        int text = asm.IndexOf("straight:", StringComparison.Ordinal);
        string body = asm[text..asm.IndexOf("one:", text, StringComparison.Ordinal)];
        Assert.Equal(3, body.Split('\n').Count(l => l.Contains("movq %", StringComparison.Ordinal) && l.EndsWith("(%rbp)", StringComparison.Ordinal)));
    }

    /* Register allocation (roadmap 2.8a′4c; CX_X_CODEGEN.md §4). `one` and
       `two` fit in registers: no home, no slot traffic. Neither calls, so
       their values take caller-saved registers (§4.2), and the only
       callee-saved one `one` uses is rbx, where the prologue puts its
       parameter: saved once and given back before the return, and none of
       the other four saved. */
    [Fact]
    public void The_allocator_keeps_small_functions_out_of_the_frame()
    {
        var (_, ir) = Lower(Looped, XTarget.X86_64);
        var regs = new System.Text.StringBuilder();
        string asm = new CXEX.Lang.CodeGen.X64Emitter(ir) { SyscallPage = false, Regs = regs, Forward = false }.Emit();
        var lines = regs.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("fn straight vregs 0 regs 3 spills 0 reloads 0 loads 0 stores 0 depth 0", lines[0]);
        Assert.Equal("fn one vregs 0 regs 7 spills 0 reloads 0 loads 0 stores 0 depth 1", lines[1]);
        Assert.StartsWith("fn two vregs 0 ", lines[2], StringComparison.Ordinal);
        Assert.Contains(" spills 0 reloads 0 loads 0 stores 0 ", lines[2], StringComparison.Ordinal);

        int text = asm.IndexOf("one:", StringComparison.Ordinal);
        string body = asm[text..asm.IndexOf("two:", text, StringComparison.Ordinal)];
        var save = System.Text.RegularExpressions.Regex.Matches(body, @"movq %rbx, (-\d+)\(%rbp\)");
        Assert.True(save.Count == 1, $"one saves %rbx {save.Count} times");
        Assert.Contains($"    movq {save[0].Groups[1].Value}(%rbp), %rbx\n    leave\n", body);
        foreach (string r in new[] { "r12", "r13", "r14", "r15" })
            Assert.DoesNotContain($"%{r}", body);
    }

    /* Caller-saved registers (§4.2): a value live across a call is in a
       callee-saved register, since the callee may change the others; one
       live across nothing that touches them may be in one of those. In
       `across`, s and i outlive each call to `id`: after the call, no
       caller-saved register is read before something writes it. In `alone`
       nothing is called, and s and i are in caller-saved registers. */
    [Fact]
    public void A_value_live_across_a_call_is_not_in_a_caller_saved_register()
    {
        const string src =
            "fn id(x: u32) -> u32 { return x; }\n" +
            "fn across(n: u32) -> u32 { let s: u32 = 0; let i: u32 = 0; while (i < n) { s += id(i); i += 1; } return s; }\n" +
            "fn alone(n: u32) -> u32 { let s: u32 = 0; let i: u32 = 0; while (i < n) { s += i; i += 1; } return s; }\n" +
            "fn _start() -> void { let x: u32 = across(3) + alone(3); }\n";
        var (_, ir) = Lower(src, XTarget.X86_64);
        string asm = new CXEX.Lang.CodeGen.X64Emitter(ir) { SyscallPage = false }.Emit();
        string Body(string fn, string next)
        {
            int at = asm.IndexOf(fn + ":", StringComparison.Ordinal);
            return asm[at..asm.IndexOf(next + ":", at, StringComparison.Ordinal)];
        }
        string across = Body("across", "alone"), alone = Body("alone", "_start");
        string[][] caller =
        {
            new[] { "%rsi", "%esi", "%si" }, new[] { "%rdi", "%edi", "%di" },
            new[] { "%r8" }, new[] { "%r9" }, new[] { "%r10" }, new[] { "%r11" },
        };
        int Which(string operand) => Array.FindIndex(caller, names => names.Any(n => operand.StartsWith(n, StringComparison.Ordinal)));
        const string Call = "    call id\n";
        int at = across.IndexOf(Call, StringComparison.Ordinal);
        Assert.True(at > 0, across);
        var written = new bool[caller.Length];
        foreach (var line in across[(at + Call.Length)..].Split('\n'))
        {
            if (line.Contains("jmp", StringComparison.Ordinal)) break;
            var parts = line.Trim().Split(' ', 2);
            if (parts.Length < 2) continue;
            var ops = parts[1].Split(", ");
            for (int k = 0; k < ops.Length; k++)
            {
                int r = Which(ops[k]);
                if (r < 0) continue;
                if (k == ops.Length - 1 && ops.Length > 1 && parts[0].StartsWith("mov", StringComparison.Ordinal)) written[r] = true;
                else Assert.True(written[r], $"across reads {caller[r][0]} after the call before writing it:\n{across}");
            }
        }
        Assert.Contains("%r12", across);   // s or i: rbx holds n

        var regs = new System.Text.StringBuilder();
        new CXEX.Lang.CodeGen.X64Emitter(ir) { SyscallPage = false, Regs = regs }.Emit();
        Assert.Contains(" spills 0 reloads 0 loads 0 stores 0 ",
            regs.ToString().Split('\n').Single(l => l.StartsWith("fn alone ", StringComparison.Ordinal)), StringComparison.Ordinal);
        foreach (string r in new[] { "%r12", "%r13", "%r14", "%r15" }) Assert.DoesNotContain(r, alone);
    }

    /* A local whose address is taken is in memory whatever the pressure, or
       a write through the pointer would be lost (§4.1). The report's slot
       loads and stores are the ones left in memory. */
    [Fact]
    public void A_slot_whose_address_escapes_stays_in_memory()
    {
        const string src =
            "fn poke(p: *u32, v: u32) -> void { *p = v; }\n" +
            "fn mine() -> u32 { let y: u32 = 3; let z: u32 = 4; poke(&y, z); return y + z; }\n" +
            "fn _start() -> void { let x: u32 = mine(); }\n";
        var (_, ir) = Lower(src, XTarget.X86_64);
        var regs = new System.Text.StringBuilder();
        string asm = new CXEX.Lang.CodeGen.X64Emitter(ir) { SyscallPage = false, Regs = regs, Forward = false }.Emit();
        string mine = regs.ToString().Split('\n').Single(l => l.StartsWith("fn mine ", StringComparison.Ordinal));
        Assert.Equal("fn mine vregs 0 regs 5 spills 0 reloads 0 loads 1 stores 1 depth 0", mine);   // y's; z is in a register
        int text = asm.IndexOf("mine:", StringComparison.Ordinal);
        string body = asm[text..asm.IndexOf("_start:", text, StringComparison.Ordinal)];
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(body, @"leaq -\d+\(%rbp\)").Count);   // y's store, &y, y's load
    }

    /* Division by a constant (2.8a′4c; CX_X_CODEGEN.md §5) is a shift or a
       multiply: no divide instruction is left for a literal divisor, except
       0 (it must still fault) and a signed -1 (its overflow must still
       trap). x64/run/divconst.xfxn runs the results against the divide;
       here the choice is pinned, with two magic numbers any reference
       gives: u64 / 7 needs 65 bits (the add form, shift 2), i32 / 7 is
       0x92492493 at 2^34. */
    [Fact]
    public void A_constant_divisor_is_a_multiply_not_a_divide()
    {
        const string src =
            "fn u7(x: u64) -> u64 { return x / 7; }\n" +
            "fn s7(x: i32) -> i32 { return x / 7; }\n" +
            "fn many(x: u32, y: i64, z: u8, w: i16) -> u64 { return ((x / 255 + x % 1000 + x / 4096 + x % 65536) as u64) + " +
            "((y / -3 + y % 1000000007 + y / 4611686018427387904 + y % -9223372036854775807) as u64) + ((z / 3 + z % 10) as u64) + ((w / -10) as u64); }\n" +
            "fn zero(x: u32) -> u32 { return x / 0; }\n" +
            "fn minus(x: i64) -> i64 { return x / -1; }\n" +
            "fn _start() -> void { }\n";
        var (_, ir) = Lower(src, XTarget.X86_64);
        string asm = new CXEX.Lang.CodeGen.X64Emitter(ir) { SyscallPage = false }.Emit();
        string Body(string f) { int at = asm.IndexOf(f + ":\n", StringComparison.Ordinal); return asm[at..asm.IndexOf(".text", at, StringComparison.Ordinal)]; }
        var div = new System.Text.RegularExpressions.Regex(@"\bi?div[lq]\b");

        foreach (string f in new[] { "u7", "s7", "many" })
            Assert.False(div.IsMatch(Body(f)), $"{f} still divides:\n{Body(f)}");
        Assert.Contains("divl %ecx", Body("zero"));
        Assert.Contains("idivq %rcx", Body("minus"));
        Assert.Contains("    movabsq $2635249153387078803, %rcx\n    mulq %rcx\n", Body("u7"));
        Assert.Contains("    shrq $2, %rax\n", Body("u7"));
        Assert.Contains("    movl $2454267027, %ecx\n    imulq %rcx, %rax\n    sarq $34, %rax\n", Body("s7"));
    }

    /* The emitter's local improvements (CX_X_CODEGEN.md §3.5-3.7), pinned;
       x64/run/peephole.xfxn runs them. A copy of up to 64 bytes is movs,
       65 is rep movsb; a 32-bit add is addl, a 64-bit one addq; a compare
       read only by the brif after it leaves no 0/1 value and no home, one
       read twice keeps its value; and with Peephole off each is as before. */
    [Fact]
    public void Small_copies_narrow_operations_and_branches_on_flags()
    {
        const string src =
            "struct s64 { b: [64]u8 }\n" +
            "struct s65 { b: [65]u8 }\n" +
            "fn c64(d: *s64, s: *s64) -> void { *d = *s; }\n" +
            "fn c65(d: *s65, s: *s65) -> void { *d = *s; }\n" +
            "fn add32(a: u32, b: u32) -> u32 { return a + b; }\n" +
            "fn add64(a: u64, b: u64) -> u64 { return a + b; }\n" +
            "fn lt(a: i16, b: i16) -> u32 { if (a < b) { return 7; } return 9; }\n" +
            "fn two(a: u32, b: u32) -> u32 { let c: bool = a < b; let r: u32 = 0; if (c) { r = 1; } if (c) { r += 2; } return r; }\n" +
            "fn _start() -> void { }\n";
        var (_, ir) = Lower(src, XTarget.X86_64);
        var regs = new System.Text.StringBuilder();
        string asm = new CXEX.Lang.CodeGen.X64Emitter(ir) { SyscallPage = false, Regs = regs, Forward = false }.Emit();
        string old = new CXEX.Lang.CodeGen.X64Emitter(ir) { SyscallPage = false, Peephole = false, Forward = false }.Emit();
        static string Body(string a, string f) { int at = a.IndexOf(f + ":\n", StringComparison.Ordinal); return a[at..a.IndexOf(".text", at, StringComparison.Ordinal)]; }

        Assert.DoesNotContain("rep movsb", Body(asm, "c64"));
        Assert.Contains("    movq 56(%rsi), %rax\n    movq %rax, 56(%rdi)\n", Body(asm, "c64"));
        Assert.Contains("rep movsb", Body(asm, "c65"));
        Assert.Contains("addl %ecx, %eax", Body(asm, "add32"));
        Assert.Contains("addq %rcx, %rax", Body(asm, "add64"));
        Assert.Contains("    cmpw %cx, %ax\n    jge .Llt.b", Body(asm, "lt"));
        Assert.DoesNotContain("set", Body(asm, "lt"));
        Assert.Contains("fn lt vregs 0 ", regs.ToString());
        Assert.Contains("setb %al", Body(asm, "two"));

        Assert.Contains("rep movsb", Body(old, "c64"));
        Assert.Contains("addq %rcx, %rax", Body(old, "add32"));
        Assert.Contains("    setl %al\n", Body(old, "lt"));
        Assert.Contains("    testb %al, %al\n    jne .Llt.b", Body(old, "lt"));
    }

    /* Results passed on in rax and operands in place (roadmap limits3b,
       CX_X_CODEGEN.md §3.9), pinned; x64/run/forward.xfxn runs them. A
       result read once by the next instruction is left in rax: no put, no
       reload, no home; the second operand of a subtraction that is so is
       fetched first. A constant is an immediate where the instruction takes
       it, a 64-bit one only if it sign-extends from 32; a pool register is
       a source or an address where it is. With Forward off each is as
       before. */
    [Fact]
    public void Results_pass_in_rax_and_operands_are_taken_where_they_are()
    {
        const string src =
            "fn inc(a: u32) -> u32 { return a + 1; }\n" +
            "fn cp(d: *u64, s: *u64, n: u32) -> void { let k: u32 = 0; while (k < n) { d[k] = s[k]; k += 1; } }\n" +
            "fn sb(a: u32, b: u32) -> u32 { return a - b * 3; }\n" +
            "fn fits(x: u64) -> u64 { return x + 0x7FFFFFFF; }\n" +
            "fn wide(x: u64) -> u64 { return x + 0x80000000; }\n" +
            "fn neg(x: u64) -> u64 { return x - 0xFFFFFFFF80000000; }\n" +
            "fn put(p: *u8) -> void { *p = 255; }\n" +
            "fn _start() -> void { }\n";
        var (_, ir) = Lower(src, XTarget.X86_64);
        CXEX.Lang.IR.IrPropagate.Run(ir);   // as `cxk asm` emits it: parameters are their registers
        var regs = new System.Text.StringBuilder();
        var plainRegs = new System.Text.StringBuilder();
        string asm = new CXEX.Lang.CodeGen.X64Emitter(ir) { SyscallPage = false }.Emit();
        string old = new CXEX.Lang.CodeGen.X64Emitter(ir) { SyscallPage = false, Forward = false }.Emit();
        new CXEX.Lang.CodeGen.X64Emitter(ir) { SyscallPage = false, Allocate = false, Regs = regs }.Emit();
        new CXEX.Lang.CodeGen.X64Emitter(ir) { SyscallPage = false, Allocate = false, Forward = false, Regs = plainRegs }.Emit();
        static string Body(string a, string f) { int at = a.IndexOf(f + ":\n", StringComparison.Ordinal); return a[at..a.IndexOf(".text", at, StringComparison.Ordinal)]; }

        Assert.Contains("    addl $1, %eax\n", Body(asm, "inc"));
        Assert.Contains("    imulq $8, %rax, %rax\n", Body(asm, "cp"));
        Assert.Contains("    movq (%rax), %rax\n", Body(asm, "cp"));         // the address passed on
        Assert.DoesNotContain("movq %rax, %rcx\n    movq (%rcx)", Body(asm, "cp"));
        Assert.True(Body(asm, "sb").Contains("    imull $3, %eax, %eax\n    movq %rax, %rcx\n", StringComparison.Ordinal), Body(asm, "sb"));
        Assert.Contains(", %rax\n    subl %ecx, %eax\n", Body(asm, "sb"));
        Assert.Contains("    addq $2147483647, %rax\n", Body(asm, "fits"));
        Assert.Contains("    movl $2147483648, %ecx\n    addq %rcx, %rax\n", Body(asm, "wide"));
        Assert.Contains("    subq $-2147483648, %rax\n", Body(asm, "neg"));
        Assert.Matches(@"movb \$-1, \(%r[a-z0-9]+\)", Body(asm, "put"));

        Assert.Contains("    movl $1, %ecx\n    addl %ecx, %eax\n", Body(old, "inc"));
        Assert.Contains("    movq (%rcx), %rax\n", Body(old, "cp"));
        Assert.DoesNotContain("imulq $", Body(old, "cp"));

        /* in the frame-only back end every value but those passed on has a
           home: fewer, and fewer stores to and loads from them */
        static int[] Count(string report, string f)
        {
            var w = report.Split('\n').Single(l => l.StartsWith($"fn {f} ", StringComparison.Ordinal)).Split(' ');
            return new[] { int.Parse(w[3]), int.Parse(w[7]), int.Parse(w[9]) };   // vregs, spills, reloads
        }
        var now = Count(regs.ToString(), "cp");
        var before = Count(plainRegs.ToString(), "cp");
        for (int k = 0; k < 3; k++) Assert.True(now[k] < before[k], $"cp: {string.Join(' ', now)} against {string.Join(' ', before)}");
    }

    /* x86_32 has no back end since roadmap step 6d3c: `compile` and `asm`
       refuse it by name rather than emitting anything, and a dump verb with
       no --target works for x86-64. `cxk ir` shows the default, since it
       still lowers for both and the two print differently. */
    [Fact]
    public void X86_32_has_no_back_end_and_every_verb_defaults_to_x86_64()
    {
        string repo = Requires.Repo();
        string cxk = Requires.Cxk();
        string os = Path.Combine(repo, "os");
        string hi = Path.Combine(os, "apps", "hi.xfxn");
        string[] std = { "-I", Path.Combine(os, "std") };
        using var work = new HostBuild.Workspace("x86_32-refused");

        foreach (var cmd in new[] { new[] { "compile", hi, Path.Combine(work.Path, "hi.elf") }, new[] { "asm", hi } })
        {
            var r = HostBuild.Run(cxk, cmd.Concat(new[] { "--target", "x86_32" }).Concat(std), repo);
            Assert.True(r.ExitCode == 1, $"`cxk {cmd[0]} --target x86_32` exited {r.ExitCode}:\n{r.All}");
            Assert.Contains("no back end for x86_32", r.All, StringComparison.Ordinal);
        }
        Assert.False(File.Exists(Path.Combine(work.Path, "hi.s")), "`compile --target x86_32` wrote assembly");

        string Ir(params string[] target) =>
            HostBuild.Run(cxk, new[] { "ir", hi }.Concat(target).Concat(std), repo).StdOut;
        string byDefault = Ir();
        Assert.Equal(Ir("--target", "x86_64"), byDefault);
        Assert.NotEqual(Ir("--target", "x86_32"), byDefault);
    }
}
