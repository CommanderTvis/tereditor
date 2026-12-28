using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;

using Tereditor.Host.Core.Plugins;
using Tereditor.Host.Protocol;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Isolation;

namespace Tereditor.Host.Remote;

public sealed class PluginRpc(PluginRuntime plugins, PluginSurfaceSessions sessions, IHostApplicationLifetime lifetime) : IPluginRpc
{
    public async ValueTask<PluginRosterReply> ListAsync(PluginRosterRequest request, CallContext context = default) =>
        new() { Plugins = PluginWire.Map(await plugins.ListAsync(context.CancellationToken)) };

    public async ValueTask<PluginRosterReply> RescanAsync(PluginRosterRequest request, CallContext context = default) =>
        new() { Plugins = PluginWire.Map(await plugins.RescanAsync(context.CancellationToken)) };

    public async ValueTask<PluginRosterReply> RetryAsync(PluginRetryRequest request, CallContext context = default) =>
        new() { Plugins = PluginWire.Map(await plugins.RetryAsync(request.Id, context.CancellationToken)) };

    public async ValueTask<PluginLogReply> LogAsync(PluginRetryRequest request, CallContext context = default) =>
        new() { Lines = [.. await plugins.LogAsync(request.Id, context.CancellationToken)] };

    public async ValueTask<PluginCallReply> CallAsync(PluginCallMessage request, CallContext context = default)
    {
        JsonElement parameters;
        try { parameters = request.ParamsJson.Length == 0 ? default : JsonSerializer.Deserialize(request.ParamsJson, PluginJson.TypeInfo<JsonElement>()); }
        catch (JsonException error) { throw Map(new PluginCallException(PluginCallError.InvalidParams, "Params are not JSON: " + error.Message)); }
        try
        {
            var result = await plugins.CallAsync(new(request.PluginId, request.Method,
                parameters.ValueKind == JsonValueKind.Undefined ? null : parameters, request.ClientKey), context.CancellationToken);
            return new() { ResultJson = PluginWire.Json(result, plugins.ResultTypeInfo(request.PluginId, request.Method)) };
        }
        catch (PluginCallException error) { throw Map(error); }
    }

    public async IAsyncEnumerable<PluginPushMessage> SubscribeAsync(PluginSubscribeMessage request, CallContext context = default)
    {
        // Streams end with the host so a graceful shutdown does not wait for subscribers.
        using var call = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, lifetime.ApplicationStopping);
        object? key = request.KeyJson.Length == 0 ? null : JsonSerializer.Deserialize(request.KeyJson, PluginJson.TypeInfo<JsonElement>());
        IAsyncEnumerable<object?> pushes;
        try { pushes = plugins.SubscribeAsync(new(request.PluginId, request.Channel, key, request.ClientKey), call.Token); }
        catch (PluginCallException error) { throw Map(error); }
        var payload = plugins.PayloadTypeInfo(request.PluginId, request.Channel);
        await using var reader = pushes.GetAsyncEnumerator(call.Token);
        while (true)
        {
            try { if (!await reader.MoveNextAsync()) yield break; }
            catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested) { yield break; }
            yield return new() { PayloadJson = PluginWire.Json(reader.Current, payload) };
        }
    }

    public async ValueTask<PluginFileReply> ReadFileAsync(PluginFileRequest request, CallContext context = default) =>
        await plugins.ReadFileAsync(request.PluginId, request.Path, context.CancellationToken) is { } data ? new() { Found = true, Data = data } : new();

    // A call carries one session: a dropped call leaves it waiting out the grace for a resume, and a client that ends
    // its messages closes it.
    public async IAsyncEnumerable<PluginSurfaceDown> SurfaceAsync(IAsyncEnumerable<PluginSurfaceUp> up, CallContext context = default)
    {
        using var call = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, lifetime.ApplicationStopping);
        var inputs = up.GetAsyncEnumerator(call.Token);
        HostedSurfaceSession? hosted = null;
        Channel<PluginSurfaceDown>? link = null;
        var reading = Task.CompletedTask;
        try
        {
            if (!await inputs.MoveNextAsync()) throw new RpcException(new Status(StatusCode.InvalidArgument, "A plugin session starts with Open or Resume."));
            var first = inputs.Current;
            hosted = first.Kind switch
            {
                PluginSurfaceUpKind.Open => await OpenAsync(first, call.Token),
                PluginSurfaceUpKind.Resume => sessions.Find(first.Session) ?? throw new RpcException(new Status(StatusCode.NotFound, "The plugin's session ended.")),
                _ => throw new RpcException(new Status(StatusCode.InvalidArgument, "A plugin session starts with Open or Resume."))
            };
            link = hosted.Attach(first.Kind == PluginSurfaceUpKind.Open, first.Ack);
            reading = ReadAsync(inputs, hosted, link);
            await foreach (var message in link.Reader.ReadAllAsync(call.Token)) yield return message;
        }
        finally
        {
            if (link is not null) hosted!.Detach(link);
            else if (hosted is not null) await hosted.DisposeAsync();
            await call.CancelAsync();
            try { await reading; } catch (Exception) { }
            await inputs.DisposeAsync();
        }
    }

    private async Task<HostedSurfaceSession> OpenAsync(PluginSurfaceUp open, CancellationToken cancellationToken)
    {
        try { return await sessions.OpenAsync(plugins, open.PluginId, open.ClientKey, cancellationToken); }
        catch (InvalidOperationException error) { throw new RpcException(new Status(StatusCode.FailedPrecondition, error.Message)); }
        catch (IsoCallException error) { throw new RpcException(new Status(StatusCode.FailedPrecondition, error.Message)); }
        catch (IOException error) { throw new RpcException(new Status(StatusCode.FailedPrecondition, error.Message)); }
    }

    private static async Task ReadAsync(IAsyncEnumerator<PluginSurfaceUp> inputs, HostedSurfaceSession hosted, Channel<PluginSurfaceDown> link)
    {
        try
        {
            while (await inputs.MoveNextAsync()) hosted.Receive(link, inputs.Current);
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.InvalidArgument)
        {
            // A client that breaks the session's protocol loses it.
            link.Writer.TryComplete(error);
            await hosted.DisposeAsync();
            return;
        }
        catch (Exception)
        {
            link.Writer.TryComplete();
            return;
        }
        await hosted.DisposeAsync();
    }

    private static RpcException Map(PluginCallException error) => new(new Status(error.Error switch
    {
        PluginCallError.Unknown => StatusCode.NotFound,
        PluginCallError.Disabled => StatusCode.FailedPrecondition,
        PluginCallError.InvalidParams => StatusCode.InvalidArgument,
        _ => StatusCode.Unknown
    }, error.Message));
}

