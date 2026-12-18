using System.ComponentModel;
using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;

namespace Tereditor.Samples.Hello;

/// <summary>The plugin's settings: Settings › Plugins keeps them in the plugin's own namespace.</summary>
public sealed record HelloSettings
{
    public string Greeting { get; set; } = "Hello";
}

public sealed record GreetParams(string Name);
public sealed record Greeting(string Message);
public sealed record CountParams;
public sealed record Count(int Value);
public sealed record SlowParams(int Milliseconds);

/// <summary>The agent tool's parameters: the description is what the agent reads.</summary>
public sealed record GreetToolParams([property: Description("Who to greet.")] string Name);

/// <summary>
/// The wire contract both halves name: methods the UI half (or any client) calls, and a state channel that pushes the
/// counter. The host learns only these names; the types stay in the plugin's process.
/// </summary>
public static class HelloContract
{
    public const string Id = "hello";

    /// <summary>Greets someone with the greeting from the settings.</summary>
    public static readonly PluginMethod<GreetParams, Greeting> Greet = new("greet");

    /// <summary>The counter's current value: the snapshot of <see cref="Counter"/>.</summary>
    public static readonly PluginMethod<CountParams, Count> Current = new("current");

    /// <summary>Adds one to the counter, remembers it and pushes it to every view.</summary>
    public static readonly PluginMethod<CountParams, Count> Increment = new("increment");

    /// <summary>Waits before it answers: shows how a slow method behaves (its caller waits; nothing else does).</summary>
    public static readonly PluginMethod<SlowParams, Count> Slow = new("slow");

    public static readonly PluginChannel<Count> Counter = PluginChannel<Count>.State("counter", Current);

    public static readonly PluginContract Contract =
        PluginContract.Create<HelloSettings>(Id, 1, [Greet, Current, Increment, Slow], [Counter], HelloJson.Default);
}

[JsonSerializable(typeof(HelloSettings))]
[JsonSerializable(typeof(GreetParams))]
[JsonSerializable(typeof(Greeting))]
[JsonSerializable(typeof(CountParams))]
[JsonSerializable(typeof(Count))]
[JsonSerializable(typeof(SlowParams))]
[JsonSerializable(typeof(GreetToolParams))]
internal sealed partial class HelloJson : JsonSerializerContext;