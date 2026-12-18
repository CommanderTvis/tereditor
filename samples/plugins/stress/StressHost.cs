using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Samples.Stress;

public sealed record StressSettings
{
    /// <summary>How long the host half waits before it finishes activating: a slow start.</summary>
    public int StartDelayMilliseconds { get; set; }
}

public sealed record Nothing;
public sealed record Count(int Value);
public sealed record Flood(int Messages);

public static class StressContract
{
    public const string Id = "stress";

    /// <summary>Answers at once: the host half is alive.</summary>
    public static readonly PluginMethod<Nothing, Count> Ping = new("ping");

    /// <summary>Never answers: a host half that hangs.</summary>
    public static readonly PluginMethod<Nothing, Count> Hang = new("hang");

    /// <summary>Spins on a thread forever: a host half stuck in a loop.</summary>
    public static readonly PluginMethod<Nothing, Count> Loop = new("loop");

    /// <summary>Publishes this many events at once.</summary>
    public static readonly PluginMethod<Flood, Count> Spam = new("spam");

    public static readonly PluginChannel<Count> Spammed = PluginChannel<Count>.Event("spammed");

    public static readonly PluginContract Contract = PluginContract.Create<StressSettings>(Id, 1, [Ping, Hang, Loop, Spam], [Spammed], StressJson.Default);
}

/// <summary>The host half: it answers, hangs, loops or floods when asked, and starts as slowly as its settings say.</summary>
public sealed class StressHost : PluginHostModule
{
    private int pings;

    public override PluginContract Contract => StressContract.Contract;

    public override async ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context)
    {
        var delay = context.Settings<StressSettings>().StartDelayMilliseconds;
        if (delay > 0)
        {
            context.Log.Info($"Starting slowly: {delay} ms.");
            await Task.Delay(delay);
        }
        context.Method(StressContract.Ping, (_, _, _) => ValueTask.FromResult(new Count(Interlocked.Increment(ref pings))));
        context.Method(StressContract.Hang, async (_, _, _) =>
        {
            // Ignores its cancellation on purpose.
            await Task.Delay(Timeout.Infinite, CancellationToken.None);
            return new Count(0);
        });
        context.Method(StressContract.Loop, (_, _, _) =>
        {
            var spins = 0L;
            while (true) spins++;
        });
        context.Method(StressContract.Spam, (request, _, _) =>
        {
            for (var index = 0; index < request.Messages; index++) context.Publish(StressContract.Spammed, new Count(index));
            for (var index = 0; index < 20_000; index++) context.Log.Info("Spam line " + index);
            return ValueTask.FromResult(new Count(request.Messages));
        });
        context.Log.Info("Stress test is on.");
        return null;
    }
}

[JsonSerializable(typeof(StressSettings))]
[JsonSerializable(typeof(Nothing))]
[JsonSerializable(typeof(Count))]
[JsonSerializable(typeof(Flood))]
internal sealed partial class StressJson : JsonSerializerContext;