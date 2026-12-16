// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using CXEX.Tools;

namespace CXEX.CLI.Commands;

/// <summary>
/// What <c>cxk test all</c> and <c>cxk test sabotage</c> share: running this
/// cxk's own <c>os build</c> and <c>verify-boot</c> as child processes (so a
/// build's 300 lines go to a log, not the console), and the checks that make
/// a build's result trustworthy.
/// </summary>
internal static class TestSupport
{
    public static string Image(string root) => Path.Combine(root, "dist", "CXK_x86_64", "images", "cxk_x86_64.img");

    /// <summary>Runs this cxk with <paramref name="args"/>, its output to <paramref name="log"/>.</summary>
    public static ToolResult Self(string root, IEnumerable<string> args, string log, TimeSpan timeout)
    {
        string exe = Environment.ProcessPath ?? "cxk";
        var list = new List<string>();
        // under `dotnet CXEX.CLI.dll` the process is dotnet, not cxk
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            list.Add(typeof(TestSupport).Assembly.Location);
        list.AddRange(args);
        var r = ToolProcess.Run(exe, list, new ToolRunOptions { WorkingDirectory = root, Timeout = timeout });
        File.WriteAllText(log, $"$ {r.CommandLine()}\n{r.StandardOutput}\n--- stderr ---\n{r.StandardError}\n--- {r.Describe()}\n");
        return r;
    }

    /// <summary>
    /// <c>cxk os build</c>, then a check that it wrote a new image (and a new
    /// kernel, when <paramref name="kernelChanged"/>). Null when it did;
    /// otherwise why not. A failed or stale build is never a test's verdict:
    /// the boot that would follow would test the last image, not this tree.
    /// </summary>
    public static string? Build(string root, IReadOnlyList<string> buildArgs, string log, bool kernelChanged)
    {
        DateTime stamp = DateTime.UtcNow.AddSeconds(-1);   // a file system's mtime is coarse
        var r = Self(root, ["os", "build", .. buildArgs], log, TimeSpan.FromMinutes(30));
        if (!r.Ok)
        {
            string first = (r.StandardOutput + "\n" + r.StandardError).Split('\n')
                .FirstOrDefault(l => l.Contains("error", StringComparison.OrdinalIgnoreCase))?.Trim() ?? r.Describe();
            return $"the build failed: {first} (log: {log})";
        }
        if (!File.Exists(Image(root)) || File.GetLastWriteTimeUtc(Image(root)) < stamp)
            return $"the build left an old image (log: {log})";
        string kernel = Path.Combine(root, "build", "kernel.elf");
        if (kernelChanged && (!File.Exists(kernel) || File.GetLastWriteTimeUtc(kernel) < stamp))
            return $"the build left an old build/kernel.elf after a kernel edit (log: {log})";
        return null;
    }

    /// <summary>
    /// <c>cxk verify-boot --full --json</c> on the built image, the serial log
    /// and the JSON kept in <paramref name="dir"/>. The parsed JSON, or null
    /// and why (verify-boot could not run, or printed no JSON).
    /// </summary>
    public static (BootJson? Boot, string? Problem) Boot(string root, IReadOnlyList<string> extra, string dir, int timeoutSeconds)
    {
        Directory.CreateDirectory(dir);
        string serial = Path.Combine(dir, "serial.log");
        var r = Self(root, ["verify-boot", Image(root), "--full", "-t", timeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            "--json", "--log", serial, .. extra],
                     Path.Combine(dir, "verify-boot.log"), TimeSpan.FromSeconds(timeoutSeconds + 300));
        File.WriteAllText(Path.Combine(dir, "boot.json"), r.StandardOutput);
        if (r.Outcome is ToolOutcome.NotFound or ToolOutcome.TimedOut) return (null, r.Describe());
        var b = BootJson.Parse(r.StandardOutput);
        return b is null ? (null, $"verify-boot printed no JSON (exit {r.ExitCode}): {r.StandardError.Trim()}") : (b, null);
    }

    /// <summary>The kernel host tests' build directory and executable (as KernelHostTests builds them).</summary>
    public static string HostBin(string root) => Path.Combine(root, "build", "hosttest");
    public static string HostExe(string root) =>
        Path.Combine(HostBin(root), OperatingSystem.IsWindows() ? "khost_tests.exe" : "khost_tests");

