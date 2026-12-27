using Avalonia.Threading;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.UI.Plugins;

/// <summary>
/// The app's plugin runtime: turns the host's roster into activated (or dormant) UI halves. The roster on each
/// shared-state snapshot is desired state and the activated set is actual state; one serialized reconciler converges
/// them, so a toggle, a rescan and a reconnect are the same path. A broken plugin stays dormant and logged.
/// It never loads a plugin assembly at run time, which keeps the app free of dynamic code so NativeAOT can publish it:
/// builtin halves are compiled in, and an external plugin's half runs on the host (<see cref="MountIsolated"/>).
/// </summary>
public sealed class PluginLoader : IDisposable
{
    private readonly Workbench workbench;
    private readonly IReadOnlyList<(PluginManifest Manifest, Func<PluginUIModule> Load)> builtins;
    private readonly Dictionary<string, PluginActivation> activations = [];

    /// <summary>The subscriptions and observers a plugin's UI half holds open now, for leak checks.</summary>
    internal int Observers(string id) => activations.GetValueOrDefault(id)?.Observers ?? 0;
    private Task queue = Task.CompletedTask;
    private string rosterSignature = "";
    private bool started, stopped;

    public PluginLoader(Workbench workbench, IReadOnlyList<(PluginManifest, Func<PluginUIModule>)>? builtins = null)
    {
        this.workbench = workbench;
        this.builtins = builtins ?? BuiltinPlugins.All;
        foreach (var json in BuiltinPlugins.Contracts.SelectMany(contract => contract.Json)) PluginJson.Register(json);
    }

    public PluginRegistry Registry { get; } = new();
    public EditorEvents Editors { get; } = new();
    internal IPluginService? Service => workbench.Plugins;
    internal Workbench Workbench => workbench;
    /// <summary>One id per app run and host, carried on every call and subscription so an addressed publish reaches this app.</summary>
    public string ClientKey { get; } = Guid.NewGuid().ToString("N");
    /// <summary>Completes when every reconcile scheduled so far has run.</summary>
    public Task Idle => queue;
    internal event Action? Reconnected;
    internal event Action? Connected;

    public void Start()
    {
        if (started) return;
        started = true;
        // Before any roster arrives, so a saved plugin tab shows its placeholder with the right label and icon.
        foreach (var (manifest, _) in builtins) Registry.RegisterManifest(manifest);
        PluginIcons.ReadAsset = readAsset = async (id, path, token) => Service is { } service ? await service.ReadFileAsync(id, path, token) : null;
        workbench.State.Changed += SharedChanged;
        workbench.State.ConnectionChanged += ConnectionChanged;
        ApplyRoster(workbench.State.Current.Plugins, force: true);
    }

    private Func<string, string, CancellationToken, Task<byte[]?>>? readAsset;

    public void Stop()
    {
        if (stopped) return;
        stopped = true;
        // The icon reader is app-wide; left set, it would keep this stopped loader and its workbench alive.
        if (PluginIcons.ReadAsset == readAsset) PluginIcons.ReadAsset = null;
        workbench.State.Changed -= SharedChanged;
        workbench.State.ConnectionChanged -= ConnectionChanged;
        foreach (var id in activations.Keys.ToArray()) Unmount(id);
    }

    public void Dispose() => Stop();

    private void SharedChanged(HostState previous, HostState next) => ApplyRoster(next.Plugins, force: false);

    private void ConnectionChanged(bool connected)
    {
        if (!connected) return;
        Connected?.Invoke();
        Reconnected?.Invoke();
        ApplyRoster(workbench.State.Current.Plugins, force: true);
    }

    private void ApplyRoster(IReadOnlyList<PluginRosterEntry> roster, bool force)
    {
        var signature = PluginJson.Serialize(roster);
        if (!force && signature == rosterSignature) return;
        rosterSignature = signature;
        Registry.SetRoster(roster);
        Schedule();
    }

    /// <summary>Queues one convergence on the latest roster; a run reads the roster when it starts, so rapid changes coalesce.</summary>
    internal void Schedule() => queue = Run(queue);

    private async Task Run(Task previous)
    {
        try { await previous; }
        catch (Exception error) { Console.Error.WriteLine("Plugin reconcile failed: " + error); }
        if (stopped) return;
        // Queue even when already on the dispatcher: activating UI halves must not extend window construction.
        await Dispatcher.UIThread.InvokeAsync(Reconcile, DispatcherPriority.Background);
    }

    private void Reconcile()
    {
        var roster = Registry.Roster;
        foreach (var id in activations.Keys.ToArray())
            if (roster.FirstOrDefault(entry => entry.Id == id) is not { Status: PluginStatus.Active })
                Unmount(id);
        foreach (var entry in roster.Where(entry => entry.Status == PluginStatus.Active && !activations.ContainsKey(entry.Id)))
        {
            if (stopped) return;
            Mount(entry);
        }
    }

