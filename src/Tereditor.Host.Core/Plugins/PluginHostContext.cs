using System.Text.Json;

using Tereditor.Host.Core.Language;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Host.Core.Plugins;

/// <summary>
/// One activation's view of the host. Every mutating member compares the registry's current activation with
/// the one this context was built for before it writes, so a context kept past its dispose is a dead handle:
/// a late publish reaches nobody and a late registration lands in no table.
/// </summary>
internal sealed partial class PluginHostContext(PluginRuntime runtime, PluginEntry entry, PluginContract contract, ActivationTables tables) : IPluginHostContext
{
    private sealed class Logger(PluginRuntime runtime, string id) : IPluginLogger
    {
        public void Debug(string message, IReadOnlyDictionary<string, string>? fields = null) => runtime.Log(id, "debug", message, fields);
        public void Info(string message, IReadOnlyDictionary<string, string>? fields = null) => runtime.Log(id, "info", message, fields);
        public void Warn(string message, IReadOnlyDictionary<string, string>? fields = null) => runtime.Log(id, "warn", message, fields);
        public void Error(string message, IReadOnlyDictionary<string, string>? fields = null) => runtime.Log(id, "error", message, fields);
    }

    private sealed class DependencyHandle(PluginRuntime runtime, PluginHostContext owner, string id) : IPluginDependencyHandle
    {
        public async ValueTask<TResult> RequestAsync<TParams, TResult>(PluginMethod<TParams, TResult> method, TParams parameters, CancellationToken cancellationToken = default) =>
            PluginJson.Convert<TResult>(await runtime.DispatchAsync(new(id, method.Name, parameters, "plugin:" + owner.Id), cancellationToken));

        public IDisposable Subscribe<TPayload>(PluginChannel<TPayload> channel, Action<TPayload> handler)
        {
            var subscription = runtime.SubscribeLocal(id, channel.Name, payload => handler(PluginJson.Convert<TPayload>(payload)));
            owner.Register(table => table.Resources = table.Resources.Add(subscription));
            return subscription;
        }
    }

    public string Id => entry.Id;

    public IPluginLogger Log { get; } = new Logger(runtime, entry.Id);

    public string? AssetsDirectory => runtime.AssetsDirectory(entry);

    private bool Live => runtime.IsLive(entry, tables);

    // Registration happens under the activation's own lock, after the liveness check, so a table the
    // runtime has already torn down never gains an entry.
    private bool Register(Action<ActivationTables> change)
    {
        lock (tables.Registration)
        {
            if (!Live) return false;
            change(tables);
            return true;
        }
    }

    public void Method<TParams, TResult>(PluginMethod<TParams, TResult> method, Func<TParams, PluginCall, CancellationToken, ValueTask<TResult>> handler)
    {
        if (!Live) return;
        if (contract.Methods.All(declared => declared.Name != method.Name))
            throw new InvalidOperationException($"plugin {Id} registers method \"{method.Name}\", which its contract does not declare");
        Register(table => table.Methods = table.Methods.SetItem(method.Name,
            async (parameters, call, cancellationToken) => await handler(PluginJson.Convert<TParams>(parameters), call, cancellationToken)));
    }

    public void Publish<TPayload>(PluginChannel<TPayload> channel, TPayload payload, PluginCall? target = null)
    {
        if (!Live) return;
        runtime.Publish(Id, channel.Name, payload, target);
    }

    public void Route(Func<PluginHttpRequest, CancellationToken, ValueTask<PluginHttpResponse>> handler) => Register(table => table.Route = handler);

    public string PublicBaseUrl() => runtime.Seams.PublicBaseUrl().TrimEnd('/') + PluginIdentity.Route(Id);

    public void ExternalFiles(Func<string, IReadOnlyList<string>> provider) => Register(table => table.ExternalFiles = table.ExternalFiles.Add(provider));

    public void ReadOnlyExternalFiles(Func<string, IReadOnlyList<string>> provider) => Register(table => table.ReadOnlyExternalFiles = table.ReadOnlyExternalFiles.Add(provider));