    /// <summary>
    /// Builds the kernel host tests (configuring them first if never
    /// configured), then checks the executable is new when
    /// <paramref name="mustRelink"/>: an edit the host tests do not compile
    /// leaves the old one, and judging it would judge the tree without the
    /// sabotage. Null when it built; otherwise why not.
    /// </summary>
    public static string? HostBuild(string root, string log, bool mustRelink)
    {
        DateTime stamp = DateTime.UtcNow.AddSeconds(-1);
        var opts = new ToolRunOptions { WorkingDirectory = root, Timeout = TimeSpan.FromMinutes(10) };
        var text = new System.Text.StringBuilder();
        if (!File.Exists(Path.Combine(HostBin(root), "build.ninja")))
        {
            var cfg = ToolProcess.Run("cmake", ["-S", Path.Combine(root, "kernel", "test", "host"), "-B", HostBin(root),
                                                "-G", "Ninja", "-DCMAKE_C_COMPILER=clang"], opts);
            text.Append($"$ {cfg.CommandLine()}\n{cfg.StandardOutput}\n{cfg.StandardError}\n");
            if (!cfg.Ok) { File.WriteAllText(log, text.ToString()); return $"configuring the host tests failed: {cfg.Describe()} (log: {log})"; }
        }
        var r = ToolProcess.Run("ninja", ["-C", HostBin(root)], opts);
        text.Append($"$ {r.CommandLine()}\n{r.StandardOutput}\n{r.StandardError}\n--- {r.Describe()}\n");
        File.WriteAllText(log, text.ToString());
        if (!r.Ok)
        {
            string first = (r.StandardOutput + "\n" + r.StandardError).Split('\n')
                .FirstOrDefault(l => l.Contains("error", StringComparison.OrdinalIgnoreCase))?.Trim() ?? r.Describe();
            return $"the host tests did not build: {first} (log: {log})";
        }
        if (!File.Exists(HostExe(root))) return $"the host build left no {HostExe(root)} (log: {log})";
        if (mustRelink && File.GetLastWriteTimeUtc(HostExe(root)) < stamp)
            return $"the host tests were not rebuilt: they do not compile the edited file (log: {log})";
        return null;
    }

    /// <summary>
    /// Runs every kernel host test under <c>-v</c>, its output kept in
    /// <paramref name="dir"/>, read as a boot's results are. On Windows the
    /// sanitizer runtime's DLLs are put on PATH, as KernelHostTests does.
    /// </summary>
    public static (BootJson? Result, string? Problem) HostRun(string root, string dir)
    {
        Directory.CreateDirectory(dir);
        var env = new Dictionary<string, string>();
        if (OperatingSystem.IsWindows())
        {
            var rd = ToolProcess.Run("clang", ["-print-resource-dir"], new ToolRunOptions { WorkingDirectory = root, Timeout = TimeSpan.FromMinutes(1) });
            if (!rd.Ok) return (null, $"clang -print-resource-dir failed: {rd.Describe()}");
            env["PATH"] = Path.Combine(rd.StandardOutput.Trim(), "lib", "windows") + Path.PathSeparator
                        + Environment.GetEnvironmentVariable("PATH");
        }
        var r = ToolProcess.Run(HostExe(root), ["-v"],
                                new ToolRunOptions { WorkingDirectory = root, Timeout = TimeSpan.FromMinutes(10), Environment = env });
        File.WriteAllText(Path.Combine(dir, "host.log"), $"$ {r.CommandLine()}\n{r.StandardOutput}\n--- stderr ---\n{r.StandardError}\n--- {r.Describe()}\n");
        if (r.Outcome is ToolOutcome.NotFound or ToolOutcome.TimedOut) return (null, r.Describe());
        return (HostSuite.ParseHost(r.StandardOutput, r.StandardError, r.ExitCode), null);
    }

    /// <summary>
    /// <c>dotnet test</c> on the solution (with <paramref name="filter"/>, a
    /// narrowed run's), read from its TRX file in <paramref name="dir"/>. No
    /// file is a build that failed: never a verdict.
    /// </summary>
    public static (BootJson? Result, string? Problem) DotnetRun(string root, string dir, string? filter)
    {
        Directory.CreateDirectory(dir);
        string trx = Path.Combine(dir, "dotnet.trx");
        if (File.Exists(trx)) File.Delete(trx);
        string log = Path.Combine(dir, "dotnet.log");
        List<string> args = ["test", Path.Combine(root, "devkit", "CXEX.slnx"), "-c", "Release",
                             "--logger", "trx;LogFileName=dotnet.trx", "--results-directory", dir];
        if (filter is not null) args.AddRange(["--filter", filter]);
        var r = ToolProcess.Run("dotnet", args, new ToolRunOptions { WorkingDirectory = root, Timeout = TimeSpan.FromMinutes(40) });
        File.WriteAllText(log, $"$ {r.CommandLine()}\n{r.StandardOutput}\n--- stderr ---\n{r.StandardError}\n--- {r.Describe()}\n");
        var result = HostSuite.FromTrx(File.Exists(trx) ? TrxReport.Parse(File.ReadAllText(trx)) : null);
        if (result is not null) return (result, null);
        string first = (r.StandardOutput + "\n" + r.StandardError).Split('\n')
            .FirstOrDefault(l => l.Contains("error", StringComparison.OrdinalIgnoreCase))?.Trim() ?? r.Describe();
        return (null, $"dotnet test wrote no results: {first} (log: {log})");
    }
}
