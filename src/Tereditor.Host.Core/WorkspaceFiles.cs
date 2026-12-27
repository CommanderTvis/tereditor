using System.Runtime.CompilerServices;
using System.Threading.Channels;

using Tereditor.Host.Abstractions;

namespace Tereditor.Host.Core;

public sealed partial class ProjectServices
{
    /// <summary>
    /// Watches the workspace open when enumeration starts. A batch is a nudge to read again, not data, so a duplicate costs one read
    /// and is never wrong. The first, empty one confirms the watchers run; past 100 paths a batch asks for a rescan instead.
    /// </summary>
    public async IAsyncEnumerable<WorkspaceFileChanges> WatchFilesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var directory = root;
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException($"Directory does not exist: {directory}");
        var signals = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var gate = new object();
        var rescan = false;
        var git = false;
        var lastChange = DateTime.UtcNow;
        void Changed(string? path)
        {
            lock (gate)
            {
                lastChange = DateTime.UtcNow;
                if (path is null || paths.Count >= 100) rescan = true;
                else paths.Add(path);
            }
            signals.Writer.TryWrite(true);
        }
        void Repository()
        {
            lock (gate)
            {
                lastChange = DateTime.UtcNow;
                git = true;
            }
            signals.Writer.TryWrite(true);
        }
        var told = true;
        var key = SubmoduleCheckouts.Key(directory);
        void CheckedOut(string moved)
        {
            if (moved != key) return;
            lock (gate)
            {
                lastChange = DateTime.UtcNow;
                told = false;
                // The files and Git folders of a finished check-out are read again as a whole.
                if (SubmoduleCheckouts.Status(directory) is { Running: false }) rescan = true;
            }
            signals.Writer.TryWrite(true);
        }
        // Subscriptions to one workspace share its watchers; each keeps its own coalescing window.
        var subscription = WorkspaceWatches.Subscribe(directory, Changed, git: Repository);
        // The digest the safety net compares against later (PrewarmWorkspaceAsync); taken after the watchers run.
        WorkspaceWatches.Verify(directory);
        var commonDirectory = ResolveGitDirectories(directory).CommonDirectory;
        // A fetch that moved this workspace's review target changed its diff without touching a file in it.
        void Moved(string common, string reference)
        {
            if (common == commonDirectory && state?.Current.DiffBase(directory) == reference) Repository();
        }
        BaseMoved += Moved;
        SubmoduleCheckouts.Changed += CheckedOut;
        try
        {
            // Re-read after registration to cover changes between the initial listing and subscription.
            lock (gate) told = true;
            yield return new([], Rescan: true) { Submodules = SubmoduleCheckouts.Status(directory) };
            while (await signals.Reader.WaitToReadAsync(cancellationToken))
            {
                var started = DateTime.UtcNow;
                while (true)
                {
                    await Task.Delay(50, cancellationToken);
                    DateTime last;
                    bool repository;
                    lock (gate) (last, repository) = (lastChange, git || rescan);
                    // A repository change settles sooner and waits at most half a second, so a commit shows while an agent
                    // keeps writing files; a rebase's burst of ref writes still arrives as a few batches, the last one final.
                    var (quiet, most) = repository ? (TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(500)) : (TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1));
                    if (DateTime.UtcNow - last >= quiet || DateTime.UtcNow - started >= most) break;
                }
                WorkspaceFileChanges change;
                lock (gate)
                {
                    while (signals.Reader.TryRead(out _)) { }
                    change = new(paths.ToArray(), GitChanged: git || rescan, Rescan: rescan) { Submodules = told ? null : SubmoduleCheckouts.Status(directory) };
                    told = true;
                    paths.Clear(); rescan = false; git = false;
                }
                yield return change;
            }
        }
        finally
        {
            BaseMoved -= Moved;
            SubmoduleCheckouts.Changed -= CheckedOut;
            subscription.Dispose();
        }
    }

    internal static (string? GitDirectory, string? CommonDirectory) ResolveGitDirectories(string directory)
    {
        try
        {
            var marker = Path.Combine(directory, ".git");
            if (Directory.Exists(marker)) return (marker, marker);
            if (!File.Exists(marker)) return (null, null);
            var text = File.ReadAllText(marker).Trim();
            if (!text.StartsWith("gitdir:", StringComparison.Ordinal)) return (null, null);
            var gitDirectory = Path.GetFullPath(text["gitdir:".Length..].Trim(), directory);
            var common = Path.Combine(gitDirectory, "commondir");
            var commonDirectory = File.Exists(common) ? Path.GetFullPath(File.ReadAllText(common).Trim(), gitDirectory) : gitDirectory;
            return (gitDirectory, commonDirectory);
        }
        catch (IOException) { return (null, null); }
        catch (UnauthorizedAccessException) { return (null, null); }
    }

    public ValueTask PrewarmWorkspaceAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var resolved = ProjectPaths.Resolve(path);
        WorkspaceWatches.Prewarm(resolved);
        // A client about to show the workspace, or one whose window took focus, also checks that no repository change went unseen.
        WorkspaceWatches.Verify(resolved);
        return ValueTask.CompletedTask;
    }
}