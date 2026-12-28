using System.Text.Json.Serialization.Metadata;

using Tereditor.Plugins.Agent.Host;
using Tereditor.Plugins.Agent.Host.Skills;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Pi.Host;

/// <summary>The Pi plugin's host half: the version probe and the chat sessions over <c>pi --mode rpc</c>.</summary>
public sealed class PiHost : PluginHostModule
{
    public override PluginContract Contract => PiContract.Contract;

    public override IJsonTypeInfoResolver Json => PiHostJson.Default;

    /// <summary>The status of the Pi the settings choose, with the state of the pinned download added.</summary>
    internal static async Task<PiStatus> ReadStatusAsync(PiSettings settings, PiManaged managed, IReadOnlyList<AgentLaunchContribution>? contributions = null) =>
        settings.Source == PiSources.Managed && PiLinks.InTab is null
            ? await Task.Run(() => managed.Status(PiSources.Managed))
            : managed.Status(PiSources.System, await ReadStatusAsync(settings.Command));

    internal static async Task<PiStatus> ReadStatusAsync(string command)
    {
        if (PiLinks.InTab is not null) return new PiStatus(true, "in this tab") { Version = PiLinks.InTabVersion is { } version ? await version() : null };
        var executable = command.Trim() is { Length: > 0 } trimmed ? trimmed : "pi";
        var probe = await AgentVersion.ProbeAsync(executable, "Pi");
        return new PiStatus(probe.Installed, executable) { Version = probe.Version, Detail = probe.Detail };
    }

