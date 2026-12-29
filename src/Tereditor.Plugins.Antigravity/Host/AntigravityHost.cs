using System.Collections.Concurrent;
using System.Text.Json.Serialization.Metadata;

using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Antigravity.Host;

/// <summary>
/// The Antigravity child's host half: registers its profile with ACP when it activates and withdraws it when it stops, so switching it off
/// takes its instructions and pane sections away at once, and answers ACP's asks about the agent's files. ACP is its dependency, so it
/// activates after ACP and stops before it. It also runs the <c>agy</c> CLI's terminal sessions (<see cref="AntigravityTerminals"/>).
/// </summary>
public sealed class AntigravityHost : PluginHostModule
{
    public override IJsonTypeInfoResolver Json => AntigravityHostJson.Default;

    private readonly string? userHome;

    /// <summary>The user's home folder, read when the plugin starts; a check sets its own.</summary>
    internal string UserHome { get => userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); init => userHome = value; }

    public override PluginContract Contract => AntigravityContract.Contract;

    public override async ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context)
    {
        var home = UserHome;
        var acp = context.Dependency(AcpContract.Contract);
        // The files each workspace's last answer listed, by workspace id and root (the host asks by root): they open in the editor even outside
        // the workspace. Credentials are never listed.
        var listed = new ConcurrentDictionary<string, IReadOnlyList<string>>();
        context.ExternalFiles(workspaceId => listed.GetValueOrDefault(workspaceId, []));
        // The folders AntigravityCapabilities.Skills lists. A home set only in the agent's own ACP entry is not known here.
        context.AgentSkillFolders(root =>
        {
            var place = AntigravityPlace.HomeOf(Environment.GetEnvironmentVariable(AntigravityProfile.HomeVariable), home);
            AgentSkillFolder At(string scope, bool own, params string[] path) => new(AntigravityManifest.Id, AntigravityManifest.Name, scope, Path.Combine(path)) { Own = own };
            return
            [
                At(AgentSkillFolder.User, true, place, "config", "skills"), At(AgentSkillFolder.User, false, place, "antigravity-cli", "skills"),
                .. root.Length > 0 ? [At(AgentSkillFolder.Project, true, root, ".agents", "skills"), At(AgentSkillFolder.Project, false, root, ".gemini", "skills")] : Array.Empty<AgentSkillFolder>()
            ];
        });
        // ACP publishes on its own thread: hop off it before reading any file.
        acp.Subscribe(AcpContract.ChildAsk, ask =>
        {
            if (ask.PluginId != AntigravityManifest.Id) return;
            _ = Task.Run(async () =>
            {
                AcpChildAnswer answer;
                try { answer = ask.UsageOutput is { } usage ? new(ask.QueryId) { Usage = AntigravityUsage.Read(usage) } : Answer(ask, home); }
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
        var terminals = new AntigravityTerminals(context, home);
        // One registration at a time, each with the newest probe: ACP keeps the last one it got.
        var turn = new SemaphoreSlim(1, 1);
        var stopped = false;
        AntigravityStatus? latest = null;
        async Task RegisterAsync()
        {
            await turn.WaitAsync();
            try { if (!stopped) await acp.RequestAsync(AcpContract.ChildRegister, AntigravityProfile.With(latest, context.Settings<AntigravitySettings>().Mcp)); }
            catch (PluginCallException error) { context.Log.Debug("ACP did not take the profile: " + error.Message); }
            finally { turn.Release(); }
        }
        terminals.Probed += status => { latest = status; _ = Task.Run(RegisterAsync); };
        context.OnSettings<AntigravitySettings>(_ => Task.Run(async () =>
        {
            latest = await terminals.ProbeAsync();
            await RegisterAsync();
        }));
        await acp.RequestAsync(AcpContract.ChildRegister, AntigravityProfile.Profile);
        // The version check runs a program: it must not hold up the plugin's start.
        _ = Task.Run(terminals.ProbeAsync);
        return async () =>
        {
            terminals.Dispose();
            await turn.WaitAsync();
            stopped = true;
            turn.Release();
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
        var items = AntigravityCapabilities.Read(place, trust);
        return new(ask.QueryId)
        {
            Files = files,
            Items = items,
            Values = [.. AntigravitySettingsFile.Read(place, trust), .. AntigravityAccount.Read(place, ask.SetVariables)],
            Offers = offers,
            Notes = AntigravityGaps.Notes(items.Any(item => item.Kind == "hook" && item.Mark == "needs trust"))
        };
    }
}