    public void Tool(PluginToolDefinition definition)
    {
        if (!Live) return;
        // Throws for a parameters type no JSON context covers, which fails the activation instead of the first call.
        PluginJson.TypeInfo(definition.ParametersType);
        if (runtime.ToolClash(definition.Name, tables) is { } owner)
        {
            runtime.Log(Id, "warn", $"tool {definition.Name} was refused: the name is already registered by {owner}", null);
            return;
        }
        Register(table => table.Tools = table.Tools.Add(definition));
    }

    public void TerminalEnvironment(Func<TerminalRef, IReadOnlyDictionary<string, string>> contributor) =>
        Register(table => table.Environment = table.Environment.Add(contributor));

    public void WorkspaceEnvironment(IWorkspaceEnvironmentPolicy policy) => Register(table => table.EnvironmentPolicy ??= policy);

    public void WorkspaceEnvironmentStep(string id, Func<IWorkspaceEnvironmentEdit, CancellationToken, ValueTask> step) =>
        Register(table =>
        {
            if (table.EnvironmentProviders.Count > 0) runtime.Log(Id, "warn", $"environment step {id} was ignored: the plugin already registered one", null);
            else table.EnvironmentProviders = table.EnvironmentProviders.Add(new(Id, id, step));
        });

    public void OnWorkspaceEnvironment(Action<string, IReadOnlyList<WorkspaceEnvironmentFact>> handler) =>
        Register(table => table.EnvironmentObservers = table.EnvironmentObservers.Add(handler));

    public void AgentLaunch(Func<string, AgentLaunchContribution?> contributor) => Register(table => table.LaunchContributors = table.LaunchContributors.Add(contributor));

    public IReadOnlyList<AgentLaunchContribution> AgentLaunchContributions(string agentId) => runtime.LaunchContributions(agentId);

    public string TerminalToken(TerminalRef terminal) => TerminalSeams.Token(terminal);

    public ValueTask<IReadOnlyDictionary<string, string>> ShellEnvironmentAsync(TerminalRef terminal, CancellationToken cancellationToken = default) =>
        runtime.ShellEnvironmentAsync(terminal, cancellationToken);

    public TerminalRef? TerminalForToken(string token) => TerminalSeams.ForToken(token);

    public TerminalAgentRecord? AgentRecord(TerminalRef terminal) => runtime.AgentRecord(terminal);

    public string? TerminalTitle(TerminalRef terminal) =>
        runtime.Seams.State.Current.TerminalTitles.FirstOrDefault(title => title.Terminal == terminal)?.Title is { Length: > 0 } text ? text : null;

    public void SetAgentRecord(TerminalRef terminal, TerminalAgentRecord? record) => runtime.SetAgentRecord(terminal, record);

    public void AgentSessions(Func<IReadOnlyList<AgentSession>> source) => Register(table => table.AgentSessionSources = table.AgentSessionSources.Add(source));

    public IReadOnlyList<AgentSession> ListAgentSessions() => runtime.AgentSessions();

    public void AgentSkillFolders(Func<string, IReadOnlyList<AgentSkillFolder>> source) => Register(table => table.AgentSkillFolderSources = table.AgentSkillFolderSources.Add(source));

    public IReadOnlyList<AgentSkillFolder> ListAgentSkillFolders(string workspaceRoot) => runtime.AgentSkillFolders(workspaceRoot);

    public void OnTerminal(Action<TerminalEvent> handler) => Register(table => table.TerminalObservers = table.TerminalObservers.Add(handler));

    public IReadOnlyList<TerminalProcess> Terminals() => runtime.Seams.Terminals?.List() ?? [];

    public string? WorkspaceForProcess(int pid) => runtime.Seams.Terminals?.WorkspaceForProcess(pid);

    public void RevivePrefill(Func<TerminalRef, TerminalAgentRecord, RevivePrefill?> hook) => Register(table => table.ReviveHooks = table.ReviveHooks.Add(hook));

    public void WriteTerminal(TerminalRef terminal, string data) => runtime.Seams.Terminals?.Write(terminal, data);

