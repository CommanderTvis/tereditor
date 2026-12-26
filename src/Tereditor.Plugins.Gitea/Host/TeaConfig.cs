namespace Tereditor.Plugins.Gitea.Host;

/// <summary>
/// Where tea keeps its logins. The file holds tokens, so it is never opened: only whether it exists (tea was set up on this computer) and
/// that it changed (a login was added or removed) are used.
/// </summary>
internal sealed class TeaConfig : IDisposable
{
    private readonly Action changed;
    private readonly Dictionary<string, FileSystemWatcher> watchers = [];
    private readonly Timer settle;
    private bool disposed;

    /// <summary>The checks point this at a fixture folder.</summary>
    internal static IReadOnlyList<string>? FoldersOverride { get; set; }

    /// <summary><paramref name="changed"/> runs on a pool thread, once for a burst of writes.</summary>
    public TeaConfig(Action changed)
    {
        this.changed = changed;
        settle = new(_ => { if (!disposed) this.changed(); });
    }

    /// <summary>The folders tea uses: the XDG configuration folder, the system's own, and the one of its first versions.</summary>
    internal static IReadOnlyList<string> Folders()
    {
        if (FoldersOverride is { } folders) return folders;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var found = new List<string>();
        if (Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } xdg && Path.IsPathFullyQualified(xdg)) found.Add(Path.Combine(xdg, "tea"));
        if (home.Length > 0) { found.Add(Path.Combine(home, ".config", "tea")); found.Add(Path.Combine(home, ".tea")); }
        if (OperatingSystem.IsMacOS() && home.Length > 0) found.Add(Path.Combine(home, "Library", "Application Support", "tea"));
        if (OperatingSystem.IsWindows() && Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { Length: > 0 } local) found.Add(Path.Combine(local, "tea"));
        return found;
    }

    /// <summary>Whether tea was ever set up here, so a tea that cannot be found is a fault and not a tool nobody uses.</summary>
    internal static bool Exists() => Folders().Any(folder => File.Exists(Path.Combine(folder, "config.yml")) || File.Exists(Path.Combine(folder, "tea.yml")));

    /// <summary>Watches the folders that exist now, off the UI thread; called again when the logins are read, since the first login creates the folder.</summary>
    public void Watch()
    {
        lock (watchers)
        {
            if (disposed || Tea.Offline) return;
            foreach (var folder in Folders())
            {
                if (watchers.ContainsKey(folder) || !Directory.Exists(folder)) continue;
                try
                {
                    var watcher = new FileSystemWatcher(folder, "*.yml") { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
                    watcher.Changed += (_, _) => Settle();
                    watcher.Created += (_, _) => Settle();
                    watcher.Deleted += (_, _) => Settle();
                    watcher.Renamed += (_, _) => Settle();
                    watcher.EnableRaisingEvents = true;
                    watchers[folder] = watcher;
                }
                // Without a watcher the logins are still read again when the Forge pane asks.
                catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException) { }
            }
        }
    }

    private void Settle()
    {
        lock (watchers) if (!disposed) settle.Change(300, Timeout.Infinite);
    }

    public void Dispose()
    {
        lock (watchers)
        {
            disposed = true;
            foreach (var watcher in watchers.Values) watcher.Dispose();
            watchers.Clear();
            settle.Dispose();
        }
    }
}