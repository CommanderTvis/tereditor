using Tereditor.Plugins.Agent.Host;

namespace Tereditor.Plugins.Omp.Host;

/// <summary>
/// Runs the Capabilities tab's changes on the host: <c>omp [--profile &lt;p&gt;] plugin install|uninstall|enable|disable &lt;one argument&gt;</c>
/// (verbs from omp 19.2.1 <c>cli/plugin-cli.ts</c>), with no shell, stdin closed, the workspace as working directory and a time bound,
/// or the deletion of a loose extension file. One change runs at a time and can be canceled. Never <c>--force</c>. Uninstalling a linked plugin
/// removes only the link and keeps the folder (seen with omp 19.2.1).
/// </summary>
public sealed class OmpExtensionChanges
{
    /// <summary>How long an install may run; the other verbs only edit omp's records.</summary>
    public static TimeSpan InstallLimit { get; set; } = TimeSpan.FromMinutes(5);
    public static TimeSpan ChangeLimit { get; set; } = TimeSpan.FromSeconds(60);

    private readonly AgentChanges changes = new();

    /// <summary>Whether a change is running now.</summary>
    public bool Busy => changes.Busy;

    /// <summary>Stops the running change, if any; its process tree is killed.</summary>
    public void Cancel() => changes.Cancel();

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
        return await changes.RunAsync(async cancel =>
        {
            var before = await Task.Run(current, cancel);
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
                // Checks point omp at a fixture home; otherwise the host's own home is omp's.
                var environment = home is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["HOME"] = home, ["USERPROFILE"] = home };
                var (ok, output) = await AgentChanges.CommandAsync(new(executable, Arguments(currentProfile, verb, target), workspaceRoot)
                {
                    Tool = "omp",
                    Environment = environment,
                    Limit = limit
                }, cancel);
                return new(ok, output) { Snapshot = await Task.Run(current, CancellationToken.None) };
            }
        }, busy => new(false, busy), canceled => Fail(canceled, current), cancellationToken);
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
}