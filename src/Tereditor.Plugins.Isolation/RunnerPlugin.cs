using System.Text.Json;

namespace Tereditor.Plugins.Isolation;

/// <summary>
/// The runner's <c>plugin</c> mode: one external plugin's process, which holds both halves and serves every client. The host
/// starts it with the plugin in <see cref="RunnerInit"/>; the runner loads the UI half before it answers <c>Ready</c>.
/// Each client's UI context is a handle the host lends, and these members act on it.
/// </summary>
public static class RunnerPlugin
{
    public const string Mode = "plugin";

    /// <summary>
    /// Activates the UI half on the context a <see cref="UIActivation"/> names, with its settings mirrored first, and
    /// answers what <c>Activate</c> registered: a list of <see cref="UIRegistration"/>, in order, which the trusted side
    /// replays while its activation guard is open.
    /// </summary>
    public static readonly int ActivateUI = IsoMember.Id("plugin.activate-ui");
    /// <summary>Runs the disposer the activation on the context the payload names returned, and forgets the context.</summary>
    public static readonly int DisposeUI = IsoMember.Id("plugin.dispose-ui");
    /// <summary>
    /// Stores a mirrored member's value for a context (<see cref="UIMirror"/>), and tells the plugin's settings observers
    /// when it is the settings. The trusted side awaits it before it answers the call that changed the value.
    /// </summary>
    public static readonly int Mirror = IsoMember.Id("plugin.mirror");

    /// <summary>Describes the host half's contract (<see cref="HostDescription"/>): its wire version, methods and channels.</summary>
    public static readonly int DescribeHost = IsoMember.Id("plugin.describe-host");
    /// <summary>
    /// Activates the host half with its settings (<see cref="HostActivation"/>) and answers what it registered
    /// (<see cref="HostRegistrations"/>); what it registers later arrives as <see cref="Register"/> one-ways.
    /// </summary>
    public static readonly int ActivateHost = IsoMember.Id("plugin.activate-host");
    /// <summary>Runs the host half's disposer.</summary>
    public static readonly int DisposeHost = IsoMember.Id("plugin.dispose-host");
    /// <summary>Calls one of the host half's methods (<see cref="HostMethodCall"/>) and answers its result as JSON.</summary>
    public static readonly int CallMethod = IsoMember.Id("plugin.call-method");
    /// <summary>Runs one of the host half's tools (<see cref="HostToolCall"/>) and answers a <see cref="HostToolReply"/>.</summary>
    public static readonly int RunTool = IsoMember.Id("plugin.run-tool");
    /// <summary>Hands the host half its settings namespace (without <c>enabled</c>) after a change; its observers run.</summary>
    public static readonly int HostSettings = IsoMember.Id("plugin.host-settings");
    /// <summary>Runner to host, one-way: a publish on one of the plugin's channels (<see cref="HostPublish"/>).</summary>
    public static readonly int Publish = IsoMember.Id("plugin.publish");
    /// <summary>Runner to host, one-way: a method or tool registered after activation (<see cref="HostRegistrations"/>).</summary>
    public static readonly int Register = IsoMember.Id("plugin.register");

    /// <summary>Host to runner: answered on the plugin's UI thread, so the host knows the thread still runs.</summary>
    public static readonly int Ping = IsoMember.Id("plugin.ping");

