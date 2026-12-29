using System.Diagnostics;

namespace Tereditor.Checks;

/// <summary>
/// Fails when a committed mise lock file (mise.lock, mise.android.lock, mise.browser.lock) is incomplete: `mise lock` run on a copy of the
/// manifests would add or change an entry. mise writes every missing platform entry on its next install, so an incomplete lock shows up as
/// a changed file in every checkout that installs a tool. The copy keeps the check from touching the checkout, and `mise lock` needs no network for a lock that is complete.
/// The locks are written by the pinned mise (scripts/mise-pinned), not by a mise on the machine: a newer one lists fewer platforms for
/// a tool limited to one OS and records `unsupported_platforms`, so it never reproduces the committed files.
/// </summary>
internal static class MiseLockChecks
{
    private static readonly (string Environment, string Lock)[] Locks = [("", "mise.lock"), ("android", "mise.android.lock"), ("browser", "mise.browser.lock")];

    /// <summary>The (table, key, value) lines of a lock file, so a different mise version's layout does not matter, and the provenance mise records for the platform it installed on does not either.</summary>
    private static HashSet<string> Entries(string path)
    {
        var entries = new HashSet<string>(StringComparer.Ordinal);
        var table = "";
        foreach (var line in File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#'))
        {
            if (line[0] == '[') table = line;
            else if (!line.StartsWith("provenance", StringComparison.Ordinal)) entries.Add(table + " " + line);
        }
        return entries;
    }

    internal static void Run()
    {
        if (BoundaryChecks.Checkout() is not { } root) { Console.WriteLine("SKIP mise-lock: no source checkout"); return; }
        var work = CheckRoot.Create("mise-lock");
        foreach (var file in new[] { "mise.toml", "mise.android.toml", "mise.browser.toml" }.Concat(Locks.Select(l => l.Lock)))
            File.Copy(Path.Combine(root, file), Path.Combine(work, file));
        var stale = new List<string>();
        var mise = Path.Combine(root, "scripts", OperatingSystem.IsWindows() ? "mise-pinned.cmd" : "mise-pinned");
        // The first call downloads the pinned release when this machine has none; the lock runs below have no network.
        using (var bootstrap = Process.Start(new ProcessStartInfo(mise, "--version") { WorkingDirectory = work, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false }) ?? throw new InvalidOperationException("Cannot start scripts/mise-pinned."))
        {
            var bootstrapOutput = bootstrap.StandardOutput.ReadToEndAsync();
            var bootstrapError = bootstrap.StandardError.ReadToEndAsync();
            if (!bootstrap.WaitForExit(300_000)) { bootstrap.Kill(true); throw new InvalidOperationException("The pinned mise did not download in five minutes."); }
            if (bootstrap.ExitCode != 0) throw new InvalidOperationException($"scripts/mise-pinned failed with exit code {bootstrap.ExitCode}: {bootstrapError.Result}{bootstrapOutput.Result}");
        }
        foreach (var (environment, lockFile) in Locks)
        {
            var info = new ProcessStartInfo(mise, "lock") { WorkingDirectory = work, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            info.Environment["MISE_ENV"] = environment;
            info.Environment["MISE_LOCKED"] = "0"; // refreshing is the point: the result is compared with the committed file
            info.Environment["MISE_TRUSTED_CONFIG_PATHS"] = work;
            // The lock must be complete without the network: no proxy means any download fails the run instead of filling a gap.
            foreach (var name in new[] { "HTTPS_PROXY", "HTTP_PROXY", "https_proxy", "http_proxy" }) info.Environment[name] = "http://127.0.0.1:1";
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Cannot start scripts/mise.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(120_000)) { process.Kill(true); throw new InvalidOperationException($"mise lock for {lockFile} did not finish in two minutes."); }
            if (process.ExitCode != 0) throw new InvalidOperationException($"mise lock for {lockFile} failed with exit code {process.ExitCode}: {error.Result}{output.Result}");
        }
        foreach (var (_, lockFile) in Locks)
            if (!Entries(Path.Combine(root, lockFile)).SetEquals(Entries(Path.Combine(work, lockFile)))) stale.Add(lockFile);
        if (stale.Count > 0) throw new InvalidOperationException($"{string.Join(", ", stale)} is incomplete: run MISE_LOCKED=0 scripts/mise-pinned lock (MISE_ENV=android or browser for the other two) and commit the result.");
        Console.WriteLine("PASS mise-lock: every committed mise lock file is complete");
    }
}