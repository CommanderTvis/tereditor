namespace Tereditor.Plugins.Api.Host;

/// <summary>
/// The one <c>which</c> of the host: finds a program on the PATH tools run with. An app started from the Dock, Finder, a desktop
/// launcher or the Start menu does not get the PATH of the user's shell, so the host resolves the login shell's PATH (the Windows
/// registry's on Windows) in the background at start and makes it this process's <c>PATH</c>; every child inherits it.
/// A lookup made before that finishes may miss a tool that is there: <see cref="FindAsync"/> waits for it before it says no.
/// </summary>
public static class ExecutableSearch
{
    private static Task ready = Task.CompletedTask;
    private static Func<CancellationToken, Task>? missed;

    /// <summary>The PATH the host's tools run with: this process's <c>PATH</c>.</summary>
    public static string SearchPath => Environment.GetEnvironmentVariable("PATH") ?? "";

    /// <summary>Whether the host is still resolving the user's PATH, so a miss may not be final.</summary>
    public static bool Resolving => !Volatile.Read(ref ready).IsCompleted;

    /// <summary>
    /// The first executable file named <paramref name="name"/> in <paramref name="path"/> (<see cref="SearchPath"/> when null), or null.
    /// Empty and relative entries are skipped, so the working directory is never searched. On Windows the name may take an extension
    /// from <c>PATHEXT</c> (<c>.exe</c>, <c>.cmd</c>, <c>.bat</c>, <c>.com</c> when it is unset); elsewhere the file must be executable.
    /// A name with a directory part is returned as it is when it names an executable file. It reads the file system: call it off the UI thread.
    /// </summary>
    /// <param name="name">A program name such as <c>gh</c>, or a path.</param>
    /// <param name="path">A PATH value to search instead of the host's.</param>
    public static string? Find(string name, string? path = null)
    {
        if (name.Length == 0 || name.Contains('\0')) return null;
        var windows = OperatingSystem.IsWindows();
        var extensions = windows ? Extensions() : [""];
        try
        {
            if (name.Contains('/') || (windows && name.Contains('\\')))
                return extensions.Select(extension => name + extension).FirstOrDefault(Runnable);
            foreach (var directory in (path ?? SearchPath).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!Path.IsPathFullyQualified(directory)) continue;
                foreach (var extension in extensions)
                {
                    var candidate = Path.Combine(directory, name + extension);
                    if (Runnable(candidate)) return candidate;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        return null;
    }

    /// <summary>
    /// <see cref="Find"/> on the host's PATH, but a miss while the host is still resolving the user's PATH waits for it (on a first start
    /// without a cached PATH, at most two shell budgets of 5 s) and looks again, and a final miss lets the host notice a changed shell configuration for the next lookup.
    /// </summary>
    /// <param name="name">A program name such as <c>gh</c>, or a path.</param>
    /// <param name="cancellationToken">Stops the wait.</param>
    public static async Task<string?> FindAsync(string name, CancellationToken cancellationToken = default)
    {
        await WhenResolvedAsync(cancellationToken).ConfigureAwait(false);
        if (await Task.Run(() => Find(name), cancellationToken).ConfigureAwait(false) is { } found) return found;
        if (!RefreshesOnMiss) return null;
        await AfterMissAsync(cancellationToken).ConfigureAwait(false);
        return await Task.Run(() => Find(name), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Whether a final miss can make the host read the PATH again.</summary>
    internal static bool RefreshesOnMiss => Volatile.Read(ref missed) is not null;

    /// <summary>After a final miss: the host reads the PATH again when the shell's start-up files changed since it last did; at once otherwise.</summary>
    internal static Task AfterMissAsync(CancellationToken cancellationToken) => Volatile.Read(ref missed) is { } refresh ? refresh(cancellationToken) : Task.CompletedTask;

    /// <summary>Completes once the host has resolved the user's PATH, or failed to; at once when it is not resolving.</summary>
    /// <param name="cancellationToken">Stops the wait, not the resolution.</param>
    public static Task WhenResolvedAsync(CancellationToken cancellationToken = default) => Volatile.Read(ref ready).WaitAsync(cancellationToken);

    /// <summary>The host's resolution in progress; lookups that miss wait for it.</summary>
    internal static void Pending(Task resolution) => Volatile.Write(ref ready, resolution.ContinueWith(_ => { }, CancellationToken.None,
        TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default));

    /// <summary>What a final miss runs: the host re-resolves when the shell configuration changed since it last looked.</summary>
    internal static void OnMiss(Func<CancellationToken, Task>? refresh) => Volatile.Write(ref missed, refresh);

    private static string[] Extensions()
    {
        var listed = (Environment.GetEnvironmentVariable("PATHEXT") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(extension => extension.StartsWith('.') && extension.Length > 1).Select(extension => extension.ToLowerInvariant()).Distinct().ToArray();
        return [.. (listed.Length > 0 ? listed : [".com", ".exe", ".bat", ".cmd"]), ""];
    }

    private static bool Runnable(string candidate)
    {
        if (!File.Exists(candidate)) return false;
        if (OperatingSystem.IsWindows()) return true;
        return (File.GetUnixFileMode(candidate) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
    }
}