    private void Mount(PluginRosterEntry entry)
    {
        try
        {
            PluginUIModule? module = null;
            var builtin = builtins.FirstOrDefault(candidate => candidate.Manifest.Id == entry.Id);
            if (builtin.Manifest is not null)
            {
                if (builtin.Manifest.WireVersion != entry.WireVersion)
                {
                    Console.Error.WriteLine($"Plugin {entry.Id} stays dormant: the host speaks wire version {entry.WireVersion}, this app's UI half {builtin.Manifest.WireVersion}.");
                    return;
                }
                module = builtin.Load();
            }
            else if (entry.Origin == PluginOrigin.External)
            {
                if (workbench.IsolatedPlugins is { } open && Registry.Entry(entry.Id) is { Status: PluginStatus.Active } isolated) MountIsolated(isolated, open);
                else Console.Error.WriteLine($"Plugin {entry.Id} stays dormant: external plugins are not supported in this version.");
                return;
            }
            var current = Registry.Entry(entry.Id);
            if (stopped || current is not { Status: PluginStatus.Active }) return;
            var activation = new PluginActivation(current);
            activations[entry.Id] = activation;
            if (module is not null)
            {
                var context = new PluginUIContext(this, current, activation);
                activation.Open = true;
                try { activation.Disposer = module.Activate(context); }
                finally { activation.Open = false; }
            }
            Registry.SetActive(entry.Id, true);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Plugin {entry.Id} failed to activate and stays dormant: {error}");
            if (activations.Remove(entry.Id, out var failed)) failed.Close();
            Registry.RemovePlugin(entry.Id);
        }
    }

    // An external plugin's UI half runs on the host: the activation is pending (so the next pass sees it) while its
    // session opens off the UI thread, and activates on the UI thread with the guard open if it is still current. A
    // session the host ends unmounts its activation, so a pass that finds the row active again opens a new one.
    private void MountIsolated(PluginRosterEntry entry, Func<PluginRosterEntry, string, Action, CancellationToken, Task<PluginUIModule>> open)
    {
        var activation = new PluginActivation(entry);
        activations[entry.Id] = activation;
        void Ended() => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(activations.GetValueOrDefault(entry.Id), activation)) return;
            Unmount(entry.Id);
            Schedule();
        });
        var opening = Task.Run(() => open(entry, ClientKey, Ended, activation.Opening.Token));
        _ = opening.ContinueWith(opened => Dispatcher.UIThread.Post(() =>
        {
            if (opened.IsCompletedSuccessfully && opened.Result is var module && (stopped || activation.Closed || !ReferenceEquals(activations.GetValueOrDefault(entry.Id), activation)))
            {
                if (module is IAsyncDisposable disposable) _ = disposable.DisposeAsync().AsTask();
                return;
            }
            if (activation.Closed) return;
            if (!opened.IsCompletedSuccessfully)
            {
                Console.Error.WriteLine($"Plugin {entry.Id} stays dormant: {opened.Exception?.GetBaseException().Message ?? "its session did not open"}");
                return;
            }
            try
            {
                var context = new PluginUIContext(this, entry, activation);
                activation.Open = true;
                try { activation.Disposer = opened.Result.Activate(context); }
                finally { activation.Open = false; }
                Registry.SetActive(entry.Id, true);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"Plugin {entry.Id} failed to activate and stays dormant: {error}");
                if (opened.Result is IAsyncDisposable disposable) _ = disposable.DisposeAsync().AsTask();
                activation.Close();
                Registry.RemovePlugin(entry.Id);
            }
        }), TaskScheduler.Default);
    }

    private void Unmount(string id)
    {
        if (!activations.Remove(id, out var activation)) return;
        activation.Opening.Cancel();
        activation.Unmounting = true;
        try { activation.Disposer?.Invoke(); }
        catch (Exception error) { Console.Error.WriteLine($"Plugin {id} failed to dispose cleanly: {error.Message}"); }
        activation.Close();
        Registry.RemovePlugin(id);
    }
}

/// <summary>
/// One activation of a plugin's UI half: its registration guard, the disposer <c>Activate</c> returned, and the
/// observers it started, all ended together when the plugin unmounts.
/// </summary>
internal sealed class PluginActivation(PluginRosterEntry entry)
{
    private readonly List<IDisposable> observers = [];

    public PluginRosterEntry Entry { get; } = entry;
    /// <summary>Cancels a session still opening for an external plugin when the activation ends first.</summary>
    public CancellationTokenSource Opening { get; } = new();
    /// <summary>Open only while <c>Activate</c> runs. A registration outside it is refused, so <see cref="PluginRegistry.RemovePlugin"/> always removes everything the plugin added.</summary>
    public bool Open { get; set; }
    public bool Unmounting { get; set; }
    public bool Closed { get; private set; }
    public PluginDisposer? Disposer { get; set; }

    public int Observers => observers.Count;

    public IDisposable Track(IDisposable observer)
    {
        if (Closed) { observer.Dispose(); return observer; }
        observers.Add(observer);
        return new EditorEvents.Subscription(() => { observers.Remove(observer); observer.Dispose(); });
    }

    public void Close()
    {
        Closed = true;
        foreach (var observer in observers.ToArray())
        {
            try { observer.Dispose(); }
            catch (Exception error) { Console.Error.WriteLine("Plugin observer failed to stop: " + error.Message); }
        }
        observers.Clear();
    }
}