using System.Text.Json;
using System.Text.Json.Nodes;

using Avalonia.Threading;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.UI.Plugins;

/// <summary>
/// One plugin's <see cref="IPluginUIContext"/>, bound to one activation. Registrations pass the activation guard;
/// observers are recorded against the activation and stopped when it ends; window-scoped members act on the app's
/// active window.
/// </summary>
internal sealed class PluginUIContext : IPluginUIContext
{
    private readonly PluginLoader loader;
    private readonly PluginRosterEntry entry;
    private readonly PluginActivation activation;
    private readonly Dictionary<string, Task> watched = [];

    public PluginUIContext(PluginLoader loader, PluginRosterEntry entry, PluginActivation activation)
    {
        this.loader = loader; this.entry = entry; this.activation = activation;
        Log = new Logger(entry.Id);
        Editors = new EditorsApi(this);
    }

    public string Id => entry.Id;
    public IPluginUILogger Log { get; }
    public IPluginEditors Editors { get; }
    private Workbench Workbench => loader.Workbench;
    private PluginRegistry Registry => loader.Registry;

    private IPluginService Service => loader.Service ?? throw new PluginCallException(PluginCallError.Disabled, "This app has no plugin host.");

    private void Guard()
    {
        if (!activation.Open) throw new InvalidOperationException($"Plugin {Id} registered a contribution outside Activate.");
    }

    private IDisposable Track(IDisposable observer) => activation.Track(observer);

    private static IDisposable Disposable(Action dispose) => new EditorEvents.Subscription(dispose);

    public async ValueTask<TResult> RequestAsync<TParams, TResult>(PluginMethod<TParams, TResult> method, TParams parameters, CancellationToken cancellationToken = default) =>
        PluginJson.Convert<TResult>(await Service.CallAsync(new(Id, method.Name, parameters, loader.ClientKey), cancellationToken));

    public IDisposable Subscribe<TPayload>(PluginChannel<TPayload> channel, Action<TPayload> handler, object? scope = null) =>
        Track(Channel(Id, channel.Name, handler, scope));

    // Snapshot-then-stream for a state channel: the snapshot is read on every (re)subscription and delivered before the
    // pushes that arrived while it was read, so an older snapshot never lands on newer state. A push whose key fields
    // disagree with the scope is dropped. A dropped connection resubscribes when the host returns.
    internal IDisposable Channel<TPayload>(string pluginId, string name, Action<TPayload> handler, object? scope)
    {
        var lifetime = new CancellationTokenSource();
        var spec = (pluginId == Id ? entry : Registry.Entry(pluginId))?.Channels.GetValueOrDefault(name);
        var scopeJson = scope is null ? (JsonElement?)null : PluginJson.ToElement(scope);
        _ = Dispatcher.UIThread.InvokeAsync(async () =>
        {
            while (!lifetime.IsCancellationRequested && !activation.Closed)
            {
                if (loader.Service is not { } service) return;
                var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Signal() => reconnected.TrySetResult();
                loader.Connected += Signal;
                // Pushes held back until this subscription's snapshot has been delivered.
                var hydration = new Hydration();
                try
                {
                    var stream = service.SubscribeAsync(new(pluginId, name, scope, loader.ClientKey), lifetime.Token).GetAsyncEnumerator(lifetime.Token);
                    // The first read starts the subscription, so the snapshot is asked for only after it.
                    var moving = stream.MoveNextAsync();
                    if (spec is { Kind: PluginChannelKind.State, Snapshot: { } snapshot } && (scope is not null || spec.Key.Count == 0))
                    {
                        hydration.Held = [];
                        _ = HydrateAsync(service, snapshot, hydration);
                    }
                    while (await moving)
                    {
                        if (hydration.Held is { } held) held.Add(stream.Current);
                        else Deliver(stream.Current);
                        moving = stream.MoveNextAsync();
                    }
                    await stream.DisposeAsync();
                    return;
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    if (!activation.Unmounting) Console.Error.WriteLine($"Plugin {pluginId} channel {name} dropped: {error.Message}");
                }
                finally { loader.Connected -= Signal; }
                // The next subscription reads a snapshot of its own; this one's must not land after it.
                hydration.Dropped = true;
                try
                {
                    if (Workbench.State.Connected) await Task.Delay(250, lifetime.Token);
                    else await reconnected.Task.WaitAsync(lifetime.Token);
                }
                catch (OperationCanceledException) { return; }
            }
        });
        return Disposable(lifetime.Cancel);

        async Task HydrateAsync(IPluginService service, string snapshot, Hydration hydration)
        {
            try { await ReadSnapshotAsync(service, snapshot, hydration); }
            finally
            {
                if (hydration.Held is { } held)
                {
                    hydration.Held = null;
                    if (!hydration.Dropped)
                        foreach (var payload in held) Deliver(payload);
                }
            }
        }

        async Task ReadSnapshotAsync(IPluginService service, string snapshot, Hydration hydration)
        {
            try
            {
                var result = await service.CallAsync(new(pluginId, snapshot, scope ?? EmptyParams, loader.ClientKey), lifetime.Token);
                if (hydration.Dropped) return;
                if (!typeof(System.Collections.IEnumerable).IsAssignableFrom(typeof(TPayload)) && result is JsonElement { ValueKind: JsonValueKind.Array } rows)
                    foreach (var row in rows.EnumerateArray()) Deliver(row);
                else if (result is System.Collections.IEnumerable list && result is not TPayload && result is not string)
                    foreach (var row in list) Deliver(row);
                else Deliver(result);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                if (!activation.Unmounting) Console.Error.WriteLine($"Plugin {pluginId} snapshot {snapshot} failed: {error.Message}");
            }
        }

        void Deliver(object? payload)
        {
            if (lifetime.IsCancellationRequested || activation.Closed) return;
            if (spec is { Kind: PluginChannelKind.State } && scopeJson is { } wanted && !MatchesScope(payload, spec.Key, wanted)) return;
            TPayload typed;
            try { typed = PluginJson.Convert<TPayload>(payload); }
            catch (JsonException error) { Console.Error.WriteLine($"Plugin {pluginId} channel {name} sent an unreadable payload: {error.Message}"); return; }
            Dispatcher.UIThread.Post(() =>
            {
                if (lifetime.IsCancellationRequested || activation.Closed) return;
                try { handler(typed); }
                catch (Exception error) { Console.Error.WriteLine($"Plugin {pluginId} channel handler failed: {error.Message}"); }
            });
        }
    }