internal static class PluginWire
{
    // A value is written as its contract's declared type when known: its runtime type may be a compiler-made
    // collection or a derived type that needs its base's discriminator.
    internal static byte[] Json(object? value, JsonTypeInfo? declared = null) =>
        value is null ? "null"u8.ToArray() : JsonSerializer.SerializeToUtf8Bytes(value, declared ?? PluginJson.TypeInfo(value.GetType()));

    private static string Name<T>(T value) where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    internal static List<PluginRosterMessage> Map(IEnumerable<PluginRosterEntry> roster) => roster.Select(entry => new PluginRosterMessage
    {
        Id = entry.Id,
        Label = entry.Label,
        Description = entry.Description ?? "",
        Category = entry.Category ?? "",
        Support = entry.Support ?? "",
        ManagedDownload = entry.ManagedDownload,
        Icon = entry.Icon,
        Version = entry.Version,
        WireVersion = entry.WireVersion,
        Origin = Name(entry.Origin),
        Status = Name(entry.Status),
        Reason = entry.Reason ?? "",
        AgentRouting = entry.AgentRouting is null ? "" : PluginJson.Serialize(entry.AgentRouting),
        DependsOn = entry.DependsOn.ToList(),
        Permissions = entry.Permissions.ToList(),
        Ungranted = entry.Ungranted.ToList(),
        SideTools = entry.Contributes.SideTools.Select(tool => new PluginSideToolMessage
        {
            Tool = tool.Tool,
            Label = tool.Label,
            Icon = tool.Icon,
            DefaultSide = Name(tool.DefaultSide),
            RequiresGit = tool.RequiresGit
        }).ToList(),
        FileViewers = entry.Contributes.FileViewers.Select(viewer => new PluginFileViewerMessage
        {
            Extensions = viewer.Extensions.ToList(),
            Names = viewer.Names.ToList(),
            Read = Name(viewer.Read)
        }).ToList(),
        Channels = entry.Channels.Select(channel => new PluginChannelMessage
        {
            Name = channel.Key,
            Kind = Name(channel.Value.Kind),
            Snapshot = channel.Value.Snapshot ?? "",
            Key = channel.Value.Key.ToList()
        }).ToList(),
        Assets = entry.Assets ?? ""
    }).ToList();
}