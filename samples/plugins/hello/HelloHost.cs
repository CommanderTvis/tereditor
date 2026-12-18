using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Samples.Hello;

/// <summary>
/// The host half: it runs in the plugin's own process on the host, next to the project's files. It answers the
/// contract's methods, keeps the counter in a state file, publishes it on the channel and offers agents a tool.
/// </summary>
public sealed class HelloHost : PluginHostModule
{
    private const string CounterFile = "counter";

    public override PluginContract Contract => HelloContract.Contract;

    public override ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context)
    {
        var count = context.ReadState(CounterFile, new Count(0));
        context.Method(HelloContract.Greet, (request, _, _) =>
            ValueTask.FromResult(new Greeting($"{context.Settings<HelloSettings>().Greeting}, {request.Name}!")));
        context.Method(HelloContract.Current, (_, _, _) => ValueTask.FromResult(count));
        context.Method(HelloContract.Increment, (_, _, _) =>
        {
            count = new Count(count.Value + 1);
            context.WriteState(CounterFile, count);
            context.Publish(HelloContract.Counter, count);
            return ValueTask.FromResult(count);
        });
        context.Method(HelloContract.Slow, async (request, _, cancellationToken) =>
        {
            await Task.Delay(request.Milliseconds, cancellationToken);
            return count;
        });
        context.Tool(new PluginTool<GreetToolParams>("hello_greet", "Greet", "Greets someone the way the Hello plugin's settings say.",
            (request, _, _) => ValueTask.FromResult(new PluginToolResult($"{context.Settings<HelloSettings>().Greeting}, {request.Name}!"))));
        context.OnSettings<HelloSettings>(settings => context.Log.Info("The greeting is now " + settings.Greeting));
        context.Log.Info($"Hello is on; the counter is at {count.Value}.");
        return ValueTask.FromResult<PluginDisposer?>(() =>
        {
            context.Log.Info("Hello is off.");
            return ValueTask.CompletedTask;
        });
    }
}