    public ValueTask StartTerminalAsync(TerminalRef terminal, string program, CancellationToken cancellationToken = default) =>
        TerminalSeams.StartProgramAsync(terminal, program, cancellationToken);

    public ValueTask CloseTerminalAsync(TerminalRef terminal, CancellationToken cancellationToken = default) =>
        TerminalSeams.CloseTerminalAsync(terminal, cancellationToken);

    public IProcessHost? Processes => processHost ??= new ProcessHostSeam(runtime.Seams.State);

    private IProcessHost? processHost;

    public IReadOnlyList<HostProject> Projects() => runtime.Projects();

    public ValueTask<IReadOnlyList<HostWorkspace>> WorkspacesAsync(string? projectId = null, CancellationToken cancellationToken = default) =>
        runtime.WorkspacesAsync(projectId, cancellationToken);

    public ValueTask<HostWorkspace?> WorkspaceAsync(string id, CancellationToken cancellationToken = default) => runtime.WorkspaceAsync(id, cancellationToken);

    public async ValueTask WatchWorkspaceAsync(string id, CancellationToken cancellationToken = default)
    {
        if (!Live) return;
        var requestedState = runtime.Seams.State.Current;
        var workspace = await runtime.WorkspaceAsync(id, cancellationToken) ?? throw new ArgumentException($"There is no workspace {id}.", nameof(id));
        cancellationToken.ThrowIfCancellationRequested();
        // Admission and teardown use the same lock: repeated reads and concurrent callers own one lease.
        Register(table =>
        {
            var current = runtime.Seams.State.Current;
            if (!current.Projects.Contains(workspace.ProjectId) ||
                requestedState.Workspaces.Any(candidate => candidate.Path == id) && !current.Workspaces.Any(candidate => candidate.Path == id)) return;
            if (table.WorkspaceWatches.ContainsKey(id)) return;
            var watch = new WorkspaceFileWatcher(workspace.Path, $"plugin:{Id}:activation:{tables.Id}", batch =>
            {
                if (!Live) return;
                foreach (var observer in tables.FileObservers) runtime.Guard(Id, () => observer(batch));
            });
            table.WorkspaceWatches.Add(id, (workspace.ProjectId, watch));
        });
    }

    public void OnWorkspace(Action<WorkspaceEvent> handler) => Register(table => table.WorkspaceObservers = table.WorkspaceObservers.Add(handler));

    public void OnFilesChanged(Action<WorkspaceFilesChanged> handler) => Register(table => table.FileObservers = table.FileObservers.Add(handler));

    public T Settings<T>() where T : class => runtime.Settings<T>(Id);

    public void OnSettings<T>(Action<T> handler) where T : class =>
        Register(table => table.SettingsObservers = table.SettingsObservers.Add(value => handler(PluginRuntime.SettingsOf<T>(value))));

