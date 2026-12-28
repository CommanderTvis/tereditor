using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Tereditor.Plugins.Acp.Host;

/// <summary>
/// The child plugins that are on now, by plugin id. A child registers its profile when it activates and withdraws it when it
/// stops, so every lookup is made at the time of use: a child switched off stops counting at once. Nothing here names an agent.
/// </summary>
internal sealed class AcpChildren
{
    private readonly ConcurrentDictionary<string, AcpChildProfile> profiles = new();

    /// <summary>Raised after a profile came or went, so open views can redraw.</summary>
    public event Action? Changed;

    public void Register(AcpChildProfile profile)
    {
        if (profile.PluginId.Length == 0) throw new ArgumentException("A child profile needs its plugin id.");
        profiles[profile.PluginId] = profile;
        Changed?.Invoke();
    }

    public void Withdraw(string pluginId)
    {
        if (profiles.TryRemove(pluginId, out _)) Changed?.Invoke();
    }

    public IReadOnlyCollection<AcpChildProfile> All => [.. profiles.Values];

    /// <summary>The child serving an agent: by its registry id, else by the <c>agentInfo.name</c> it answered with (compared without case). Null when none is on.</summary>
    public AcpChildProfile? Of(string agentId, string? agentName) =>
        profiles.Values.OrderBy(profile => profile.PluginId, StringComparer.Ordinal).FirstOrDefault(profile =>
            profile.AgentIds.Contains(agentId, StringComparer.Ordinal) || TerminalEntry(profile)?.Id == agentId ||
            agentName is { Length: > 0 } && profile.AgentNames.Contains(agentName, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The child serving a configured agent. One that has not named itself yet (a custom or wrapped entry before its first chat) also counts when
    /// its command line names the child's agent: <c>bunx antigravity-acp</c>, <c>.../antigravity-acp.sh</c>.
    /// </summary>
    public AcpChildProfile? Of(AcpAgentEntry entry) => Of(entry.Id, entry.AgentName) ?? (entry.AgentName is { Length: > 0 } ? null
        : profiles.Values.OrderBy(profile => profile.PluginId, StringComparer.Ordinal).FirstOrDefault(profile =>
            entry.Args.Prepend(entry.Command).Any(word => profile.AgentIds.Any(id => Names(word, id)))));

    private static bool Names(string word, string id)
    {
        var name = word[(word.LastIndexOfAny(['/', '\\']) + 1)..];
        return name.Equals(id, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(id, StringComparison.OrdinalIgnoreCase) && name[id.Length] is '@' or '.';
    }

    /// <summary>The pane's entry for the child's terminal sessions when no agent of it is set up; null for a child without a terminal program.</summary>
    public static AcpAgentEntry? TerminalEntry(AcpChildProfile profile) => profile.Terminal is not { } terminal ? null
        : new(terminal.Kind + "-terminal", profile.Label, terminal.Command)
        {
            Origin = "terminal",
            Version = terminal.Version,
            TereditorSupport = terminal.TereditorSupport
        };

    /// <summary>The name the agent gave in <c>agentInfo.name</c> (not the title), or null.</summary>
    public static string? AgentName(AcpAgentInfo info) => ((info.Raw["agentInfo"] as JsonObject)?["name"] as JsonValue)?.TryGetValue<string>(out var name) == true ? name : null;

    /// <summary>The longest warning a card shows; the agent wrote it, so it is cut, not trusted.</summary>
    public const int WarningLength = 300;

    /// <summary>
    /// The warning at <paramref name="key"/> of an option's <c>_meta</c> (one property name, dots and all): its <c>title</c> and <c>message</c> as one
    /// line of plain text, control characters removed and cut at <see cref="WarningLength"/>. Empty without a key, a warning or any text.
    /// </summary>
    public static string OptionWarning(JsonObject? meta, string key)
    {
        if (key.Length == 0 || meta?[key] is not JsonObject warning) return "";
        static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
        var title = Plain(Text(warning["title"])).TrimEnd('.', ':', ' ');
        var message = Plain(Text(warning["message"]));
        var text = title.Length > 0 && message.Length > 0 ? title + ": " + message : title + message;
        return text.Length <= WarningLength ? text : text[..(WarningLength - 1)] + "…";
    }

    private static string Plain(string text) =>
        string.Join(' ', new string([.. text.Select(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? ' ' : c)])
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Why a write to a workspace-relative path needs a yes because it controls the child's agent, or null.</summary>
    public static string? ProtectedReason(AcpChildProfile? profile, string relativePath)
    {
        if (profile is null || profile.ProtectedFolders.Count == 0) return null;
        var parts = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Any(part => profile.ProtectedFolders.Contains(part, StringComparer.OrdinalIgnoreCase))
            ? profile.ProtectedWhy.Length > 0 ? profile.ProtectedWhy : $"These files control {profile.Label}." : null;
    }
}

/// <summary>Dotted paths into JSON (<c>_meta.vendor.systemPrompt.append</c>): each part is one property name.</summary>
internal static class AcpJsonPath
{
    private static string[] Parts(string path) => path.Split('.', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The node at the path, or null when a part is missing or not an object.</summary>
    public static JsonNode? Get(JsonObject? root, string path)
    {
        JsonNode? node = root;
        foreach (var part in Parts(path))
            node = node is JsonObject map ? map[part] : null;
        return Parts(path).Length == 0 ? null : node;
    }

    /// <summary>Whether the path holds a JSON true.</summary>
    public static bool IsTrue(JsonObject? root, string path) => Get(root, path) is JsonValue value && value.TryGetValue<bool>(out var on) && on;

    /// <summary>The string at the path, or null.</summary>
    public static string? Text(JsonObject? root, string path) => Get(root, path) is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>Sets the value at the path, making the objects on the way; an existing part that is not an object is replaced.</summary>
    public static void Set(JsonObject root, string path, JsonNode value)
    {
        var parts = Parts(path);
        if (parts.Length == 0) return;
        var map = root;
        foreach (var part in parts[..^1])
        {
            if (map[part] is not JsonObject next) map[part] = next = new JsonObject();
            map = next;
        }
        map[parts[^1]] = value;
    }
}