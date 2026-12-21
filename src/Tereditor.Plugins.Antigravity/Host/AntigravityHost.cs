using System.Collections.Concurrent;

using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Antigravity.Host;

/// <summary>
/// The Antigravity child's host half: registers its profile with ACP when it activates and withdraws it when it stops, so switching it off
/// takes its instructions and pane sections away at once, and answers ACP's asks about the agent's files. ACP is its dependency, so it
/// activates after ACP and stops before it.
/// </summary>
public sealed class AntigravityHost : PluginHostModule
{
    /// <summary>The user's home folder; a check sets its own.</summary>
    internal string UserHome { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public override PluginContract Contract => AntigravityManifest.Contract;

    public override async ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context)
    {
        var acp = context.Dependency(AcpContract.Contract);
        // The files each workspace's last answer listed, by workspace id and root (the host asks by root): they open in the editor even outside
        // the workspace. Credentials are never listed.
        var listed = new ConcurrentDictionary<string, IReadOnlyList<string>>();
        context.ExternalFiles(workspaceId => listed.GetValueOrDefault(workspaceId, []));
        // ACP publishes on its own thread: hop off it before reading any file.
        acp.Subscribe(AcpContract.ChildAsk, ask =>
        {
            if (ask.PluginId != AntigravityManifest.Id) return;
            _ = Task.Run(async () =>
            {
                AcpChildAnswer answer;
                try { answer = ask.UsageOutput is { } usage ? new(ask.QueryId) { Usage = AntigravityUsage.Read(usage, DateTimeOffset.Now) } : Answer(ask, UserHome); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    context.Log.Warn("could not read Antigravity's files: " + error.Message);
                    answer = new(ask.QueryId) { Notes = [new("context", "Antigravity's files could not be read: " + error.Message)] };
                }
                // A usage answer lists no files: the files the last read listed stay open-able.
                if (ask.UsageOutput is null)
                {
                    IReadOnlyList<string> paths = [.. answer.Files.Select(file => file.Path).Concat(answer.Items.Select(item => item.Path))
                        .Concat(answer.Values.Where(value => value.Open && value.Path.Length > 0).Select(value => value.Path)).Distinct()];
                    listed[ask.WorkspaceId] = paths;
                    if (ask.WorkspaceRoot.Length > 0) listed[ask.WorkspaceRoot] = paths;
                }
                try { await acp.RequestAsync(AcpContract.ChildAnswer, answer); }
                catch (PluginCallException error) { context.Log.Debug("ACP did not take the answer: " + error.Message); }
            });
        });
        await acp.RequestAsync(AcpContract.ChildRegister, AntigravityProfile.Profile);
        return async () =>
        {
            try { await acp.RequestAsync(AcpContract.ChildWithdraw, new AcpChildWithdraw(AntigravityManifest.Id)); }
            catch (PluginCallException) { }
        };
    }

    /// <summary>What the child says about the agent in one folder: files, offers and the gaps. Reads the disk; call it off the UI and publish threads.</summary>
    internal static AcpChildAnswer Answer(AcpChildAsk ask, string userHome)
    {
        var place = AntigravityPlace.From(ask, userHome);
        var (files, offers) = AntigravityFiles.Context(place);
        var trust = AntigravityTrust.Of(place);
        return new(ask.QueryId)
        {
            Files = files,
            Items = AntigravityCapabilities.Read(place, trust),
            Values = [.. AntigravitySettings.Read(place, trust), .. AntigravityAccount.Read(place, ask.SetVariables)],
            Offers = offers,
            Notes = AntigravityGaps.All
        };
    }
}