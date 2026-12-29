using Avalonia.Controls;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api;
using Tereditor.UI.Plugins;
using Tereditor.UI.State;

namespace Tereditor.UI.Panels;

/// <summary>
/// Turning plugins on and off through the host, shared by Settings › Plugins and the first-run guide so both follow one rule set.
/// Disabling is one change (the host turns dependents off with it). Enabling is refused with a reason when a dependency in the chain
/// is missing, refused or failed; otherwise it asks first when disabled dependencies must come along, then turns everything on in one
/// change. An external plugin that asks for permissions the user has not allowed shows them first (<see cref="AgreeAsync"/>).
/// Nothing changes locally: the switches follow the host's next snapshot.
/// </summary>
internal static class PluginSwitches
{
    /// <summary>Turns <paramref name="entries"/> on. Returns the problem to show, or null when they are on or the user declined.</summary>
    public static async Task<string?> EnableAsync(SharedState state, Window owner, IReadOnlyList<PluginRosterEntry> entries)
    {
        var roster = state.Current.Plugins;
        var wanted = entries.Where(entry => entry.Status == PluginStatus.Disabled).ToList();
        if (wanted.Count == 0) return null;
        foreach (var entry in wanted)
            if (PluginRegistry.Unavailable(entry.Id, roster) is { } blocked)
                return $"Can't turn on {entry.Label}: it needs {Label(blocked.Id, roster)}, which {blocked.Why}.";
        var ids = wanted.Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
        var dependencies = wanted.SelectMany(entry => PluginRegistry.ToEnable(entry.Id, roster)).Where(id => !ids.Contains(id)).Distinct().ToList();
        var subject = string.Join(", ", wanted.Select(entry => entry.Label));
        if (dependencies.Count > 0)
        {
            var names = string.Join(", ", dependencies.Select(id => Label(id, roster)));
            if (!await Dialogs.Confirm(owner, $"Also turn on {names}?", $"{subject} {(wanted.Count == 1 ? "depends" : "depend")} on {names}, currently off.", "Enable", "PluginEnableDependencies"))
                return null;
        }
        var enabled = ids.Concat(dependencies).ToList();
        var grants = new List<HostStateChange>();
        foreach (var entry in enabled.Select(id => roster.FirstOrDefault(entry => entry.Id == id)).OfType<PluginRosterEntry>().Where(entry => entry.Ungranted.Count > 0))
        {
            if (!await AgreeAsync(owner, entry)) return null;
            grants.Add(HostStateChange.GrantPlugin(entry.Id, entry.Permissions));
        }
        // One change: the plugin never starts between the answer and the switch.
        return await Change(state, $"Couldn't enable {subject}", [.. grants, .. enabled.Select(id => HostStateChange.PluginEnabled(id, true))]);
    }

    /// <summary>Asks for the permissions a plugin that is already on still needs, after an update added some. Returns the problem to show, or null.</summary>
    public static async Task<string?> ReviewAsync(SharedState state, Window owner, PluginRosterEntry entry) =>
        entry.Ungranted.Count == 0 || !await AgreeAsync(owner, entry) ? null
            : await Change(state, $"Couldn't save the permissions of {entry.Label}", [HostStateChange.GrantPlugin(entry.Id, entry.Permissions)]);

    // The whole list is shown each time, with what is new first: the user answers for all of it.
    // Permissions are granted all or none. There is deliberately no switch per permission.
    private static Task<bool> AgreeAsync(Window owner, PluginRosterEntry entry)
    {
        var before = entry.Permissions.Where(permission => !entry.Ungranted.Contains(permission)).ToList();
        var text = before.Count == 0 ? "This plugin asks to:\n" + List(entry.Ungranted)
            : "This plugin now also asks to:\n" + List(entry.Ungranted) + "\n\nYou already allowed it to:\n" + List(before);
        return Dialogs.Confirm(owner, $"Allow {entry.Label}?", text + "\n\nIt can use nothing else outside its own folder. Only allow a plugin you trust.", "Allow", "PluginAllow");
    }

    private static string List(IEnumerable<string> permissions) => string.Join("\n", permissions.Select(permission => "• " + PluginPermissions.Describe(permission)));

    /// <summary>Turns <paramref name="entries"/> off; the host turns off what depends on them. Returns the problem to show, or null.</summary>
    public static Task<string?> DisableAsync(SharedState state, IReadOnlyList<PluginRosterEntry> entries)
    {
        var wanted = entries.Where(entry => entry.Status != PluginStatus.Disabled).ToList();
        return wanted.Count == 0 ? Task.FromResult<string?>(null)
            : Change(state, $"Couldn't disable {string.Join(", ", wanted.Select(entry => entry.Label))}", [.. wanted.Select(entry => HostStateChange.PluginEnabled(entry.Id, false))]);
    }

    // The embedded host runs Core on the caller's thread until its first real wait, so the change starts off the UI thread.
    private static async Task<string?> Change(SharedState state, string failure, HostStateChange[] changes)
    {
        try { await Task.Run(() => state.ChangeAsync(changes)); return null; }
        catch (Exception problem) when (problem is not OperationCanceledException) { return failure + ": " + problem.Message; }
    }

    private static string Label(string id, IReadOnlyList<PluginRosterEntry> roster) => roster.FirstOrDefault(entry => entry.Id == id)?.Label ?? id;
}