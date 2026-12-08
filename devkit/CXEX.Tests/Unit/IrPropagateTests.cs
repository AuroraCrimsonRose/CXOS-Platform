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
/// Constant and copy propagation and dead code (roadmap 2.8a′4c,
/// <c>IrPropagate.cs</c>, <c>CX_X_CODEGEN.md</c> §3.4): the run programs
/// still return 0 when their IR after the pass is interpreted; every program
/// in the tree leaves the pass with IR the verifier accepts; and what the pass
/// must do, and must not, is pinned on small functions. That the X port
/// agrees is <c>SemaAsmDiffTests</c>; the programs compiled and run with the
/// pass on are <c>X64RunTests</c>.
/// </summary>
[Trait(Categories.Key, Categories.Unit)]
public class IrPropagateTests
{
    private static IrModule LowerText(string src, string name = "t.xfxn", XTarget? target = null)
    {
        var diag = new DiagnosticBag();
        var toks = new Lexer(src, name, diag).Tokenize();
        var unit = new Parser(toks, diag).Parse();
        var ctx = new Resolver(diag, target ?? XTarget.X86_64).Resolve(unit);
        TypeChecker? tc = null;
        if (!diag.HasErrors) { tc = new TypeChecker(ctx, diag); tc.Check(unit); }
        IrModule? ir = null;
        if (!diag.HasErrors) ir = new IrLowering(ctx, tc!.LocalTypes, diag).Lower(unit);
        Assert.False(diag.HasErrors, $"{name}:\n" + string.Join('\n', diag.Items.Select(d => $"{d.Span.Line}:{d.Span.Col} {d.Message}")));
        Assert.Empty(IrVerifier.Verify(ir!));
        return ir!;
    }

    /* The function's text after the pass, the verifier's word on it first. */
    private static string After(string src, string fn)
    {
        var ir = LowerText(src);
        IrPropagate.Run(ir);
        Assert.Empty(IrVerifier.Verify(ir));
        string text = IrPrinter.Print(ir);
        int at = text.IndexOf("\nfn @" + fn + "(", StringComparison.Ordinal);
        Assert.True(at >= 0, $"no function {fn}:\n{text}");
        int end = text.IndexOf("\n}\n", at, StringComparison.Ordinal);
        return text.Substring(at + 1, end - at + 1);
    }

    private static IEnumerable<string> Programs(string dir) =>
        Directory.GetFiles(dir, "*.xfxn").OrderBy(p => p, StringComparer.Ordinal);

    [Fact]
    public void Run_programs_return_zero_when_their_IR_after_the_pass_is_interpreted()
    {
        string tests = Path.Combine(Requires.Repo(), "devkit", "tests");
        var progs = Programs(Path.Combine(tests, "lang", "run")).Concat(Programs(Path.Combine(tests, "ir", "run"))).ToList();
        Assert.True(progs.Count >= 15, $"only {progs.Count} programs found");
        var failures = new List<string>();
        foreach (var p in progs)
        {
            var ir = LowerText(File.ReadAllText(p), Path.GetFileName(p), XTarget.X86_32);   // the interpreter models a 4-byte pointer
            IrPropagate.Run(ir);
            var problems = IrVerifier.Verify(ir);
            if (problems.Count > 0) { failures.Add($"{Path.GetFileName(p)}: verifier: {string.Join("; ", problems.Take(5))}"); continue; }
            try
            {
                var r = new IrInterpreter(ir).Call("main");
                if (r != 0) failures.Add($"{Path.GetFileName(p)}: main returned {r}");
            }
            catch (IrInterpreter.Trap t) { failures.Add($"{Path.GetFileName(p)}: trapped: {t.Message}"); }
        }
        Assert.True(failures.Count == 0, string.Join('\n', failures));
    }

