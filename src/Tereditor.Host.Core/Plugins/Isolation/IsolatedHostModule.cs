using System.Text.Json;
using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Isolation;

namespace Tereditor.Host.Core.Plugins.Isolation;

/// <summary>
/// The host's stand-in for an external plugin's host half, which runs in its own process: its contract, made from the
/// names the process described, with every value as JSON. The runtime routes calls, channels and tools by it as it does
/// for a builtin; the plugin's own types and their validation stay in the process. Its settings are any JSON object,
/// stored unvalidated, since the host has no type to check them against.
/// </summary>
internal sealed class IsolatedHostModule(PluginContract contract) : PluginHostModule
{
    public override PluginContract Contract { get; } = contract;

    // The process activates the host half itself (PluginRuntime.ActivateHostHalfAsync); nothing here runs plugin code.
    public override ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context) =>
        throw new InvalidOperationException("An external plugin's host half activates in its own process.");

    /// <summary>The contract the process described, over JSON.</summary>
    public static PluginContract Describe(string id, HostDescription description)
    {
        var methods = description.Methods.Distinct(StringComparer.Ordinal).ToDictionary(name => name, name => new PluginMethod<JsonElement, JsonElement>(name), StringComparer.Ordinal);
        var channels = new List<PluginChannelSpec>();
        foreach (var channel in description.Channels)
        {
            if (channel.Kind == "event") channels.Add(PluginChannel<JsonElement>.Event(channel.Name));
            else if (channel.Kind == "state" && channel.Snapshot is { } snapshot && methods.TryGetValue(snapshot, out var method))
                channels.Add(PluginChannel<JsonElement>.State(channel.Name, method, [.. channel.Key]));
            else throw new InvalidOperationException($"plugin {id} declares channel {channel.Name} as {channel.Kind} with snapshot {channel.Snapshot ?? "none"}, which its methods do not match");
        }
        return PluginContract.Create<IsolatedSettings>(id, description.WireVersion, [.. methods.Values], channels, IsolatedHostJson.Default);
    }
}

/// <summary>An external host half's settings as the host keeps them: any JSON object, which only its process can read as its type.</summary>
internal sealed class IsolatedSettings : Dictionary<string, JsonElement>;

[JsonSerializable(typeof(IsolatedSettings))]
internal sealed partial class IsolatedHostJson : JsonSerializerContext;