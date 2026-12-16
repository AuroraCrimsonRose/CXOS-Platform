// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System.Security.Cryptography;
using System.Text;

namespace CXEX.Tools;

/// <summary>
/// The backup and restore under <c>cxk test sabotage</c>, owning what every
/// hand-written matrix script got wrong at least once (HANDOFF's mistakes
/// list): each file is backed up once per run, before its first edit, so two
/// edits to one file restore the original and not the half-sabotaged copy;
/// the backup is on disk with a manifest written before the file is touched,
/// so a run that dies mid-way is restored by the next one; a restore checks
/// each file's hash against the original's; and the tree's state (every
/// change git sees) is compared before and after.
/// </summary>
public sealed class TreeGuard
{
    private readonly string _repo;
    private readonly string _dir;
    private string Manifest => Path.Combine(_dir, "manifest.txt");
    private readonly HashSet<string> _backed = new(StringComparer.Ordinal);
    private readonly Action<string>? _beforeWrite;
    private readonly TimeSpan _retryDelay;

    /// <summary>
    /// How often a write to the tree is tried. Windows refuses to write a file
    /// another process has mapped or opened without sharing, as the code
    /// graph's indexer does for a moment when the run edits a file; fifty tries
    /// 100 ms apart outlast that and still fail a lock that stays.
    /// </summary>
    private const int WriteAttempts = 50;

    /// <param name="beforeWrite">Tests only: called before each write to the
    /// tree with the file's path, and may throw as a refused write would.</param>
    /// <param name="retryDelay">Between refused writes; 100 ms when omitted.</param>
    public TreeGuard(string repo, string stateDir, Action<string>? beforeWrite = null, TimeSpan? retryDelay = null)
    {
        _repo = repo;
        _dir = stateDir;
        _beforeWrite = beforeWrite;
        _retryDelay = retryDelay ?? TimeSpan.FromMilliseconds(100);
        Directory.CreateDirectory(_dir);
    }

