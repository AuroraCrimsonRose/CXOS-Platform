// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using CXEX.Tools;
using Spectre.Console;
using Spectre.Console.Cli;
using System.ComponentModel;
using System.Text.Json;
using System.Threading;

namespace CXEX.CLI.Commands;

/// <summary>
/// Runs a sabotage file (roadmap 1.5d3, safety/CX_SAFETY.md §7): for each
/// sabotage, or each group of them, apply its edits, build, boot with
/// <c>verify-boot --full --json</c>, restore, and judge by which self-tests
/// went red. It owns what every step's hand-written matrix script got wrong
/// at least once: one backup per file per run, restore in every path (a run
/// that dies is restored by the next), an edit's text counted (exactly one
/// match), the tree compared before and after each run, and a failed or
/// stale build reported as itself, never as red.
/// </summary>
public class TestSabotageCommand : Command<TestSabotageCommand.Settings>
{
    public class Settings : CommandSettings
    {
        [CommandArgument(0, "[FILE]")]
        [Description("The sabotage file, e.g. tests/sabotage/1.5d2.sab (format: docs/devkit/CX_CXK_PLAN.md §3.4)")]
        public string? File { get; set; }

        [CommandOption("--all")]
        [Description("Every file in tests/sabotage, each sabotage named <file>/<name>: re-proves every recorded check")]
        public bool All { get; set; }

        [CommandOption("--only")]
        [Description("Run only these sabotages, comma-separated (a group runs whole if any of it is named)")]
        public string? Only { get; set; }

        [CommandOption("--narrow")]
        [Description("Boot each run with only the self-tests it expects (as narrow = yes does for one sabotage); not with --all")]
        public bool Narrow { get; set; }

        [CommandOption("--dry-run")]
        [Description("Apply and restore each run's edits, checking each applies and the tree comes back; no build, no boot")]
        public bool DryRun { get; set; }

        [CommandOption("--no-baseline")]
        [Description("Skip the clean build and boot that must pass first (a red baseline makes every verdict meaningless)")]
        public bool NoBaseline { get; set; }

        [CommandOption("--fast")]
        [Description("Run only the fast sabotages (speed = fast; host- and dotnet-judged ones are fast unless marked slow)")]
        public bool Fast { get; set; }

        [CommandOption("--rebaseline")]
        [Description("Build and boot every baseline even if one already passed on this tree (build/sabotage/baselines.json)")]
        public bool Rebaseline { get; set; }

        [CommandOption("--key")]
        [Description("The signing key os build uses. Default: test")]
        public string? Key { get; set; }

        [CommandOption("--dev")]
        [Description("Build with os build --dev instead of signing")]
        public bool Dev { get; set; }

        [CommandOption("-t|--timeout")]
        [Description("Seconds each boot gets (verify-boot -t)")]
        [DefaultValue(600)]
        public int TimeoutSeconds { get; set; } = 600;

        [CommandOption("--root")]
        [Description("The repository root. Default: found from the working directory")]
        public string? Root { get; set; }
    }

