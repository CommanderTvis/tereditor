using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Agent.Host;

/// <summary>The host methods behind an agent's Download, Cancel and Remove buttons.</summary>
internal static class ManagedDownloads
{
    /// <summary>
    /// Bun for a pinned agent's download, which the user asked for with a click on Download: a Bun that is there, else the pinned copy from Runtimes,
    /// downloaded now without asking again. It never raises the consent card, which sits outside Settings where it cannot be clicked.
    /// A failure comes back as an unavailable answer with a sentence.
    /// </summary>
    public static async Task<RuntimeResolution> ResolveBunAsync(IPluginHostContext context, string workspace, CancellationToken token)
    {
        try
        {
            var present = (await context.RuntimeStatusAsync(token)).Any(status => status.Kind == RuntimeKind.Bun && status.Source is not null);
            if (!present) await context.DownloadRuntimeAsync(RuntimeKind.Bun, token);
        }
        catch (Exception error) when (error is IOException or HttpRequestException or InvalidDataException or UnauthorizedAccessException)
        {
            return RuntimeResolution.Unavailable(RuntimeKind.Bun, "Bun could not be downloaded: " + error.Message);
        }
        return await context.ResolveRuntimeAsync(RuntimeKind.Bun, workspace, token);
    }

    /// <summary>
    /// Serves the three requests, each answering with <paramref name="status"/>, and deletes the download when the user turns the plugin off.
    /// <paramref name="install"/> is the only request that downloads; <paramref name="installed"/> runs after it, whether it worked or not.
    /// </summary>
    public static void Register<TParams, TStatus>(IPluginHostContext context, ManagedBunPackage managed, PluginMethod<TParams, TStatus> install,
        PluginMethod<TParams, TStatus> cancel, PluginMethod<TParams, TStatus> remove, Func<CancellationToken, Task<TStatus>> status, Action? installed = null)
    {
        context.Method(install, async (_, _, token) =>
        {
            try { await managed.EnsureAsync("", token); }
            catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or OperationCanceledException) { context.Log.Debug(managed.Name.ToLowerInvariant() + " download: " + error.Message); }
            if (installed is not null) await Task.Run(installed, CancellationToken.None);
            return await status(CancellationToken.None);
        });
        context.Method(cancel, async (_, _, token) =>
        {
            managed.Cancel();
            return await status(token);
        });
        context.Method(remove, async (_, _, token) =>
        {
            await Task.Run(managed.Remove, token);
            return await status(token);
        });
        // Turning the plugin off deletes what it downloaded.
        context.OnUserDisabled(() =>
        {
            managed.Remove();
            return ValueTask.CompletedTask;
        });
    }
}