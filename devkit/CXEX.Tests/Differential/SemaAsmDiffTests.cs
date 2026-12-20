// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using Xunit;

namespace CXEX.Tests.Differential;

/// <summary>
/// The type checker, IR lowering and code generator written in X, against the
/// C# ones, on whole programs, each built to run as x86-64. Ports
/// <c>devkit/tests/xc/semadiff.py</c> and <c>asmdiff.py</c> (HARDENING_PLAN D1).
/// Until roadmap step 6d3c each also ran as x86-32, and the x86-32 emitters
/// were compared too; the IR still lowers for x86_32, so that comparison stays.
/// </summary>
[Trait(Categories.Key, Categories.Differential)]
public class SemaAsmDiffTests
{
    [Fact]
    public void Type_checker_in_X_agrees_with_the_C_sharp_checker() =>
        ProgramDiffHarness.Compare("semadump", "sema", "checked yes");

    [Fact]
    public void X86_64_back_end_in_X_agrees_with_the_C_sharp_back_end() =>
        ProgramDiffHarness.Compare("asmdump", "asm", "\n.text\n");

    /* The register report (2.8a′4c): counted by each back end from what it
       emits, so the two can agree on the assembly and still count apart. */
    [Fact]
    public void Register_report_in_X_agrees_with_the_C_sharp_report() =>
        ProgramDiffHarness.Compare("asmdump", "asm", "\nfn ", "--regs");

    /* With register allocation off (CX_X_CODEGEN.md §2 rule 4): the two
       frame-only back ends still agree, so a wrong result can be bisected
       to the allocator in either compiler. */
    [Fact]
    public void X86_64_back_end_in_X_agrees_without_register_allocation() =>
        ProgramDiffHarness.Compare("asmdump", "asm", "\n.text\n", "--no-regalloc");

    /* With the emitter's local improvements off (CX_X_CODEGEN.md §3.5-3.7,
       §2 rule 4), so a wrong result can be bisected to them. */
    [Fact]
    public void X86_64_back_end_in_X_agrees_without_the_peephole() =>
        ProgramDiffHarness.Compare("asmdump", "asm", "\n.text\n", "--no-peephole");

    /* With results passed on in rax and operands in place off
       (CX_X_CODEGEN.md §3.9, §2 rule 4), so a wrong result can be bisected
       to them. */
    [Fact]
    public void X86_64_back_end_in_X_agrees_without_forwarding() =>
        ProgramDiffHarness.Compare("asmdump", "asm", "\n.text\n", "--no-forward");

    /* With the propagation and dead-code pass off (CX_X_CODEGEN.md §2 rule
       4): what the back ends make of the lowering's IR as it stands, so a
       wrong result can be bisected to the pass. */
    [Fact]
    public void X86_64_back_end_in_X_agrees_without_propagation() =>
        ProgramDiffHarness.Compare("asmdump", "asm", "\n.text\n", "--no-propagate");

    /* The pass itself (2.8a′4c, IrPropagate.cs and irprop.xfxn), on the IR
       the back end gets; the default dump above stays the lowering's, so the
       front ends are held apart from it. */
    [Fact]
    public void IR_propagation_in_X_agrees_with_the_C_sharp_pass() =>
        ProgramDiffHarness.Compare("irdump", "ir", "\nfn @", "--propagate");

    [Fact]
    public void IR_lowering_in_X_agrees_with_the_C_sharp_lowering_on_x86_32() =>
        ProgramDiffHarness.Compare("irdump", "ir", "\nfn @", "--target", "x86_32");

    [Fact]
    public void IR_lowering_in_X_agrees_with_the_C_sharp_lowering_on_x86_64() =>
        ProgramDiffHarness.Compare("irdump", "ir", "\nfn @", "--target", "x86_64");
}