    /* `cxk ir --propagate` on every program `cxk ir` lowers alone (IrTests):
       the pass runs on what the verifier accepts and is verified after. */
    [Fact]
    public void Every_X_program_in_the_tree_leaves_the_pass_with_IR_the_verifier_accepts()
    {
        string repo = Requires.Repo();
        string cxk = Requires.Cxk();
        string os = Path.Combine(repo, "os");
        string[] std = { "-I", Path.Combine(os, "std") };
        string[] xc = HostBuild.XcIncludes(os);
        var groups = new (IEnumerable<string> Files, string[] Args)[]
        {
            (Programs(Path.Combine(os, "apps")).Concat(Programs(Path.Combine(os, "std"))), std),
            (Programs(Path.Combine(os, "xc")).Where(p => Path.GetFileNameWithoutExtension(p) is var n && (n == "xc" || n.EndsWith("dump", StringComparison.Ordinal))),
             xc.Append("--no-prelude").ToArray()),
        };
        int programs = 0;
        var failures = new List<string>();
        foreach (var (files, args) in groups)
        {
            var list = files.ToList();
            programs += list.Count;
            var r = HostBuild.Run(cxk, new[] { "ir", "--propagate" }.Concat(args).Concat(list), repo);
            var errs = r.StdOut.Split('\n').Where(l => l.StartsWith("error", StringComparison.Ordinal)).ToList();
            int dumped = r.StdOut.Split('\n').Count(l => l.StartsWith("module pointer ", StringComparison.Ordinal));
            if (r.ExitCode != 0 || errs.Count > 0 || dumped != list.Count)
                failures.Add($"exit {r.ExitCode}, {dumped}/{list.Count} dumped:\n{string.Join('\n', errs.Take(20))}\n{r.StdErr}");
        }
        Assert.True(programs >= 25, $"only {programs} programs found");
        Assert.True(failures.Count == 0, string.Join("\n\n", failures));
    }

    [Fact]
    public void A_parameter_never_assigned_is_its_register()
    {
        string f = After("fn f(x: u32, y: u32) -> u32 { return x + y; }", "f");
        Assert.DoesNotContain("load", f);
        Assert.DoesNotContain("store", f);
        Assert.Contains("add i32 %0, %1", f);
    }

    [Fact]
    public void A_local_divisor_reaches_the_divide_as_a_constant()
    {
        string f = After("fn f(x: u32) -> u32 { let k: u32 = 7; return x / k; }", "f");
        Assert.Contains("udiv i32 %0, 7", f);
    }

    [Fact]
    public void Constants_fold_and_a_branch_on_one_goes_one_way()
    {
        string f = After("fn f() -> u32 { let a: u32 = 6; let b: u32 = 7; if (a * b > 40) { return a * b; } return 0; }", "f");
        Assert.DoesNotContain("brif", f);
        Assert.DoesNotContain("mul", f);
        Assert.Contains("ret i32 42", f);
    }

    [Fact]
    public void A_local_whose_address_is_taken_is_read_from_memory()
    {
        string f = After("fn poke(p: *u32) -> void { *p = 9; }\n" +
                         "fn f() -> u32 { let y: u32 = 2; poke(&y); return y; }", "f");
        Assert.Contains("load i32, $0", f);
        Assert.DoesNotContain("ret i32 2", f);
    }

    [Fact]
    public void The_later_store_is_the_one_forwarded()
    {
        string f = After("fn f() -> u32 { let a: u32 = 1; a = 2; return a; }", "f");
        Assert.Contains("ret i32 2", f);
        Assert.DoesNotContain("store", f);
    }

    [Fact]
    public void A_local_stored_in_a_loop_is_not_one_value()
    {
        string f = After("fn f(n: u32) -> u32 { let s: u32 = 0; while (s < n) { s = s + 3; } return s; }", "f");
        Assert.Contains("store i32 0, $1", f);
        Assert.DoesNotContain("ret i32 0", f);
    }

    /* What must stay though its result is unused: a divide that may trap,
       a load that may be a device register, a call. */
    [Fact]
    public void An_effect_stays_though_its_result_is_unused()
    {
        string f = After("fn g() -> u32 { return 1; }\n" +
                         "fn f(p: *u32, x: i32) -> void { let z: u32 = 0; let m: i32 = 0 - 1;" +
                         " let a: u32 = 7 / z; let b: i32 = x / m; let c: u32 = *p; let d: u32 = g(); }", "f");
        Assert.Contains("sdiv i32 7, 0", f);
        Assert.Contains("sdiv i32 %1, 4294967295", f);
        Assert.Contains("load i32, %0", f);
        Assert.Contains("call @g()", f);
    }

    [Fact]
    public void A_dead_computation_goes()
    {
        string f = After("fn f(x: u32) -> u32 { let a: u32 = x * 3 + 1; let b: u32 = x / 5; return x; }", "f");
        Assert.DoesNotContain("mul", f);
        Assert.DoesNotContain("udiv", f);
        Assert.DoesNotContain("store", f);
    }
}