    // One subscription's wait for its snapshot. Only the UI thread reads or changes it.
    private sealed class Hydration
    {
        public List<object?>? Held { get; set; }
        public bool Dropped { get; set; }
    }

    // The params of a snapshot method a subscription gives no scope.
    private static readonly JsonElement EmptyParams = JsonElement.Parse("{}");

    internal static bool MatchesScope(object? payload, IReadOnlyList<string> keys, JsonElement scope)
    {
        if (payload is null || scope.ValueKind != JsonValueKind.Object) return true;
        var element = PluginJson.ToElement(payload);
        if (element.ValueKind != JsonValueKind.Object) return true;
        return keys.All(key => !scope.TryGetProperty(key, out var wanted) ||
            (element.TryGetProperty(key, out var actual) && actual.GetRawText() == wanted.GetRawText()));
    }

    public T Settings<T>() where T : class => ReadSettings<T>(Workbench.State.Current);

    private T ReadSettings<T>(HostState state) where T : class
    {
        var namespaceObject = new JsonObject();
        if (state.PluginSettings.GetValueOrDefault(Id) is { ValueKind: JsonValueKind.Object } stored)
            foreach (var property in stored.EnumerateObject().Where(property => property.Name != "enabled"))
                namespaceObject[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        if (Unseen(state) is { } own)
            foreach (var (name, value) in own.Members)
                namespaceObject[name] = JsonNode.Parse(value.GetRawText());
        try { return PluginJson.Convert<T>(PluginJson.SerializeToElement(namespaceObject)); }
        catch (JsonException error)
        {
            Log.Warn("Settings do not match the contract; using defaults.", new Dictionary<string, string> { ["error"] = error.Message });
            return PluginJson.Convert<T>(PluginJson.SerializeToElement(new JsonObject()));
        }
    }

    public IDisposable OnSettings<T>(Action<T> handler) where T : class
    {
        void Changed(HostState previous, HostState next)
        {
            if (Raw(previous) == Raw(next)) return;
            handler(ReadSettings<T>(next));
        }
        Workbench.State.Changed += Changed;
        return Track(Disposable(() => Workbench.State.Changed -= Changed));
    }

    private string Raw(HostState state) => state.PluginSettings.GetValueOrDefault(Id) is { ValueKind: JsonValueKind.Object } value ? value.GetRawText() : "";

    public async ValueTask UpdateSettingsAsync<T>(T settings) where T : class
    {
        var written = PluginJson.SerializeToElement(settings);
        if (written.ValueKind == JsonValueKind.Object && written.TryGetProperty("enabled", out _))
            throw new ArgumentException($"Plugin {Id} settings cannot name enabled. Only the user turns a plugin on or off.", nameof(settings));
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool Carries(HostState state) => state.PluginSettings.GetValueOrDefault(Id) is { ValueKind: JsonValueKind.Object } stored &&
            written.EnumerateObject().All(member => stored.TryGetProperty(member.Name, out var value) && value.GetRawText() == member.Value.GetRawText());
        void Changed(HostState previous, HostState next) { if (Carries(next)) arrived.TrySetResult(); }
        Workbench.State.Changed += Changed;
        try
        {
            await SendSettings(written);
            if (Carries(Workbench.State.Current)) return;
            await arrived.Task;
        }
        finally { Workbench.State.Changed -= Changed; }
    }

    // What this context has written and no snapshot has shown it yet. Settings<T>() includes it, so a record built from it
    // meanwhile does not put the older values back. Revision is the first snapshot that has it, unknown until the host answers.
    private sealed record SettingsWrite(IReadOnlyDictionary<string, JsonElement> Members, int Generation, long Revision = long.MaxValue);

    private readonly Lock writes = new();
    private SettingsWrite? unseen;
    private Task sending = Task.CompletedTask;

    // A reconnect ends it too: the new snapshot is the host's truth, and a restarted host counts revisions anew.
    private SettingsWrite? Unseen(HostState state) =>
        unseen is { } own && own.Generation == Workbench.State.Generation && state.Revision < own.Revision ? own : null;

    private async Task SendSettings(JsonElement written)
    {
        SettingsWrite own;
        Task<HostState> send;
        lock (writes)
        {
            var members = new Dictionary<string, JsonElement>();
            foreach (var (name, value) in Unseen(Workbench.State.Current)?.Members ?? new Dictionary<string, JsonElement>()) members[name] = value;
            foreach (var member in written.EnumerateObject()) members[member.Name] = member.Value;
            own = unseen = new(members, Workbench.State.Generation);
            // One at a time, in the order made: the host must not apply an earlier record after a later one.
            sending = send = SendAfter(sending, HostStateChange.PluginSettings(Id, written.GetRawText()));
        }
        try
        {
            var applied = await send;
            lock (writes) if (ReferenceEquals(unseen, own)) unseen = own with { Revision = applied.Revision };
        }
        catch
        {
            lock (writes) if (ReferenceEquals(unseen, own)) unseen = null;
            throw;
        }
    }

    private async Task<HostState> SendAfter(Task previous, HostStateChange change)
    {
        // An earlier failure is its own caller's to report.
        await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        return await Workbench.State.ChangeAsync(change);
    }

    public PluginHostProjection Host() => PluginProjection.Build(loader);

    public IDisposable WatchHost<T>(Func<PluginHostProjection, T> selector, Action<T, T> listener)
    {
        var previous = selector(Host());
        void Recompute()
        {
            if (activation.Closed) return;
            var next = selector(Host());
            if (EqualityComparer<T>.Default.Equals(next, previous)) return;
            var prior = previous; previous = next;
            listener(next, prior);
        }
        void RegistryChanged(PluginTables tables) { if ((tables & (PluginTables.Roster | PluginTables.Active)) != 0) Recompute(); }
        Workbench.ProjectionChanged += Recompute;
        Registry.Changed += RegistryChanged;
        return Track(Disposable(() => { Workbench.ProjectionChanged -= Recompute; Registry.Changed -= RegistryChanged; }));
    }

    public void SettingsSection(SettingsSectionRegistration section) { Guard(); Registry.AddSettingsSection(Id, section); }
    public void OpenSettings(string page) => Workbench.ActiveWindow?.ShowSettings(page);

    public async ValueTask<string> TurnOnRuntimeAsync(string kind, CancellationToken cancellationToken = default)
    {
        await Task.Run(() => Workbench.State.ChangeAsync(HostStateChange.PluginEnabled(Tereditor.Plugins.Runtimes.RuntimesPlugin.Id, true)), cancellationToken);
        // The host half starts a moment after the switch; until then the call is refused as disabled.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var state = PluginJson.Convert<Tereditor.Plugins.Runtimes.RuntimesState>(await Service.CallAsync(new(Tereditor.Plugins.Runtimes.RuntimesPlugin.Id,
                    Tereditor.Plugins.Runtimes.RuntimesContract.Download.Name, new Tereditor.Plugins.Runtimes.RuntimeKindParams(kind), loader.ClientKey), cancellationToken));
                return state.Error;
            }
            catch (PluginCallException failure) when (failure.Error is PluginCallError.Disabled or PluginCallError.Unknown && attempt < 40) { await Task.Delay(250, cancellationToken); }
            catch (PluginCallException failure) { return failure.Message; }
        }
    }
    public void SlotSection(SlotSectionRegistration section) { Guard(); Registry.AddSlotSection(Id, section); }
    public Avalonia.Controls.Control SlotView(string slot, string? workspaceId = null, string? emptyHint = null) => new PluginSlot(Registry, slot, workspaceId, bare: true, emptyHint);
    public void HeaderItem(HeaderItemRegistration item) { Guard(); Registry.AddHeaderItem(Id, item); }
    public void RepoHostUI(RepoHostUIRegistration registration) { Guard(); Registry.AddRepoHostUi(Id, registration); }
    public async ValueTask<PluginBranchDeleteOutcome> DeleteBranchAsync(string branch) =>
        Workbench.ActiveWindow is { } window ? await window.DeleteBranchWithConfirmationAsync(branch) : PluginBranchDeleteOutcome.Refused;
    public Avalonia.Controls.Control RepoHostReviewSection() => Workbench.ActiveWindow?.RepoHostReviewSection() ?? new Avalonia.Controls.ContentControl();
    public void SideTool(SideToolRegistration registration) { Guard(); Registry.AddSideTool(Id, registration); }
    public void AgentPane(AgentPaneRegistration registration) { Guard(); Registry.AddAgentPane(Id, registration); }
    public void Companion(CompanionRegistration registration) { Guard(); Registry.AddCompanion(Id, registration); }
    public void TabDecoration(Func<TabRef, TabDecoration?> decorate) { Guard(); Registry.AddTabDecorator(Id, decorate); }
    public void Launcher(AgentLauncher launcher) { Guard(); Registry.AddLauncher(Id, launcher); }
    public void TerminalAccessory(TerminalAccessoryRegistration registration) { Guard(); Registry.AddTerminalAccessory(Id, registration); }
    public IReadOnlyList<Avalonia.Controls.Control> WorkspaceChips(string workspaceId) =>
        [.. Registry.TerminalAccessories.Where(row => row.Value.ForWorkspace is not null).Select(row => WorkbenchWindow.Mount(row.PluginId, () => row.Value.ForWorkspace!(workspaceId)))];
    public void FileIconSlot(Func<string, FileIconKind, string?> resolver) { Guard(); Registry.AddFileIconSlot(Id, resolver); }
    public void DocumentLinkSlot(Func<string, string, string?> resolver) { Guard(); Registry.AddDocumentLinkSlot(Id, resolver); }

    public void FileViewer(FileViewerRegistration registration)
    {
        Guard();
        Registry.AddFileViewer(Id, registration, entry.Contributes.FileViewers.FirstOrDefault()?.Read ?? PluginFileRead.Text);
    }

    public void Document(PluginDocumentRegistration registration)
    {
        Guard();
        if (Registry.Document(registration.Scheme) is { } owner && owner.PluginId != Id)
            throw new InvalidOperationException($"Document scheme '{registration.Scheme}' belongs to {owner.PluginId}.");
        Registry.AddDocument(Id, registration);
    }

    public async ValueTask OpenDocumentAsync(string workspaceId, string scheme, string id, string title)
    {
        if (Registry.Document(scheme)?.PluginId != Id) throw new InvalidOperationException($"{Id} does not own document scheme '{scheme}'.");
        if (Workbench.ActiveWindow is { } window) await window.OpenPluginDocumentAsync(workspaceId, scheme, id, title);
    }

    public async ValueTask OpenTextDiffAsync(string workspaceId, string path, string newContent)
    {
        if (Workbench.ActiveWindow is { } window) await window.OpenProposedDiffAsync(workspaceId, path, newContent);
    }

    public void FileAction(FileActionRegistration action) { Guard(); Registry.AddFileAction(Id, action); }
    public void TerminalTabAction(TerminalTabActionRegistration action) { Guard(); Registry.AddTerminalTabAction(Id, action); }
    public void KeymapAction(KeymapActionRegistration action) { Guard(); Registry.AddKeymapAction(Id, action); }
    public void CopyText(string text, string? confirmation = null) => Workbench.ActiveWindow?.CopyText(text, confirmation);

    public void WorkspaceAction(WorkspaceActionRegistration action)
    {
        Guard();
        switch (action)
        {
            case ProjectScopedActionRegistration project: Registry.AddProjectAction(Id, project); break;
            case WorkspaceScopedActionRegistration workspace: Registry.AddWorkspaceAction(Id, workspace); break;
            default: throw new ArgumentException($"Unknown workspace action kind {action.GetType().Name}.", nameof(action));
        }
    }

    public void FocusCompanion(CompanionHost host, string kind)
    {
        foreach (var window in Workbench.Windows.ToArray())
            if (window.TerminalTabs().Any(workspace => workspace.Workspace == host.WorkspaceId && workspace.Tabs.Any(tab => tab.Id == host.TabKey)) || window.HoldsCompanionDocument(host))
                window.FocusCompanion(host, Id, kind);
    }

    public void AgentLaunch(Func<string, AgentLaunchContribution?> contributor) { Guard(); Registry.AddLaunchContributor(Id, contributor); }

    public IReadOnlyList<AgentLaunchContribution> AgentLaunchContributions(string agentId) => Registry.LaunchContributions(agentId);

    public IReadOnlyList<AgentLauncher> Launchers() => Registry.LauncherList;

    public IDisposable OnLaunchersChanged(Action<IReadOnlyList<AgentLauncher>> handler)
    {
        void Changed(PluginTables tables) { if ((tables & (PluginTables.Launchers | PluginTables.Predicates)) != 0) handler(Registry.LauncherList); }
        Registry.Changed += Changed;
        return Track(Disposable(() => Registry.Changed -= Changed));
    }

    public async ValueTask<string> OpenTerminalAsync(string workspaceId, TerminalOpenOptions? options = null) =>
        Workbench.ActiveWindow is { } window ? await window.OpenPluginTerminalAsync(workspaceId, options ?? new())
            : throw new InvalidOperationException("No window is open.");

    public Avalonia.Controls.Control EmbedTerminal(string workspaceId, string tabKey) => new EmbeddedTerminal(workspaceId, tabKey);

    public async ValueTask<HostWorkspace?> EnterDefaultWorkspaceAsync(string projectId) =>
        Workbench.ActiveWindow is { } window ? await window.EnterDefaultWorkspaceAsync(projectId) : null;

    public async ValueTask<string?> PickFileAsync(FilePickOptions? options = null) =>
        Workbench.ActiveWindow is { } window ? await window.PickHostPathAsync(options ?? new()) : null;

    // A remote host's files are on another computer, and the browser and Android have no file manager to show them in.
    public string? RevealLabel() => Workbench.Remote || OperatingSystem.IsBrowser() || OperatingSystem.IsAndroid() ? null
        : Tereditor.Host.Core.FileManagerReveal.Label(OperatingSystem.IsMacOS(), OperatingSystem.IsWindows());

    public async ValueTask RevealAsync(string path)
    {
        if (RevealLabel() is null) throw new InvalidOperationException("The host's files are not on this computer, so there is no file manager to show them in.");
        // Starting the file manager is process work: never on the UI thread.
        await Task.Run(() => Tereditor.Host.Core.FileManagerReveal.Reveal(path));
    }

    public async ValueTask<byte[]> ReadFileAsync(string workspaceId, string path, CancellationToken cancellationToken = default) =>
        await Workbench.ReadWorkspaceFileAsync(workspaceId, path, cancellationToken);

    public int FileRevision(string workspaceId, string path) => Workbench.FileRevision(workspaceId, path);

    public IDisposable ObserveFileRevision(string workspaceId, string path, Action<int> handler) =>
        Track(Workbench.ObserveFileRevision(workspaceId, path, handler));

    public async ValueTask WatchWorkspaceAsync(string workspaceId)
    {
        if (activation.Closed) return;
        if (!watched.TryGetValue(workspaceId, out var ready))
        {
            var (lease, started) = Workbench.WorkspaceWatches.Acquire(workspaceId);
            watched[workspaceId] = ready = started;
            void Release()
            {
                if (watched.GetValueOrDefault(workspaceId) == started) watched.Remove(workspaceId);
                lease.Dispose();
            }
            Track(Disposable(Release));
            // A watch that failed or stopped before readiness is not kept: a later call starts another.
            _ = started.ContinueWith(_ => Dispatcher.UIThread.Post(Release), CancellationToken.None,
                TaskContinuationOptions.NotOnRanToCompletion, TaskScheduler.Default);
        }
        await ready;
    }

    public IDisposable OnReconnect(Action handler)
    {
        void Reconnected() { if (!activation.Closed) handler(); }
        loader.Reconnected += Reconnected;
        return Track(Disposable(() => loader.Reconnected -= Reconnected));
    }

    public IDisposable OnWorkspaceRemoved(Action<string> handler)
    {
        void Changed(HostState previous, HostState next)
        {
            var remaining = next.Workspaces.Select(workspace => workspace.Path).ToHashSet();
            foreach (var removed in previous.Workspaces.Select(workspace => workspace.Path).Where(path => !remaining.Contains(path)))
                handler(removed);
        }
        Workbench.State.Changed += Changed;
        return Track(Disposable(() => Workbench.State.Changed -= Changed));
    }

    public void RevealTool(string workspaceId, string tool) => Workbench.ActiveWindow?.RevealToolFor(workspaceId, tool);

    public void OpenCommitChanges(string workspaceId, string sha) => Workbench.ActiveWindow?.OpenCommitChanges(workspaceId, sha);

    public async ValueTask<bool> OpenRepoHostLinkAsync(string workspaceId, string url) =>
        Registry.ActiveRepoHostUi()?.Value.OpenLink is { } open && await open(workspaceId, url);

    public void SetDiffScope(string workspaceId, GitDiffScope scope) => Workbench.ActiveWindow?.SetDiffScope(workspaceId, scope);

    public async ValueTask<byte[]> ReadAssetAsync(string path, CancellationToken cancellationToken = default)
    {
        if (entry.Assets is not { } assets) throw new InvalidOperationException($"Plugin {Id} declares no assets.");
        return await Service.ReadFileAsync(Id, assets.TrimEnd('/') + "/" + path.TrimStart('/'), cancellationToken)
            ?? throw new FileNotFoundException($"Plugin {Id} has no asset {path}.");
    }

    public IPluginPreference Preference(string key) => new PreferenceStore(Workbench, PluginIdentity.PreferenceKey(Id, key));

    public IPluginDependencyHandle Dependency(PluginContract contract)
    {
        var declared = Workbench.PluginLoader.Registry.Manifests.GetValueOrDefault(Id)?.DependsOn.Select(dependency => dependency.Id)
            ?? entry.DependsOn;
        if (!declared.Contains(contract.Id)) throw new InvalidOperationException($"Plugin {Id} does not declare a dependency on {contract.Id}.");
        return new DependencyHandle(this, contract.Id);
    }

    public void Notify(PluginNotificationKind kind, string title, string? description = null) =>
        Workbench.ActiveWindow?.Notify(kind == PluginNotificationKind.Error, description is null ? title : (title.EndsWith('.') || title.EndsWith(':') ? title : title + ".") + " " + description);

    public IDisposable Prompt(PluginPrompt prompt)
    {
        var shown = new List<(WorkbenchWindow Window, long Toast)>();
        var handle = Disposable(() => { foreach (var (window, toast) in shown) window.Toasts.Dismiss(toast); shown.Clear(); });
        var choices = prompt.Actions.Select(choice => State.ToastAction.Async(choice.Label, async () =>
        {
            await choice.RunAsync();
            if (choice.Closes) handle.Dispose();
        }, choice.Style switch
        {
            PluginNotificationActionStyle.Primary => State.ToastActionStyle.Primary,
            PluginNotificationActionStyle.Plain => State.ToastActionStyle.Plain,
            _ => State.ToastActionStyle.Link
        }, choice.Closes)).ToArray();
        var variant = prompt.Kind == PluginNotificationKind.Error ? State.ToastVariant.Error : State.ToastVariant.Info;
        foreach (var window in Workbench.Windows)
            shown.Add((window, window.Toasts.Push(variant, prompt.Message, prompt.Title, actions: choices, code: prompt.Code, sticky: true)));
        return Track(handle);
    }

    public void NotifyAttention(AttentionNotification notification) => Workbench.RequestAttention(notification);

    public void Invalidate() => Registry.Invalidate(Id);

    private sealed class DependencyHandle(PluginUIContext context, string pluginId) : IPluginDependencyHandle
    {
        public async ValueTask<TResult> RequestAsync<TParams, TResult>(PluginMethod<TParams, TResult> method, TParams parameters, CancellationToken cancellationToken = default) =>
            PluginJson.Convert<TResult>(await context.Service.CallAsync(new(pluginId, method.Name, parameters, context.loader.ClientKey), cancellationToken));

        public IDisposable Subscribe<TPayload>(PluginChannel<TPayload> channel, Action<TPayload> handler) =>
            context.Track(context.Channel(pluginId, channel.Name, handler, null));
    }

    private sealed class PreferenceStore(Workbench workbench, string key) : IPluginPreference
    {
        private string Key => workbench.Endpoint + "|" + key;
        public string? Get() => workbench.Profile.Data.PluginPreferences.GetValueOrDefault(Key);
        public void Set(string value) { workbench.Profile.Data.PluginPreferences[Key] = value; workbench.Profile.Save(); }
        public void Remove() { if (workbench.Profile.Data.PluginPreferences.Remove(Key)) workbench.Profile.Save(); }
    }

    private sealed class Logger(string id) : IPluginUILogger
    {
        public void Debug(string message, IReadOnlyDictionary<string, string>? fields = null) => Write("debug", message, fields);
        public void Info(string message, IReadOnlyDictionary<string, string>? fields = null) => Write("info", message, fields);
        public void Warn(string message, IReadOnlyDictionary<string, string>? fields = null) => Write("warn", message, fields);
        public void Error(string message, IReadOnlyDictionary<string, string>? fields = null) => Write("error", message, fields);

        private void Write(string level, string message, IReadOnlyDictionary<string, string>? fields) =>
            Console.Error.WriteLine($"[plugin:{id}] {level}: {message}{(fields is null ? "" : " " + PluginJson.Serialize(fields))}");
    }

    private sealed class EditorsApi(PluginUIContext context) : IPluginEditors
    {
        private Workbench Workbench => context.Workbench;

        public EditorRef? Active => Workbench.ActiveWindow?.ActiveEditor();

        public IDisposable OnEvent(Action<EditorEvent> handler) => context.Track(context.loader.Editors.On(handler));

        public async ValueTask<EditorRef?> OpenAsync(string workspaceId, string path, EditorOpenOptions? options = null)
        {
            var active = Workbench.ActiveWindow;
            var window = active?.WorkspaceRoot == workspaceId ? active : Workbench.Windows.FirstOrDefault(candidate => candidate.WorkspaceRoot == workspaceId) ?? active;
            return window is null ? null : await window.OpenEditorAsync(workspaceId, path, options ?? new());
        }

        public void Close(string id) { foreach (var window in Workbench.Windows) window.CloseEditor(id); }

        public IReadOnlyList<EditorRef> List(string? workspaceId = null) =>
            [.. Workbench.Windows.SelectMany(window => window.EditorRefs()).Where(editor => workspaceId is null || editor.WorkspaceId == workspaceId)
                .DistinctBy(editor => editor.Id)];

        public bool IsDirty(string id) => List().FirstOrDefault(editor => editor.Id == id)?.Dirty == true;

        public string? UnsavedText(string id) => Workbench.Windows.Select(window => window.UnsavedText(id)).FirstOrDefault(text => text is not null);

        public async ValueTask SaveAsync(string id)
        {
            foreach (var window in Workbench.Windows) await window.SaveEditorAsync(id);
        }

        public void ReportSelection(EditorRef editor, EditorSelection? selection) =>
            context.loader.Editors.Emit(new EditorSelectionEvent(editor, selection));
    }
}