    public T ReadState<T>(string name, T fallback)
    {
        var type = PluginJson.TypeInfo<T>();
        if (StatePath(name) is not { } path) return fallback;
        try { return JsonSerializer.Deserialize(File.ReadAllText(path), type) ?? fallback; }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return fallback; }
    }

    public void WriteState<T>(string name, T value)
    {
        if (!Live && !tables.Stopping) return;
        var path = StatePath(name) ?? throw new InvalidOperationException("This host keeps no state directory.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temporary, PluginJson.SerializeToUtf8Bytes(value));
        File.Move(temporary, path, overwrite: true);
    }

    public string? StateDirectory => runtime.Seams.StateDirectory is { } directory ? Path.Combine(directory, "plugin-state", Id, "files") : null;

    public void ToolGuidance(string text) => Register(table => table.Prompts = table.Prompts.Add(new PromptContribution { Id = "tool-guidance-" + table.Prompts.Count, Text = PluginRuntime.CheckPromptText(text) }));

    public void Prompt(PromptContribution contribution)
    {
        PluginRuntime.CheckPrompt(contribution);
        lock (tables.Registration)
        {
            if (tables.Prompts.Any(existing => existing.Id == contribution.Id))
                throw new ArgumentException($"plugin {Id} registers prompt contribution \"{contribution.Id}\" twice", nameof(contribution));
        }
        Register(table => table.Prompts = table.Prompts.Add(contribution));
    }

    public void LanguageServer(LanguageServerSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (spec.Id.Length is 0 or > 64 || !spec.Id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))
            throw new ArgumentException($"plugin {Id} provides a language server with the malformed id \"{spec.Id}\"", nameof(spec));
        if (spec.Extensions.Any(extension => extension.Length < 2 || extension[0] != '.'))
            throw new ArgumentException($"language server {spec.Id} lists an extension without a leading dot", nameof(spec));
        if (runtime.ActiveLanguageServerSpecs().Any(existing => existing.Id == spec.Id))
            throw new ArgumentException($"language server {spec.Id} is already provided by another plugin", nameof(spec));
        Register(table => table.LanguageServers = table.LanguageServers.Add(spec));
    }

    public IReadOnlyList<string> PromptTexts(string agent, PromptPlacement placement) => runtime.PromptTexts(agent, placement);

    public IReadOnlyList<string> PromptTexts(string agent, PromptPlacement placement, string workspace) => runtime.PromptTexts(agent, placement, workspace);

    public IReadOnlyList<string> ToolGuidanceSections() => runtime.ToolGuidanceSections();

    public ValueTask<InstructionSectionList> InstructionSectionsAsync(string agent, string workspace, CancellationToken cancellationToken = default) =>
        new(Task.Run(() => runtime.InstructionSections(agent, workspace), cancellationToken));

    public ValueTask<InstructionSectionList> SetInstructionSectionAsync(string agent, string workspace, string id, bool enabled, CancellationToken cancellationToken = default) =>
        new(Task.Run(() =>
        {
            runtime.Seams.State.SetInstructionSection(workspace, id, enabled);
            return runtime.InstructionSections(agent, workspace);
        }, cancellationToken));

    public void OnInstructionSectionsChanged(Action<string> handler)
    {
        var state = runtime.Seams.State;
        void Changed(string root) { if (Live) runtime.Guard(Id, () => handler(root)); }
        Register(table =>
        {
            state.InstructionsChanged += Changed;
            table.Resources = table.Resources.Add(new Unsubscribe(() => state.InstructionsChanged -= Changed));
        });
    }

    private sealed class Unsubscribe(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    public void RepoHost(RepoHostProvider provider) => Register(table => table.RepoHost ??= provider);

    public void OnBranchStatus(Action<BranchStatusEvent> handler) => Register(table => table.BranchStatusObservers = table.BranchStatusObservers.Add(handler));

    public async ValueTask<RepoHostToolResult> RunToolAsync(string tool, string directory, IReadOnlyList<string> args, TimeSpan timeout,
        IReadOnlyDictionary<string, string?>? environment = null, CancellationToken cancellationToken = default)
    {
        var result = await ChildProcess.RunAsync(tool, directory, args, timeout, cancellationToken, environment);
        return new(result.ExitCode, result.Output, result.Error);
    }

    public async ValueTask<IReadOnlyList<CommitChecks>> CommitChecksAsync(string directory, IReadOnlyList<string> shas, CancellationToken cancellationToken = default)
    {
        if (shas.Count == 0) return [];
        var listed = await GitAsync(directory, GitRemotes.ListArguments, cancellationToken: cancellationToken);
        if (!listed.Ok) return [];
        // The checked out branch's forge answers first; a commit it knows nothing about may have run on another one.
        var head = await GitAsync(directory, ["symbolic-ref", "--short", "-q", "HEAD"], cancellationToken: cancellationToken);
        var branch = head.Ok ? head.Out.Trim() : "";
        var tracked = branch.Length > 0 && GitRefs.IsSafe(branch) ? await GitRemotes.TrackedAsync(directory, branch, cancellationToken) : "";
        var remotes = GitRemotes.Parse(listed.Out);
        bool Served(string url) => runtime.RepoHostFor(url) is not null;
        var first = GitRemotes.Choose(remotes, tracked, Served);
        var addresses = remotes.OrderBy(remote => remote == first ? 0 : remote.Name == "origin" ? 1 : 2).ThenBy(remote => remote.Name, StringComparer.Ordinal)
            .SelectMany(remote => remote.Urls.Where(Served).Select(url => (Remote: remote.Name, Url: url))).DistinctBy(at => at.Url).Take(4);
        var found = new List<CommitChecks>();
        IReadOnlyList<string> missing = shas;
        foreach (var (remote, url) in addresses)
        {
            if (missing.Count == 0) break;
            if (runtime.RepoHostFor(url) is not { } route) continue;
            try { found.AddRange(await route.Provider.CommitChecksAsync(new(directory, url, "", "") { Remote = remote }, missing, cancellationToken)); }
            catch (Exception error) when (error is not OperationCanceledException) { Log.Warn("commit checks failed: " + error.Message); }
            missing = [.. missing.Where(sha => found.All(checks => checks.Sha != sha))];
        }
        return found;
    }

    public async ValueTask<IReadOnlyList<RepoHostRemote>> RepoHostRemotesAsync(string directory, CancellationToken cancellationToken = default)
    {
        var listed = await GitAsync(directory, GitRemotes.ListArguments, cancellationToken: cancellationToken);
        if (!listed.Ok)
        {
            // Outside a repository there are no remotes. Inside one, a git that failed is not an empty answer. Its text may hold an address with a password, so it is not repeated.
            if (GitMetadata.Find(Path.GetFullPath(directory)).GitDirectory is null) return [];
            throw new IOException(listed.Failure is null ? "Git could not list the project's remotes." : "Git did not answer when asked for the project's remotes.");
        }
        return Routed(GitRemotes.Parse(listed.Out));
    }

    private List<RepoHostRemote> Routed(IReadOnlyList<GitRemote> parsed)
    {
        var remotes = new List<RepoHostRemote>();
        foreach (var remote in parsed)
        {
            // One remote can lead to several forges (more than one URL, a pushurl): one entry for each, in the order git uses them.
            var owners = remote.Urls.Select(url => (Url: url, Owner: runtime.RepoHostFor(url)?.PluginId ?? "")).Where(at => at.Owner.Length > 0).DistinctBy(at => at.Owner).ToArray();
            if (owners.Length == 0) { if (remote.Urls.Count > 0) remotes.Add(new(remote.Name, remote.Urls[0], "")); continue; }
            foreach (var (url, owner) in owners) remotes.Add(new(remote.Name, url, owner) { PushOnly = url != remote.Fetch });
        }
        return remotes;
    }

    public async ValueTask<IReadOnlyList<RepoHostRemote>> RepoHostSubmoduleRemotesAsync(string directory, CancellationToken cancellationToken = default)
    {
        var read = await SubmoduleRemotes.ReadAsync(directory, async (folder, token) => await GitAsync(folder, GitRemotes.ListArguments, cancellationToken: token) is { Ok: true } listed ? listed.Out : null, cancellationToken);
        // Which forge owns an address can change at any time (a sign-in), so only git's answer is remembered, never the routing.
        return [.. read.SelectMany(submodule => Routed(submodule.Remotes).Where(remote => RepoHostRemoteId.Parse(RepoHostRemoteId.Format(submodule.Path, remote.Name)) is not null)
            .Select(remote => remote with { Submodule = submodule.Path, Directory = submodule.Folder }))];
    }

    public async ValueTask<RepoHostFolder> RepoHostFolderAsync(string directory, string remote, CancellationToken cancellationToken = default)
    {
        var id = RepoHostRemoteId.Parse(remote) ?? throw new InvalidOperationException("This names no repository of this project.");
        if (id.Submodule.Length == 0) return new(directory, remote, "");
        return new(await SubmoduleRemotes.FolderAsync(directory, id.Submodule, cancellationToken), id.Remote, id.Submodule);
    }

    public async ValueTask<string?> BunPathAsync(string workspace, CancellationToken cancellationToken = default) =>
        await ResolveRuntimeAsync(RuntimeKind.Bun, workspace, cancellationToken) is { Available: true } bun ? bun.Command : null;

    public async ValueTask<RuntimeResolution> ResolveRuntimeAsync(RuntimeKind kind, string workspace, CancellationToken cancellationToken = default) =>
        await runtime.Seams.State.Languages.ResolveRuntimeAsync(kind, workspace, cancellationToken);

    public void TrackRuntimeProcess(RuntimeResolution resolution, int processId) => LanguageService.TrackRuntimeProcess(resolution, processId);

    public void SetRuntimeConsent(Func<RuntimeOffer, CancellationToken, ValueTask<bool>>? ask)
    {
        if (runtime.Seams.Kind != HostKind.Headless || ask is null) runtime.Seams.State.Languages.RuntimeConsent = ask;
    }

    public void OnUserDisabled(Func<ValueTask> handler) => Register(table => table.UserDisabled = table.UserDisabled.Add(handler));

    public async ValueTask<IReadOnlyList<RuntimeStatus>> RuntimeStatusAsync(CancellationToken cancellationToken = default)
    {
        var languages = runtime.Seams.State.Languages;
        return [await languages.RuntimeStatusAsync(RuntimeKind.Bun, cancellationToken), await languages.RuntimeStatusAsync(RuntimeKind.Uv, cancellationToken), await languages.RuntimeStatusAsync(RuntimeKind.Jdk, cancellationToken)];
    }

    public async ValueTask<IReadOnlyList<RuntimeStatus>> DownloadRuntimeAsync(RuntimeKind kind, CancellationToken cancellationToken = default)
    {
        await runtime.Seams.State.Languages.DownloadRuntimeAsync(kind, cancellationToken);
        return await RuntimeStatusAsync(cancellationToken);
    }

    public async ValueTask<IReadOnlyList<RuntimeStatus>> RemoveRuntimeDownloadAsync(RuntimeKind kind, CancellationToken cancellationToken = default)
    {
        await runtime.Seams.State.Languages.RemoveRuntimeDownloadAsync(kind);
        return await RuntimeStatusAsync(cancellationToken);
    }

    public async ValueTask PurgeRuntimeDownloadsAsync(CancellationToken cancellationToken = default) => await runtime.Seams.State.Languages.PurgeRuntimeDownloadsAsync();

    public async ValueTask PurgeLanguageServerDownloadsAsync(string serverId, CancellationToken cancellationToken = default) =>
        await runtime.Seams.State.Languages.PurgeServerDownloadsAsync(serverId);

    public async ValueTask<GitRunResult> GitAsync(string cwd, IReadOnlyList<string> args, GitRunOptions? options = null, CancellationToken cancellationToken = default) =>
        await runtime.Seams.Git(cwd, args, options, cancellationToken);

    public async ValueTask<IReadOnlyList<string>?> ListFilesAsync(string root, CancellationToken cancellationToken = default)
    {
        // The home folder of the global tabs is no project: an empty list, since null makes a caller walk the folder itself.
        if (runtime.Seams.State.Current.OnlyGlobal(root)) return [];
        try { return await Task.Run(() => ProjectServices.GitPathsAsync(root, cancellationToken), cancellationToken); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException) { return null; }
    }

    public IPluginDependencyHandle Dependency(PluginContract dependency)
    {
        if (entry.Manifest.DependsOn.All(declared => declared.Id != dependency.Id))
            throw new InvalidOperationException($"plugin {Id} does not declare a dependency on {dependency.Id}");
        return new DependencyHandle(runtime, this, dependency.Id);
    }

    private IPluginTerminalSeams TerminalSeams => runtime.Seams.Terminals ?? throw new InvalidOperationException("This host runs no terminals.");

    private string? StatePath(string name)
    {
        if (name.Length == 0 || name is "." or ".." || name.IndexOfAny(['/', '\\', '\0']) >= 0)
            throw new ArgumentException($"Invalid state name \"{name}\".", nameof(name));
        return runtime.Seams.StateDirectory is { } directory ? Path.Combine(directory, PluginIdentity.StateFile(Id, name)) : null;
    }
}