    protected override int Execute(CommandContext context, Settings s, CancellationToken cancellationToken)
    {
        string? root = OsBuildCommand.ResolveRoot(s.Root);
        if (root is null) { AnsiConsole.MarkupLine("[red]error:[/] could not find the repository root (--root)"); return 2; }
        if (s.All == s.File is { Length: > 0 })
        {
            AnsiConsole.MarkupLine("[red]error:[/] name one sabotage file, or --all");
            return 2;
        }
        string[] files = s.All
            ? Directory.Exists(Path.Combine(root, "tests", "sabotage"))
                ? Directory.GetFiles(Path.Combine(root, "tests", "sabotage"), "*.sab").Order(StringComparer.Ordinal).ToArray()
                : []
            : [s.File!];
        if (files.Length == 0) { AnsiConsole.MarkupLine("[red]error:[/] tests/sabotage has no .sab files"); return 2; }
        if (files.FirstOrDefault(f => !System.IO.File.Exists(f)) is string missing)
        {
            AnsiConsole.MarkupLine($"[red]error:[/] no such file: {Markup.Escape(missing)}");
            return 2;
        }
        if (s.All && s.Narrow)
        {
            AnsiConsole.MarkupLine("[red]error:[/] --all boots every test: it re-proves the whole record, so it is never narrowed");
            return 2;
        }
        string summaryName = s.All ? "all" : Path.GetFileNameWithoutExtension(s.File!);

        IReadOnlyList<IReadOnlyList<Sabotage>> runs;
        try
        {
            var all = new List<Sabotage>();
            foreach (string f in files)
            {
                var parsed = SabotageFile.Parse(System.IO.File.ReadAllText(f), f);
                string stem = Path.GetFileNameWithoutExtension(f);
                // with --all, names and groups are a file's own: two files may both say [owner] or group a
                // and every boot is full: narrow = yes is for a step's own runs
                all.AddRange(s.All ? parsed.Select(x => x with { Name = stem + "/" + x.Name, Group = x.Group is null ? null : stem + "/" + x.Group, Narrow = false })
                                   : parsed);
            }
            runs = SabotageFile.Runs(all);
            if (s.Only is { Length: > 0 })
            {
                var want = s.Only.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet();
                var unknown = want.Where(w => all.All(x => x.Name != w)).ToList();
                if (unknown.Count > 0) { AnsiConsole.MarkupLine($"[red]error:[/] no sabotage named {Markup.Escape(string.Join(", ", unknown))}"); return 2; }
                runs = runs.Where(r => r.Any(x => want.Contains(x.Name))).ToList();
            }
            if (s.Fast)
            {
                runs = runs.Where(r => r[0].Fast).ToList();   // a group agrees on its speed (SabotageFile.Runs)
                if (runs.Count == 0) { AnsiConsole.MarkupLine("[red]error:[/] no fast sabotage to run (speed = fast, or a host or dotnet expect)"); return 2; }
            }
        }
        catch (FormatException e)
        {
            AnsiConsole.MarkupLine($"[red]error:[/] {Markup.Escape(e.Message)}");
            return 2;
        }

        string state = Path.Combine(root, "build", "sabotage");
        string outDir = Path.Combine(state, summaryName);
        var guard = new TreeGuard(root, Path.Combine(state, "backup"));
        if (guard.Pending)
        {
            var left = guard.Restore();
            AnsiConsole.MarkupLine("[yellow]an earlier run left files sabotaged: restored them first[/]");
            if (left.Count > 0) return Stop("could not restore what an earlier run left", left);
        }
        string onlyFile = SabotageNarrowing.OnlyFile(root);
        if (SetOnly(onlyFile, null))
            AnsiConsole.MarkupLine("[yellow]an earlier run left build/ktest.only narrowed: emptied it[/]");
        string? fp0 = guard.Fingerprint();
        if (fp0 is null) return Stop("git could not report the tree's state", []);

        // Ctrl-C kills the build or QEMU child with us; the files go back first.
        ConsoleCancelEventHandler onCancel = (_, _) => { guard.Restore(); SetOnly(onlyFile, null); };
        Console.CancelKeyPress += onCancel;
        try
        {
            string[] build = s.Dev ? ["--dev"] : ["--key", s.Key ?? "test"];
            Directory.CreateDirectory(outDir);

            // A baseline that passed on this very tree (same commit, same
            // changes, same list, arguments and tool) is not run again.
            var cache = new SabotageBaselines(Path.Combine(state, "baselines.json"));
            string? head = ToolProcess.Run("git", ["-C", root, "rev-parse", "HEAD"]) is { Ok: true } hr ? hr.StandardOutput.Trim() : null;
            string? tree = guard.Fingerprint("tests/sabotage");
            string tool = ToolIdentity();
            string? CacheKey(SabotageJudgeKind judge, string? filter, IEnumerable<string> args) =>
                head is null || tree is null ? null
                : SabotageBaselines.Key(head, tree, judge, filter, [.. args, .. (judge == SabotageJudgeKind.Boot ? build : [])], tool);
            bool Known(string? key, string what)
            {
                if (s.Rebaseline || key is null || cache.Passed(key) is not DateTimeOffset at) return false;
                AnsiConsole.MarkupLine($"[grey]{Markup.Escape(what)}: passed on this tree at {at.ToLocalTime():yyyy-MM-dd HH:mm}, not run again (--rebaseline runs it)[/]");
                return true;
            }
            void Remember(string? key) { if (key is not null) cache.Record(key, DateTimeOffset.Now); }

            // the full baseline only if some boot run boots every test: a
            // narrowed run has a baseline of its own, booted with its list
            if (!s.DryRun && !s.NoBaseline
                && runs.Any(r => r[0].Judge == SabotageJudgeKind.Boot && SabotageNarrowing.Filter(r, s.Narrow) is null)
                && CacheKey(SabotageJudgeKind.Boot, null, []) is var fullKey && !Known(fullKey, "baseline"))
            {
                AnsiConsole.MarkupLine("[grey]baseline: the tree as it is, built and booted[/]");
                string dir = Path.Combine(outDir, "baseline");
                Directory.CreateDirectory(dir);
                string? bp = TestSupport.Build(root, build, Path.Combine(dir, "build.log"), kernelChanged: false);
                if (bp is not null) return Stop("baseline: " + bp, []);
                var (boot, problem) = TestSupport.Boot(root, [], dir, s.TimeoutSeconds);
                if (boot is null) return Stop("baseline: " + problem, []);
                if (boot.Outcome != "pass") return Stop($"the baseline is not green ({boot.Outcome}: {boot.Reason}); nothing can be judged against it", []);
                if (guard.Fingerprint() != fp0) return Stop("the build itself changed the tree; a restore check cannot work", []);
                Remember(fullKey);
            }

            var outcomes = new List<SabotageOutcome>();
            var baselined = new HashSet<string>(StringComparer.Ordinal);
            foreach (var run in runs)
            {
                string label = string.Join("+", run.Select(x => x.Name));
                var edits = run.SelectMany(x => x.Edits).ToList();
                var judge = run[0].Judge;
                string? filter = SabotageNarrowing.Filter(run, s.Narrow);
                var bootArgs = filter is null ? run[0].BootArgs : [.. run[0].BootArgs, "--narrowed"];
                string baseTag = judge + ":" + (filter ?? "");
                if (!s.DryRun && !s.NoBaseline && (judge != SabotageJudgeKind.Boot || filter is not null) && baselined.Add(baseTag))
                {
                    string what = judge switch
                    {
                        SabotageJudgeKind.Host => "host baseline",
                        SabotageJudgeKind.Dotnet => filter is null ? "dotnet baseline" : "narrowed dotnet baseline",
                        _ => "narrowed baseline",
                    } + $" for {label}";
                    string? key = CacheKey(judge, filter, judge == SabotageJudgeKind.Boot ? bootArgs : []);
                    if (!Known(key, what))
                    {
                        AnsiConsole.MarkupLine($"[grey]{Markup.Escape(what)}: the tree as it is" +
                            (filter is null ? "" : $", only {Markup.Escape(filter.Trim().Replace("\n", "; "))}") + "[/]");
                        string bdir = Path.Combine(outDir, "baseline-" + label.Replace('/', '_'));
                        Directory.CreateDirectory(bdir);
                        var (bres, bproblem) = Judged(root, judge, filter, build, bootArgs, bdir, s.TimeoutSeconds, onlyFile, mustRelink: false);
                        if (bres is null) return Stop(what + ": " + bproblem!.Text, []);
                        if (filter is not null && SabotageNarrowing.BaselineProblem(filter, bres) is string why)
                            return Stop($"{why}; nothing narrowed to it can be judged", []);
                        if (filter is null && bres.Outcome != "pass")
                            return Stop($"the {what} is not green ({bres.Outcome}: {bres.Reason}); nothing can be judged against it", []);
                        if (guard.Fingerprint() != fp0) return Stop("the build itself changed the tree; a restore check cannot work", []);
                        Remember(key);
                    }
                }
                if (judge == SabotageJudgeKind.Boot) SetOnly(onlyFile, filter);
                string? problem = guard.Apply(edits);
                List<SabotageOutcome> got;
                if (problem is not null)
                    got = run.Select(x => new SabotageOutcome(x.Name, SabotageVerdict.NotApplied, problem)).ToList();
                else if (s.DryRun)
                    got = run.Select(x => new SabotageOutcome(x.Name, SabotageVerdict.Caught,
                        $"applied {x.Edits.Count} edit(s) (dry run" + (judge == SabotageJudgeKind.Boot ? ")" : $", judged by {judge})")
                        + (filter is null ? "" : $", narrowed to {filter.Trim().Replace("\n", "; ")}"))).ToList();
                else
                {
                    string dir = Path.Combine(outDir, label.Replace('/', '_'));
                    Directory.CreateDirectory(dir);
                    bool kernel = edits.Any(e => e.File.StartsWith("kernel/", StringComparison.Ordinal)
                                              || e.File.StartsWith("abi/", StringComparison.Ordinal));
                    var (res, why) = Judged(root, judge, filter, build, bootArgs, dir, s.TimeoutSeconds, onlyFile, mustRelink: kernel);
                    got = res is null
                        ? run.Select(x => new SabotageOutcome(x.Name, why!.Built ? SabotageVerdict.Inconclusive : SabotageVerdict.BuildFailed, why.Text)).ToList()
                        : SabotageJudge.Judge(run, res, run[0].Headroom is null ? null : Headroom.FromTree(root)).ToList();
                }

                var left = guard.Restore();
                outcomes.AddRange(got);
                foreach (var o in got) Print(o, s.DryRun);
                if (left.Count > 0) return Stop($"after {label}: the restore failed", left);
                if (guard.Fingerprint() != fp0)
                    return Stop($"after {label}: the tree differs from before the run; stopping (backups kept in {state})", []);
            }

            WriteSummary(Path.Combine(outDir, "summary.json"), s.File ?? "--all", s.DryRun, outcomes);
            int caught = outcomes.Count(o => o.Verdict == SabotageVerdict.Caught);
            bool all = caught == outcomes.Count;
            AnsiConsole.MarkupLine((all ? "[green]" : "[red]") +
                $"{(s.DryRun ? "applied" : "caught")} {caught} of {outcomes.Count}[/] [grey](summary: {Markup.Escape(Path.Combine(outDir, "summary.json"))})[/]");
            return all ? 0 : 1;
        }
        finally
        {
            guard.Restore();
            SetOnly(onlyFile, null);
            Console.CancelKeyPress -= onCancel;
        }
    }

