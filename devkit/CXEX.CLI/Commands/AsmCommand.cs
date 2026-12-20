// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Threading;
using CXEX.Lang.Ast;
using CXEX.Lang.CodeGen;
using CXEX.Lang.IR;
using Spectre.Console.Cli;

namespace CXEX.CLI.Commands;

/// <summary>
/// Print the assembly `cxk compile` would generate for X programs, or the
/// diagnostics that stop it.
///
/// <para>The same format as <c>asmdump</c>, the code generator written in X (CXK
/// os/xc), so the two can be compared with a diff. Per program: a line
/// <c>== path</c>; then every diagnostic as <c>error file:line:col message</c>;
/// then, if there were none, the assembly text exactly as compile writes it,
/// or with <c>--regs</c> the register report (X64Emitter.Regs).</para>
/// </summary>
public class AsmCommand : Command<AsmCommand.Settings>
{
    public class Settings : CommandSettings
    {
        [CommandArgument(0, "<SOURCES>")]
        [Description("X programs: each is compiled on its own, with what it imports.")]
        public string[] Sources { get; set; } = Array.Empty<string>();

        [CommandOption("-I|--include <DIR>")]
        [Description("Extra directory to search for imports (repeatable)")]
        public string[] IncludeDirs { get; set; } = Array.Empty<string>();

        [CommandOption("--no-prelude")]
        [Description("do not prepend the generated abi.x prelude")]
        public bool NoPrelude { get; set; }

        [CommandOption("--object")]
        [Description("as `compile --object`: every function and global exported, no entry point")]
        public bool Object { get; set; }

        [CommandOption("--no-propagate")]
        [Description("no propagation or dead-code pass on the IR (IrPropagate, roadmap 2.8a′4c; CX_X_CODEGEN.md §2 rule 4)")]
        public bool NoPropagate { get; set; }

        [CommandOption("--no-regalloc")]
        [Description("no register allocation: every value in the frame, as before roadmap 2.8a′4c (CX_X_CODEGEN.md §2 rule 4)")]
        public bool NoRegAlloc { get; set; }

        [CommandOption("--no-peephole")]
        [Description("no small-copy, narrow-operation or compare-and-branch improvements in the emitter (CX_X_CODEGEN.md §3.5-3.7, §2 rule 4)")]
        public bool NoPeephole { get; set; }

        [CommandOption("--no-forward")]
        [Description("no result passed on in rax to the instruction after: each put where it lives (CX_X_CODEGEN.md §3.9, §2 rule 4)")]
        public bool NoForward { get; set; }

        [CommandOption("--regs")]
        [Description("the register report in place of the assembly: a line per function (X64Emitter.Regs)")]
        public bool Regs { get; set; }

        [CommandOption("--target <TARGET>")]
        [Description("x86_64, the System V back end on the IR (x86_32 has no back end since roadmap step 6d3c)")]
        public string Target { get; set; } = "x86_64";
    }

    protected override int Execute(CommandContext context, Settings s, CancellationToken cancellationToken)
    {
        var target = XTarget.Parse(s.Target);
        if (target == null) { Console.Error.WriteLine($"error: unknown target '{s.Target}' (x86_32 or x86_64)"); return 1; }
        if (target != XTarget.X86_64) { Console.Error.WriteLine("error: no back end for x86_32 (removed in roadmap step 6d3c)"); return 1; }
        using var stdout = Console.OpenStandardOutput();
        foreach (var path in s.Sources)
        {
            var fe = Frontend.Analyze(path, s.NoPrelude, s.IncludeDirs, target);
            string? asm = null;
            int frontEnd = int.MaxValue;   // what came after is the lowering's, marked as `cxk ir` marks it
            var problems = new List<string>();
            if (fe.Checker != null && !fe.Diag.HasErrors)
            {
                /* As `compile`: lowered, verified, emitted. A module the
                   verifier refuses has no assembly. */
                frontEnd = fe.Diag.Items.Count;
                var ir = new IrLowering(fe.Ctx, fe.Checker.LocalTypes, fe.Diag).Lower(fe.Unit);
                if (!fe.Diag.HasErrors) problems = IrVerifier.Verify(ir);
                if (!fe.Diag.HasErrors && problems.Count == 0 && !s.NoPropagate) { IrPropagate.Run(ir); problems = IrVerifier.Verify(ir); }
                if (!fe.Diag.HasErrors && problems.Count == 0)
                {
                    var regs = s.Regs ? new StringBuilder() : null;
                    asm = new X64Emitter(ir) { Library = s.Object, SyscallPage = !s.NoPrelude, Regs = regs, Allocate = !s.NoRegAlloc, Peephole = !s.NoPeephole, Forward = !s.NoForward }.Emit();
                    if (regs != null) asm = regs.ToString();
                }
            }
            var sb = new StringBuilder();
            foreach (var b in Encoding.UTF8.GetBytes("== " + path)) sb.Append((char)b);
            sb.Append('\n');
            for (int k = 0; k < fe.Diag.Items.Count; k++)
            {
                var e = fe.Diag.Items[k];
                sb.Append(k < frontEnd ? "error " : "error ir: ");
                foreach (var b in Encoding.UTF8.GetBytes(e.Span.File ?? "")) sb.Append((char)b);
                sb.Append(':').Append(e.Span.Line).Append(':').Append(e.Span.Col).Append(' ');
                AstCommand.Escape(sb, e.Message, quote: false);
                sb.Append('\n');
            }
            foreach (var p in problems)
                foreach (var b in Encoding.UTF8.GetBytes("error ir: " + p + "\n")) sb.Append((char)b);
            if (asm != null) foreach (var b in Encoding.UTF8.GetBytes(asm)) sb.Append((char)b);
            var bytes = Encoding.Latin1.GetBytes(sb.ToString());
            stdout.Write(bytes, 0, bytes.Length);
        }
        return 0;
    }
}