    public static string Encode(HostDescription value) => JsonSerializer.Serialize(value, IsolationJsonContext.Default.HostDescription);
    public static string Encode(HostActivation value) => JsonSerializer.Serialize(value, IsolationJsonContext.Default.HostActivation);
    public static string Encode(HostRegistrations value) => JsonSerializer.Serialize(value, IsolationJsonContext.Default.HostRegistrations);
    public static string Encode(HostMethodCall value) => JsonSerializer.Serialize(value, IsolationJsonContext.Default.HostMethodCall);
    public static string Encode(HostToolCall value) => JsonSerializer.Serialize(value, IsolationJsonContext.Default.HostToolCall);
    public static string Encode(HostToolReply value) => JsonSerializer.Serialize(value, IsolationJsonContext.Default.HostToolReply);
    public static string Encode(HostPublish value) => JsonSerializer.Serialize(value, IsolationJsonContext.Default.HostPublish);
    public static HostDescription DecodeDescription(string json) => Decode(json, IsolationJsonContext.Default.HostDescription);
    public static HostActivation DecodeHostActivation(string json) => Decode(json, IsolationJsonContext.Default.HostActivation);
    public static HostRegistrations DecodeHostRegistrations(string json) => Decode(json, IsolationJsonContext.Default.HostRegistrations);
    public static HostMethodCall DecodeMethodCall(string json) => Decode(json, IsolationJsonContext.Default.HostMethodCall);
    public static HostToolCall DecodeToolCall(string json) => Decode(json, IsolationJsonContext.Default.HostToolCall);
    public static HostToolReply DecodeToolReply(string json) => Decode(json, IsolationJsonContext.Default.HostToolReply);
    public static HostPublish DecodePublish(string json) => Decode(json, IsolationJsonContext.Default.HostPublish);

    public static string Encode(UIActivation activation) => JsonSerializer.Serialize(activation, IsolationJsonContext.Default.UIActivation);
    public static string Encode(UIMirror mirror) => JsonSerializer.Serialize(mirror, IsolationJsonContext.Default.UIMirror);
    public static string Encode(List<UIRegistration> registrations) => JsonSerializer.Serialize(registrations, IsolationJsonContext.Default.ListUIRegistration);

    public static UIActivation DecodeActivation(string json) => Decode(json, IsolationJsonContext.Default.UIActivation);
    public static UIMirror DecodeMirror(string json) => Decode(json, IsolationJsonContext.Default.UIMirror);
    public static List<UIRegistration> DecodeRegistrations(string json) => Decode(json, IsolationJsonContext.Default.ListUIRegistration);

    private static T Decode<T>(string json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
    {
        try { return JsonSerializer.Deserialize(json, type) ?? throw new IsoCallException(IsoError.InvalidParams, "Empty arguments."); }
        catch (JsonException error) { throw new IsoCallException(IsoError.InvalidParams, "Invalid arguments: " + error.Message); }
    }
}

/// <summary>
/// Activate the UI half on a client's context, whose settings (the namespace without <c>enabled</c>) come first. The
/// client key is the one the UI half's requests to its own host half carry.
/// </summary>
public sealed record UIActivation(long Context, string Settings, string ClientKey = "");

/// <summary>A host half's contract as names: what the host needs to route calls and channels without the plugin's types.</summary>
public sealed record HostDescription(int WireVersion, List<string> Methods, List<HostChannel> Channels);

/// <summary>One channel of a host half's contract: <c>state</c> or <c>event</c>, a state channel's snapshot method and key fields.</summary>
public sealed record HostChannel(string Name, string Kind, string? Snapshot, List<string> Key);

/// <summary>Activate the host half with its settings namespace, without <c>enabled</c>.</summary>
public sealed record HostActivation(string Settings);

/// <summary>What a host half registered: its method handlers by name and its tools.</summary>
public sealed record HostRegistrations(List<string> Methods, List<HostTool> Tools);

/// <summary>One tool of a host half, with the JSON schema of its parameters, made in the plugin's process from its own types.</summary>
public sealed record HostTool(string Name, string Label, string Description, string Schema);

/// <summary>A call of one of the host half's methods, its params as JSON, from a client.</summary>
public sealed record HostMethodCall(string Method, string Params, string ClientKey);

/// <summary>A run of one of the host half's tools, its arguments as JSON, from a terminal's agent.</summary>
public sealed record HostToolCall(string Tool, string Arguments, string Cwd, string? WorkspaceId, string? Terminal);

/// <summary>A tool's result.</summary>
public sealed record HostToolReply(string Text, bool IsError);

/// <summary>A publish on one of the plugin's channels, to every subscriber or to one client.</summary>
public sealed record HostPublish(string Channel, string Payload, string? ClientKey);

/// <summary>A mirrored member's value for one context and one argument list (the payload its proxy writes).</summary>
public sealed record UIMirror(long Context, int Member, string Arguments, string Json);

/// <summary>One call the plugin made on its context: a generated member id and its payload.</summary>
public sealed record UIRegistration(int Member, string Payload);