    /// <summary>Why a run has no results: <see cref="Built"/> when it built and the judge could not run or read.</summary>
    private sealed record JudgeProblem(bool Built, string Text);

    /// <summary>
    /// Builds what <paramref name="judge"/> needs and runs it: an OS build and
    /// a boot (with <paramref name="filter"/> as ktest.only), the host tests,
    /// or dotnet test (with the filter as its own). The results, or why none.
    /// </summary>
    private static (BootJson? Result, JudgeProblem? Problem) Judged(string root, SabotageJudgeKind judge, string? filter,
        string[] build, IReadOnlyList<string> bootArgs, string dir, int timeoutSeconds, string onlyFile, bool mustRelink)
    {
        switch (judge)
        {
            case SabotageJudgeKind.Host:
            {
                string? bp = TestSupport.HostBuild(root, Path.Combine(dir, "build.log"), mustRelink);
                if (bp is not null) return (null, new JudgeProblem(false, bp));
                var (r, p) = TestSupport.HostRun(root, dir);
                return (r, r is null ? new JudgeProblem(true, p!) : null);
            }
            case SabotageJudgeKind.Dotnet:
            {
                // no results is the build failing (a sabotage that does not compile)
                var (r, p) = TestSupport.DotnetRun(root, dir, filter is null ? null : HostSuite.DotnetFilter(filter));
                return (r, r is null ? new JudgeProblem(false, p!) : null);
            }
            default:
            {
                SetOnly(onlyFile, filter);
                string? bp = TestSupport.Build(root, build, Path.Combine(dir, "build.log"), mustRelink);
                if (bp is not null) return (null, new JudgeProblem(false, bp));
                var (r, p) = TestSupport.Boot(root, bootArgs, dir, timeoutSeconds);
                return (r, r is null ? new JudgeProblem(true, p!) : null);
            }
        }
    }

