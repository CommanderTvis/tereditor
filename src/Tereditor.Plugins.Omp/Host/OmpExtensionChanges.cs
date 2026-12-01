using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.Omp.Host;

/// <summary>
/// Runs the Capabilities tab's changes on the host: <c>omp [--profile &lt;p&gt;] plugin install|uninstall|enable|disable &lt;one argument&gt;</c>
/// (verbs from omp 19.2.1 <c>cli/plugin-cli.ts</c>), with no shell, stdin closed, the workspace as working directory and a time bound,
/// or the deletion of a loose extension file. One change runs at a time and can be canceled.
/// </summary>
public sealed partial class OmpExtensionChanges
{
    /// <summary>How long an install may run; the other verbs only edit omp's records.</summary>
    public static TimeSpan InstallLimit { get; set; } = TimeSpan.FromMinutes(5);
    public static TimeSpan ChangeLimit { get; set; } = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim gate = new(1, 1);
    private CancellationTokenSource? running;

    /// <summary>Whether a change is running now.</summary>
    public bool Busy => gate.CurrentCount == 0;

    /// <summary>Stops the running change, if any; its process tree is killed.</summary>
    public void Cancel() => Volatile.Read(ref running)?.Cancel();

    /// <summary>The words after the executable for a plugin verb: the profile flag (when there is one), <c>plugin</c>, the verb and the target as one word.</summary>
    public static IReadOnlyList<string> Arguments(string profile, string verb, string target) =>
        profile.Length > 0 ? ["--profile", profile, "plugin", verb, target] : ["plugin", verb, target];

    /// <summary>
    /// Runs one change. <paramref name="current"/> reads the extensions again (on the host's thread pool) to check the target against what is
    /// listed now and to send the new list back.
    /// </summary>
    public async Task<OmpExtensionChangeResult> RunAsync(OmpExtensionChangeParams change, string currentProfile, string executable, string workspaceRoot, string? home,
        Func<OmpExtensionsSnapshot> current, CancellationToken cancellationToken)
    {
        if (change.Profile != currentProfile)
            return Fail($"omp now starts with {ProfileWords(currentProfile)}, not {ProfileWords(change.Profile)}. Nothing was changed; check the list again.", current);
        if (!await gate.WaitAsync(0, cancellationToken)) return new(false, "Another change is still running.");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Volatile.Write(ref running, cancel);
        try
        {
            var before = await Task.Run(current, cancel.Token);
            switch (change.Action)
            {
                case OmpExtensionActions.Install:
                    if (!ValidSource(change.Target)) return Fail("This source cannot be passed to omp. Type an npm package, github:user/repo, a git URL, name@marketplace or a folder path, without a leading dash.", current);
                    return await PluginAsync(OmpExtensionActions.Install, change.Target, InstallLimit);
                case OmpExtensionActions.Uninstall or OmpExtensionActions.Enable or OmpExtensionActions.Disable:
                    var item = before.Items.FirstOrDefault(row => row.Id == change.Target && row.Kind is OmpExtensionKinds.Plugin or OmpExtensionKinds.Marketplace);
                    if (item is null || !ValidSource(item.Id)) return Fail("That plugin is not in the list any more.", current);
                    if (change.Action == OmpExtensionActions.Uninstall ? !item.CanRemove : !item.CanToggle) return Fail("omp cannot change that plugin from here.", current);
                    return await PluginAsync(change.Action, item.Id, ChangeLimit);
                case OmpExtensionActions.Delete:
                    return Delete(before, change.Target, current);
                default:
                    return new(false, "Unknown change.");
            }

            async Task<OmpExtensionChangeResult> PluginAsync(string verb, string target, TimeSpan limit)
            {
                var (ok, output) = await RunOmpAsync(executable, Arguments(currentProfile, verb, target), workspaceRoot, home, limit, cancel.Token);
                return new(ok, output) { Snapshot = await Task.Run(current, CancellationToken.None) };
            }
        }
        catch (OperationCanceledException) { return Fail("Canceled.", current); }
        finally
        {
            Volatile.Write(ref running, null);
            gate.Release();
        }
    }