    /// <summary>Writes a file of the tree, trying again while it is refused.</summary>
    private void Write(string path, byte[] bytes)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                _beforeWrite?.Invoke(path);
                File.WriteAllBytes(path, bytes);
                return;
            }
            catch (IOException) when (attempt < WriteAttempts)
            {
                Thread.Sleep(_retryDelay);
            }
        }
    }

    /// <summary>Whether an earlier run left files sabotaged (it died before restoring them).</summary>
    public bool Pending => File.Exists(Manifest);

    /// <summary>
    /// Applies a run's edits in order, backing each file up first. Null on
    /// success; otherwise why, with the tree already restored.
    /// </summary>
    public string? Apply(IEnumerable<SabotageEdit> edits)
    {
        foreach (var e in edits)
        {
            string path = Path.Combine(_repo, e.File);
            if (!File.Exists(path)) { Restore(); return $"{e.File} does not exist"; }
            string content = File.ReadAllText(path);
            var (result, problem) = SabotageFile.Apply(content, e);
            if (problem is not null) { Restore(); return problem; }
            Backup(e.File, path);
            try
            {
                Write(path, new UTF8Encoding(false).GetBytes(result));
            }
            catch (IOException ex)
            {
                var left = Restore();
                return $"{e.File} could not be written ({ex.Message})"
                     + (left.Count == 0 ? "" : "; the restore failed too: " + string.Join("; ", left));
            }
        }
        return null;
    }

    private void Backup(string rel, string path)
    {
        if (!_backed.Add(rel)) return;   // once per run: the original, never a half-edited copy
        byte[] bytes = File.ReadAllBytes(path);
        string name = $"{_backed.Count:D3}.bak";
        File.WriteAllBytes(Path.Combine(_dir, name), bytes);
        // the manifest line goes to disk before the file is touched
        using var f = new FileStream(Manifest, FileMode.Append, FileAccess.Write, FileShare.None);
        byte[] line = Encoding.UTF8.GetBytes($"{name}\t{Hash(bytes)}\t{rel}\n");
        f.Write(line);
        f.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Puts back every file the manifest names and checks each against its
    /// original's hash. Returns the problems (empty when all went back).
    /// </summary>
    public IReadOnlyList<string> Restore()
    {
        var problems = new List<string>();
        if (File.Exists(Manifest))
        {
            string[] lines = File.ReadAllLines(Manifest);
            var kept = new List<string>();   // lines whose file stayed out, with their backups
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                string[] f = line.Split('\t', 3);
                if (f.Length != 3) { problems.Add($"a manifest line that is not 'backup hash path': {line}"); kept.Add(line); continue; }
                string bak = Path.Combine(_dir, f[0]), dst = Path.Combine(_repo, f[2]);
                if (!File.Exists(bak)) { problems.Add($"the backup of {f[2]} is missing"); kept.Add(line); continue; }
                byte[] bytes = File.ReadAllBytes(bak);
                if (Hash(bytes) != f[1]) { problems.Add($"the backup of {f[2]} is not the file it backed up"); kept.Add(line); continue; }
                // a file the run never managed to change is not written: it may be the one still locked
                if (!File.Exists(dst) || Hash(File.ReadAllBytes(dst)) != f[1])
                {
                    try { Write(dst, bytes); }
                    catch (IOException ex) { problems.Add($"{f[2]} could not be written back ({ex.Message})"); kept.Add(line); continue; }
                    if (Hash(File.ReadAllBytes(dst)) != f[1]) { problems.Add($"{f[2]} did not go back"); kept.Add(line); continue; }
                }
                // off the manifest before its backup goes, so a restore that dies
                // after this point leaves a manifest naming only what is still out
                SetManifest(kept.Concat(lines.Skip(i + 1)));
                File.Delete(bak);
            }
            SetManifest(kept);   // kept, with its backups, if anything stayed out
        }
        _backed.Clear();
        return problems;
    }

    /// <summary>
    /// Every change git sees in the tree (tracked diffs and untracked files,
    /// not ignored ones, so build output does not count), as one hash. Null
    /// if git could not say. <paramref name="exclude"/>: paths (relative,
    /// git pathspecs) left out, as the baseline cache leaves out the
    /// sabotage files, which no build reads.
    /// </summary>
    public string? Fingerprint(params string[] exclude)
    {
        string[] spec = exclude.Length == 0 ? [] : ["--", ".", .. exclude.Select(e => ":(exclude)" + e)];
        var status = ToolProcess.Run("git", ["-C", _repo, "status", "--porcelain=v1", "--untracked-files=all", .. spec]);
        var diff = ToolProcess.Run("git", ["-C", _repo, "diff", "--binary", "HEAD", .. spec]);
        if (!status.Ok || !diff.Ok) return null;
        var sb = new StringBuilder(status.StandardOutput).Append('\0').Append(diff.StandardOutput);
        // untracked files' contents too: a status line says only that one exists
        foreach (string l in status.StandardOutput.Split('\n'))
            if (l.StartsWith("?? ", StringComparison.Ordinal))
            {
                string p = Path.Combine(_repo, l[3..].Trim().Trim('"'));
                if (File.Exists(p)) sb.Append('\0').Append(Hash(File.ReadAllBytes(p)));
            }
        return Hash(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    /// <summary>Replaces the manifest (on disk before returning), or deletes it when nothing is left.</summary>
    private void SetManifest(IEnumerable<string> lines)
    {
        var all = lines.ToList();
        if (all.Count == 0) { File.Delete(Manifest); return; }
        string tmp = Manifest + ".tmp";
        using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            f.Write(Encoding.UTF8.GetBytes(string.Concat(all.Select(l => l + "\n"))));
            f.Flush(flushToDisk: true);
        }
        File.Move(tmp, Manifest, overwrite: true);
    }

    private static string Hash(byte[] b) => Convert.ToHexString(SHA256.HashData(b));
}