    private static string HomeDirectory() => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    // The Settings › Pi pane's read: the files, the settings, and the open chat's commands.
    private static async ValueTask<PiConfigSnapshot> ConfigAsync(IPluginHostContext context, PiChatHost chats, string workspaceId, CancellationToken cancellationToken)
    {
        var cwd = (await context.WorkspaceAsync(workspaceId, cancellationToken))?.Path ?? workspaceId;
        var header = chats.HeaderOf(workspaceId);
        var agent = PiConfigReader.AgentDir(PiChatHost.ContributedEnvironment(context), Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR"), HomeDirectory());
        var commands = header?.Commands.Select(command => new PiConfigCommand(command.Name, command.Source ?? "", command.Description ?? "")).ToArray() ?? [];
        var snapshot = await Task.Run(() => PiConfigReader.Read(new PiConfigRoots(agent, HomeDirectory(), cwd), commands, header is not null), cancellationToken);
        // A running chat carries tereditor's own server through a per-run extension; show it beside the files' servers.
        if (header is not null && PiLinks.InTab is null)
            snapshot = snapshot with { Items = [.. snapshot.Items, new PiConfigItem(PiConfigKinds.Mcp, PiScopes.Tereditor, PiMcpExtension.ServerName, Path.Combine(PiMcpExtension.DefaultDirectory(), "tereditor-mcp.mjs"), true, "Added by tereditor for this chat only; nothing is written to mcp.json.")] };
        return snapshot with { Provider = AgentLaunchComposition.ProviderName(context.AgentLaunchContributions(PiManifest.Id)) ?? "Pi's own provider (built in)" };
    }

    // `pi install` or `pi remove`, started the way a chat starts Pi: the chosen Pi, the managed copy on Bun, or a model source's wrapper.
    // One change runs at a time and Cancel stops it. A removal takes only a package a settings file of the workspace lists now.
    private static async Task<PiPackageResult> PackageAsync(IPluginHostContext context, PiManaged managed, AgentChanges changes, string verb, PiPackageParams request, CancellationToken cancellationToken)
    {
        if (!PiPackages.ValidSource(request.Source)) return new(false, "This source cannot be passed to Pi. Type one package source, such as npm:@scope/package, without blanks or a leading dash.");
        if (PiLinks.InTab is not null) return new(false, "Packages can be changed only from a Pi that runs on this computer.");
        var settings = context.Settings<PiSettings>();
        var cwd = (await context.WorkspaceAsync(request.WorkspaceId, cancellationToken))?.Path ?? request.WorkspaceId;
        if (verb == "remove")
        {
            var agent = PiConfigReader.AgentDir(PiChatHost.ContributedEnvironment(context), Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR"), HomeDirectory());
            var listed = await Task.Run(() => PiConfigReader.Read(new PiConfigRoots(agent, HomeDirectory(), cwd), [], false), cancellationToken);
            var scope = request.Local ? PiScopes.Project : PiScopes.User;
            if (!listed.Items.Any(item => item.Kind == PiConfigKinds.Package && item.Scope == scope && item.Name == request.Source))
                return new(false, "That package is not in the list any more.");
        }
        return await changes.RunAsync(async cancel =>
        {
            var command = settings.Command.Trim() is { Length: > 0 } own ? own : "pi";
            var all = context.AgentLaunchContributions(PiManifest.Id);
            var pinned = settings.Source == PiSources.Managed;
            var contributions = pinned || Path.GetFileNameWithoutExtension(command) == "pi" ? all : [];
            var replacing = contributions.FirstOrDefault(contribution => contribution.ReplacesExecutable && contribution.Wrapper.Count > 0)?.Wrapper ?? [];
            var spawn = new PiSpawn(command, cwd)
            {
                Wrapper = replacing,
                Blocked = AgentLaunchComposition.Blocked(contributions) ?? (pinned ? PiChatHost.ManagedBlock(contributions) : null),
                Environment = PiChatHost.ContributedEnvironment(context)
            };
            if (pinned)
            {
                try { spawn = await managed.PrepareAsync(spawn, context.TrackRuntimeProcess, cancel); }
                catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    return new(false, managed.LastError is { Length: > 0 } failure ? failure : error.Message);
                }
            }
            return await PiPackages.RunAsync(spawn, PiPackages.Arguments(verb, request.Source, request.Local), cancel);
        }, busy => new PiPackageResult(false, busy), canceled => new PiPackageResult(false, canceled), cancellationToken);
    }

    public override ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context)
    {
        // A launch uses Bun only when it is already there; only the Download button may fetch Pi, and with it Bun.
        async Task<RuntimeResolution> FindBunAsync(string workspace, CancellationToken token)
        {
            var present = (await context.RuntimeStatusAsync(token)).Any(status => status.Kind == RuntimeKind.Bun && status.Source is not null);
            return present ? await context.ResolveRuntimeAsync(RuntimeKind.Bun, workspace, token) : RuntimeResolution.Unavailable(RuntimeKind.Bun, PiManaged.NoBun);
        }
        var managed = new PiManaged(PiManaged.DefaultRoot(), (workspace, token) => ManagedDownloads.ResolveBunAsync(context, workspace, token), FindBunAsync);
        var chats = new PiChatHost(context, managed: managed);
        var extensions = PiMcpExtension.DefaultDirectory();
        async Task<PiStatus> StatusAsync()
        {
            var settings = context.Settings<PiSettings>();
            var status = (await ReadStatusAsync(settings, managed, context.AgentLaunchContributions(PiManifest.Id))) with { Models = chats.ReportedModels() };
            return await PiTerminals.WithTerminalAsync(status, settings, managed, FindBunAsync, extensions, message => context.Log.Warn(message));
        }
        var terminals = PiTerminals.Register(context, managed, extensions);
        AgentToolsReader.Serve(context);
        // Pi also reads the Agent Skills folders, and warns when it finds one skill twice.
        context.AgentSkillFolders(root =>
        [
            new(PiManifest.Id, "Pi", AgentSkillFolder.User, Path.Combine(PiConfigReader.AgentDir(PiChatHost.ContributedEnvironment(context), Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR"), HomeDirectory()), "skills")),
            new(PiManifest.Id, "Pi", AgentSkillFolder.User, Path.Combine(HomeDirectory(), ".agents", "skills")) { Own = false },
            .. root.Length > 0
                ? [new AgentSkillFolder(PiManifest.Id, "Pi", AgentSkillFolder.Project, Path.Combine(root, ".pi", "skills")), new AgentSkillFolder(PiManifest.Id, "Pi", AgentSkillFolder.Project, Path.Combine(root, ".agents", "skills")) { Own = false }]
                : Array.Empty<AgentSkillFolder>()
        ]);
        var skills = AgentSkillInstaller.Serve(context);
        context.Method(PiContract.Status, async (_, _, _) => await Task.Run(() => StatusAsync()));
        context.Method(PiContract.Config, (request, _, token) => ConfigAsync(context, chats, request.WorkspaceId, token));
        var changes = new AgentChanges();
        context.Method(PiContract.PackageInstall, async (request, _, token) => await Task.Run(() => PackageAsync(context, managed, changes, "install", request, token), token));
        context.Method(PiContract.PackageRemove, async (request, _, token) => await Task.Run(() => PackageAsync(context, managed, changes, "remove", request, token), token));
        context.Method(PiContract.CancelPackageChange, (_, _, _) =>
        {
            changes.Cancel();
            return ValueTask.FromResult(new PiNoParams());
        });
        ManagedDownloads.Register(context, managed, PiContract.Install, PiContract.CancelInstall, PiContract.Remove, token => Task.Run(StatusAsync, token));
        chats.Register();
        return ValueTask.FromResult<PluginDisposer?>(() =>
        {
            terminals.Dispose();
            skills.Dispose();
            return new ValueTask(chats.DisposeAsync());
        });
    }
}