    private static OmpExtensionChangeResult Fail(string message, Func<OmpExtensionsSnapshot> current)
    {
        OmpExtensionsSnapshot? snapshot = null;
        try { snapshot = current(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return new(false, message) { Snapshot = snapshot };
    }

    internal static string ProfileWords(string profile) => profile.Length > 0 ? $"the \"{profile}\" profile" : "the default profile";

    /// <summary>
    /// Deletes a loose extension the list shows, only when the host finds it again as a direct child of one of the two extensions folders:
    /// a file is deleted, a link is removed and its target kept. A real folder is never deleted.
    /// </summary>
    private static OmpExtensionChangeResult Delete(OmpExtensionsSnapshot before, string target, Func<OmpExtensionsSnapshot> current)
    {
        var item = before.Items.FirstOrDefault(row => row.Kind == OmpExtensionKinds.File && row.Id == target && row.CanRemove);
        var parent = item is null ? null : Path.GetDirectoryName(Path.GetFullPath(item.Id));
        if (item is null || parent is null || !(OmpExtensions.SamePath(parent, before.UserExtensionsDirectory) || OmpExtensions.SamePath(parent, before.ProjectExtensionsDirectory)))
            return Fail("That file is not in the list any more.", current);
        try
        {
            var info = new FileInfo(item.Id);
            if (info.LinkTarget is not null || File.Exists(item.Id)) info.Delete();
            else if (new DirectoryInfo(item.Id) is { LinkTarget: not null } link) link.Delete();
            else return Fail("Only a file or a link is deleted here.", current);
            var result = new OmpExtensionChangeResult(true, item.Linked ? "Removed the link " + item.Id + ". Its target was kept." : "Deleted " + item.Id + ".");
            return result with { Snapshot = current() };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return Fail("Couldn't delete " + item.Id + ": " + error.Message, current); }
    }

    public static bool ValidSource(string source) => OmpExtensionSources.Valid(source);

    private static async Task<(bool Ok, string Output)> RunOmpAsync(string executable, IReadOnlyList<string> arguments, string workingDirectory, string? home, TimeSpan limit, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(executable, arguments)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        start.Environment["NO_COLOR"] = "1";
        start.Environment["FORCE_COLOR"] = "0";
        // Checks point omp at a fixture home; otherwise the host's own home is omp's.
        if (home is not null)
        {
            start.Environment["HOME"] = home;
            start.Environment["USERPROFILE"] = home;
        }
        Process process;
        try { process = Process.Start(start) ?? throw new InvalidOperationException("omp could not be started."); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { return (false, $"{executable} could not be run: {error.Message}"); }
        using (process)
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bound.CancelAfter(limit);
            try
            {
                process.StandardInput.Close();
                var output = process.StandardOutput.ReadToEndAsync(bound.Token);
                var errors = process.StandardError.ReadToEndAsync(bound.Token);
                await process.WaitForExitAsync(bound.Token);
                var text = Tail((await output) + "\n" + (await errors));
                return (process.ExitCode == 0, text.Length > 0 ? text : process.ExitCode == 0 ? "Done." : $"omp exited {process.ExitCode}.");
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                if (cancellationToken.IsCancellationRequested) throw;
                return (false, $"omp ran past {(limit.TotalMinutes >= 1 ? $"{limit.TotalMinutes:0} minutes" : $"{limit.TotalSeconds:0} seconds")} and was stopped.");
            }
            catch (IOException error) { return (false, error.Message); }
        }
    }

    /// <summary>The last lines of omp's output, without terminal color codes, so a long install log does not reach the pane whole.</summary>
    internal static string Tail(string text)
    {
        var lines = Ansi().Replace(text, "").Split('\n').Select(line => line.TrimEnd()).Where(line => line.Length > 0).ToArray();
        return string.Join("\n", lines.TakeLast(12));
    }

    [GeneratedRegex(@"\x1b\[[0-9;?]*[A-Za-z]")]
    private static partial Regex Ansi();
}