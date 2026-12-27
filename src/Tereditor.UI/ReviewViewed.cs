using System.Security.Cryptography;
using System.Text;

using Tereditor.Host.Abstractions;

namespace Tereditor.UI;

/// <summary>A file marked Viewed and what it held then; null for a file that cannot be read.</summary>
internal sealed class ViewedFile
{
    internal readonly TaskCompletionSource<string?> Marked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal string? Content;
}

// A file stays Viewed only while it holds what it held when it was marked. The workspace watcher names the files to look at
// again; what they hold decides, so a save without a change keeps the mark.
public sealed partial class WorkbenchWindow
{
    /// <summary>Reads, in the background, what the newly marked files hold.</summary>
    private void NoteViewed(ChangesReviewState progress)
    {
        if (progress.Scope == "commit") return;
        foreach (var path in progress.ViewedFiles.Keys.Where(path => !progress.Viewed.Contains(path)).ToArray()) progress.ViewedFiles.Remove(path);
        var added = progress.Viewed.Where(path => !progress.ViewedFiles.ContainsKey(path)).Select(path => (Path: path, File: new ViewedFile())).ToArray();
        foreach (var (path, file) in added) progress.ViewedFiles[path] = file;
        if (added.Length > 0) _ = ReadAsync(host);

        async Task ReadAsync(IProjectServices session)
        {
            foreach (var (path, file) in added)
            {
                // A file unmarked meanwhile, or a window that closed, needs no read; whoever waits for it still goes on.
                if (!lifetime.IsCancellationRequested && progress.ViewedFiles.GetValueOrDefault(path) == file)
                    file.Content = await ViewedContentAsync(session, progress.Scope, path);
                file.Marked.SetResult(file.Content);
            }
        }
    }

    /// <summary>
    /// Takes the Viewed mark from files that changed since they were marked. <paramref name="paths"/> are the paths that changed on
    /// disk; null means that events may be lost, so every marked file is looked at.
    /// </summary>
    private async Task RecheckViewedAsync(long request, IReadOnlyCollection<string>? paths)
    {
        if (request != projectRequest || !WorkspaceMounted) return;
        var session = host;
        var owner = workspaceRoot + ":changes:";
        var changed = false;
        foreach (var (key, progress) in reviewStates.Where(pair => pair.Key.StartsWith(owner, StringComparison.Ordinal) && pair.Value.Scope != "commit").ToArray())
        {
            // The index changes without an event for the file.
            var all = paths is null || progress.Scope == "staged";
            foreach (var (path, file) in progress.ViewedFiles.Where(pair => all || paths!.Any(at => at == pair.Key || HostPaths.IsUnder(pair.Key, at))).ToArray())
            {
                await file.Marked.Task;
                var content = await ViewedContentAsync(session, progress.Scope, path);
                if (request != projectRequest || lifetime.IsCancellationRequested) return;
                if (progress.ViewedFiles.GetValueOrDefault(path) != file) continue;
                if (all && (content is null || file.Content is null)) { file.Content ??= content; continue; }
                if (content is not null && content == file.Content) continue;
                progress.ViewedFiles.Remove(path); progress.Viewed.Remove(path);
                changed = true;
            }
            if (changed && documentContent.GetValueOrDefault(key) is ChangesReviewPane pane) pane.UpdateProgress();
        }
        if (changed) UpdateActiveChangeRows();
    }

    private Task<string?> ViewedContentAsync(IProjectServices session, string scope, string path) => Task.Run(async () =>
    {
        try
        {
            if (scope == "staged") return Hash(await session.GetDiffAsync(path, scope, "", lifetime.Token));
            var file = await session.ReadFileAsync(path, lifetime.Token);
            return file.Info?.Sha256 ?? Hash(file.Text);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return "deleted"; }
        // Too large, a folder, or a host that went away: nothing says what the file holds.
        catch (Exception) { return null; }

        static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    });
}