    /// <summary>
    /// This cxk, for the baseline cache's key: the build is this tool's, so
    /// a republished one boots its baselines again.
    /// </summary>
    private static string ToolIdentity()
    {
        string exe = Environment.ProcessPath ?? "cxk";
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            exe = typeof(TestSabotageCommand).Assembly.Location;
        var fi = new FileInfo(exe);
        return fi.Exists ? $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}" : exe;
    }

    /// <summary>
    /// Writes ktest.only: <paramref name="text"/>, or empty (every test) when
    /// null. Only when it changes, since a new one rebuilds the image. True
    /// when it held something else before.
    /// </summary>
    private static bool SetOnly(string path, string? text)
    {
        string want = text ?? "";
        string? had = System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path) : null;
        if (had == want) return false;
        if (had is null && text is null) return false;   // never built: the build makes it empty
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, want);
        return had is { Length: > 0 };
    }

    private static void Print(SabotageOutcome o, bool dry)
    {
        string tag = o.Verdict switch
        {
            SabotageVerdict.Caught => dry ? "[green]APPLIES[/]" : "[green]CAUGHT[/]",
            SabotageVerdict.Green => "[red]GREEN[/]",
            SabotageVerdict.RedElsewhere => "[red]RED ELSEWHERE[/]",
            SabotageVerdict.Inconclusive => "[yellow]INCONCLUSIVE[/]",
            SabotageVerdict.NotApplied => "[yellow]NOT APPLIED[/]",
            _ => "[yellow]BUILD FAILED[/]",
        };
        AnsiConsole.MarkupLine($"{tag} {Markup.Escape(o.Name)} - {Markup.Escape(o.Detail)}");
    }

    private static int Stop(string why, IReadOnlyList<string> details)
    {
        AnsiConsole.MarkupLine($"[red]stopped:[/] {Markup.Escape(why)}");
        foreach (string d in details) AnsiConsole.MarkupLine($"  {Markup.Escape(d)}");
        return 2;
    }

    private static void WriteSummary(string path, string file, bool dry, IReadOnlyList<SabotageOutcome> outcomes)
    {
        using var fs = System.IO.File.Create(path);
        using var w = new Utf8JsonWriter(fs, new JsonWriterOptions
        {
            Indented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        w.WriteStartObject();
        w.WriteString("file", file);
        w.WriteBoolean("dryRun", dry);
        w.WriteStartArray("sabotages");
        foreach (var o in outcomes)
        {
            w.WriteStartObject();
            w.WriteString("name", o.Name);
            w.WriteString("verdict", o.Verdict.ToString());
            w.WriteString("detail", o.Detail);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }
}
