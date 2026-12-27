using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Host.Core;

/// <summary>
/// The PATH every tool the host looks for or starts runs with. An app started from the Dock, Finder, a desktop launcher or the Start
/// menu inherits a minimal PATH, not the one the user's shell builds, so <c>gh</c>, <c>go</c>, language servers and agent CLIs look
/// missing. In the background, never on the UI thread, this runs the user's shell as an interactive login shell once with a short
/// budget and reads the PATH it exports between two markers (on Windows it reads the registry's machine and user PATH instead), then merges it
/// with the PATH the app started with (its entries the shell lacks stay first), the folders the user added and the usual tool
/// folders that exist. The result becomes this
/// process's <c>PATH</c>, so every child and every lookup (<see cref="ExecutableSearch"/>) uses it. The shell's PATH is cached for
/// the next start, and resolved again on request, or when a lookup misses and the shell's start-up files changed.
/// Only PATH is taken: importing the whole login environment once gave a test process the developer's provider API keys, and
/// it spent real tokens.
/// </summary>
internal sealed class ToolPath
{
    /// <summary>How long the login shell may take; a slower one is killed and the usual folders are used.</summary>
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The longest list of added folders, and the longest folder, the host accepts.</summary>
    internal const int MaxExtra = 32, MaxExtraLength = 1024;

    /// <summary>Set for the probe's shell, so a slow start-up file can skip work while the host only reads PATH.</summary>
    internal const string ResolvingVariable = "TEREDITOR_RESOLVING_ENVIRONMENT";

    /// <summary>Whether composition roots start the shared resolver; the checks turn it off so no check runs the machine's real shell.</summary>
    internal static bool AutoStart { get; set; } = true;

    /// <summary>The process's resolver once a composition root started it.</summary>
    internal static ToolPath? Shared { get; private set; }

    private static readonly object SharedGate = new();

    internal sealed record Options
    {
        /// <summary>The shell to run; null is the terminals' login shell (<c>SHELL</c>, else zsh on macOS, else sh).</summary>
        public string? Shell { get; init; }
        public string Home { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        public TimeSpan Timeout { get; init; } = DefaultTimeout;
        /// <summary>The PATH the app started with; its entries the shell lacks come first in the merge, and the probe's shell inherits it.</summary>
        public string LaunchPath { get; init; } = Environment.GetEnvironmentVariable("PATH") ?? "";
        /// <summary>Where the shell's PATH is kept for the next start; null keeps none.</summary>
        public string? CacheFile { get; init; }
        public bool Windows { get; init; } = OperatingSystem.IsWindows();
        /// <summary>Reads the registry's PATH for a target on Windows.</summary>
        public Func<EnvironmentVariableTarget, string?> Registry { get; init; } = target => Environment.GetEnvironmentVariable("PATH", target);
        /// <summary>The usual tool folders; null is the platform's list (<see cref="WellKnown"/>). Only existing folders are used.</summary>
        public IReadOnlyList<string>? WellKnown { get; init; }
        /// <summary>The start-up files whose change makes a miss resolve again; null is the shell's usual list.</summary>
        public IReadOnlyList<string>? ConfigFiles { get; init; }
        /// <summary>Makes a merged PATH the process's; null applies nothing (checks).</summary>
        public Action<string>? Apply { get; init; }
        /// <summary>The shortest time between two looks at the start-up files after misses.</summary>
        public TimeSpan StaleCheckInterval { get; init; } = TimeSpan.FromSeconds(5);
    }

    private readonly Options options;
    private readonly SemaphoreSlim resolving = new(1, 1);
    private readonly object gate = new();
    private readonly TaskCompletionSource firstUsable = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string[] extra = [];
    private string shellPath = "";
    private string source = "process";
    private string problem = "";
    private string fingerprint = "";
    private HostToolPath status;
    private DateTime lastStaleCheck = DateTime.MinValue;
    private long published, applied;

    internal ToolPath(Options options)
    {
        this.options = options;
        Shell = options.Windows ? "" : options.Shell ?? PtyTerminalService.LoginShell();
        status = new(options.LaunchPath, source, Shell, "");
    }

    /// <summary>The shell the probe runs; empty on Windows.</summary>
    internal string Shell { get; }

    /// <summary>What Settings shows: the merged PATH, where its first part came from and what went wrong.</summary>
    internal HostToolPath Status { get { lock (gate) return status; } }

    /// <summary>Raised off the UI thread after each change of <see cref="Status"/>.</summary>
    internal event Action<HostToolPath>? Changed;

    /// <summary>Completes once a PATH better than the launch one is in place: the cached one, or the probe's result, or its failure.</summary>
    internal Task FirstUsable => firstUsable.Task;

    /// <summary>The shared resolver for the app's process, started in the background; later calls return it.</summary>
    internal static ToolPath StartShared(string? stateDirectory)
    {
        lock (SharedGate)
        {
            if (Shared is { } started) return started;
            var directory = stateDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tereditor");
            var resolver = new ToolPath(new()
            {
                CacheFile = Path.Combine(directory, "tool-path.json"),
                Apply = path => Environment.SetEnvironmentVariable("PATH", path),
            });
            Shared = resolver;
            ExecutableSearch.Pending(resolver.FirstUsable);
            ExecutableSearch.OnMiss(resolver.RefreshIfChangedAsync);
            _ = Task.Run(() => resolver.StartAsync(CancellationToken.None));
            return resolver;
        }
    }

    /// <summary>Applies the cached PATH at once when there is one, then resolves afresh.</summary>
    internal async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!options.Windows && ReadCache() is { } cached)
            {
                lock (gate) { if (source == "process") { shellPath = cached; source = "cache"; } }
                Publish();
                firstUsable.TrySetResult();
            }
            await ResolveAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { firstUsable.TrySetResult(); }
    }

    /// <summary>Sets the folders the user added (host state), merges again and applies the result.</summary>
    internal void SetExtra(IEnumerable<string> folders) => SetExtra(() => folders);

    /// <summary>
    /// The same for callers that run in the background: <paramref name="latest"/> is read under the lock, so of two calls in flight
    /// the one that ends last cannot put older folders back.
    /// </summary>
    internal void SetExtra(Func<IEnumerable<string>> latest)
    {
        lock (gate)
        {
            var next = NormalizeExtra(latest()) ?? [];
            if (next.SequenceEqual(extra)) return;
            extra = next;
        }
        Publish();
    }

    /// <summary>Runs the login shell (reads the registry on Windows) now and applies the merged result; one resolution at a time.</summary>
    internal async Task ResolveAsync(CancellationToken cancellationToken)
    {
        await resolving.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var print = await Task.Run(Fingerprint, cancellationToken).ConfigureAwait(false);
            var (path, from, failure) = options.Windows ? ReadRegistry() : await ProbeAsync(cancellationToken).ConfigureAwait(false);
            lock (gate)
            {
                fingerprint = print;
                problem = failure;
                if (path is not null) { shellPath = path; source = from; }
            }
            if (path is not null && !options.Windows) WriteCache(path);
            Publish();
        }
        finally
        {
            resolving.Release();
            firstUsable.TrySetResult();
        }
    }

    /// <summary>After a lookup missed: resolves again when the shell's start-up files (the registry on Windows) changed since the last resolution.</summary>
    internal async Task RefreshIfChangedAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var now = DateTime.UtcNow;
            if (now - lastStaleCheck < options.StaleCheckInterval) return;
            lastStaleCheck = now;
        }
        var current = await Task.Run(Fingerprint, cancellationToken).ConfigureAwait(false);
        string known;
        lock (gate) known = fingerprint;
        if (current != known) await ResolveAsync(cancellationToken).ConfigureAwait(false);
    }

    // Concurrent publications apply in the order they read the inputs: a slower, older one never overwrites a newer result.
    private void Publish()
    {
        string[] folders; string shell; string from; string failure; long sequence;
        lock (gate) { folders = extra; shell = shellPath; from = source; failure = problem; sequence = ++published; }
        var wellKnown = ExistingWellKnown();
        var merged = Merge(Split(shell), folders, wellKnown, Split(options.LaunchPath), options.Windows);
        var next = new HostToolPath(merged, from, Shell, failure);
        lock (gate)
        {
            if (sequence < applied) return;
            applied = sequence;
            options.Apply?.Invoke(merged);
            if (next == status) return;
            status = next;
        }
        Changed?.Invoke(next);
    }

    /// <summary>
    /// The merged PATH: the launch PATH's entries the shell (or registry) lacks, so whatever a terminal that started the app activated
    /// keeps precedence; then the shell's entries, the user's folders and the usual folders. Only absolute entries without NUL survive,
    /// each once (case-insensitively on Windows, ignoring a trailing separator).
    /// </summary>
    internal static string Merge(IEnumerable<string> shell, IEnumerable<string> extra, IEnumerable<string> wellKnown, IEnumerable<string> launch, bool windows)
    {
        var comparer = windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        string? Key(string entry)
        {
            var trimmed = entry.Trim();
            if (trimmed.Length == 0 || trimmed.Contains('\0') || !Absolute(trimmed, windows)) return null;
            var key = trimmed.TrimEnd('/', windows ? '\\' : '/');
            return key.Length == 0 ? trimmed : key;
        }
        var shellEntries = shell.ToArray();
        var fromShell = shellEntries.Select(Key).OfType<string>().ToHashSet(comparer);
        var seen = new HashSet<string>(comparer);
        var entries = new List<string>();
        foreach (var entry in launch.Where(entry => Key(entry) is { } key && !fromShell.Contains(key)).Concat(shellEntries).Concat(extra).Concat(wellKnown))
            if (Key(entry) is { } key && seen.Add(key)) entries.Add(entry.Trim());
        return string.Join(windows ? ';' : ':', entries);
    }

    /// <summary>The user's added folders in canonical form (trimmed, distinct, in order), or null when one is not an absolute folder path or there are too many.</summary>
    internal static string[]? NormalizeExtra(IEnumerable<string> folders)
    {
        var list = folders.Select(folder => folder.Trim()).Where(folder => folder.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        if (list.Length > MaxExtra) return null;
        foreach (var folder in list)
            if (folder.Length > MaxExtraLength || folder.Any(char.IsControl) || folder.Contains(Path.PathSeparator) || !Path.IsPathFullyQualified(folder)) return null;
        return list;
    }

    /// <summary>The stored form of the added folders: one per line.</summary>
    internal static string[] SplitExtra(string stored) => stored.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool Absolute(string entry, bool windows) =>
        windows ? entry.Length >= 3 && char.IsAsciiLetter(entry[0]) && entry[1] == ':' && entry[2] is '\\' or '/' || entry.StartsWith(@"\\", StringComparison.Ordinal)
            : entry.StartsWith('/');

    private string[] Split(string path) => path.Split(options.Windows ? ';' : ':', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Runs the shell as an interactive login shell in the home folder with stdin closed and no terminal, and returns the PATH it
    /// printed between two markers. Anything the start-up files print before or after, and a nonzero exit, are tolerated.
    /// </summary>
    private async Task<(string? Path, string Source, string Problem)> ProbeAsync(CancellationToken cancellationToken)
    {
        var name = Path.GetFileName(Shell);
        if (Shell.Length == 0 || !File.Exists(Shell)) return (null, "", $"The shell {Shell} was not found, so tools are searched in the usual folders.");
        var marker = "__tereditor_" + Guid.NewGuid().ToString("N") + "__";
        // printenv prints the exported PATH as children get it, joined by colons in every shell (fish's list included), so a
        // multi-line variable elsewhere in the environment cannot be mistaken for it.
        var command = $"command printf '%s' '{marker}'; command printenv PATH; command printf '%s' '{marker}'";
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["PATH"] = options.LaunchPath,
            [ResolvingVariable] = "1",
            ["TERM"] = "dumb",
            // The host's session token authorizes this process; a user's start-up file must never see it.
            ["TEREDITOR_TOKEN"] = null,
            [ShellEnvironmentHooks.DirectoryVariable] = null,
        };
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            if (entry.Key is string key && (key.StartsWith(ShellEnvironmentHooks.InitPrefix, StringComparison.Ordinal) || key.StartsWith("GHOSTTY_", StringComparison.Ordinal) ||
                key.StartsWith(ShellIntegration.VariablePrefix, StringComparison.Ordinal) || key == "TEREDITOR_USER_ZDOTDIR"))
                environment[key] = null;
        var directory = Directory.Exists(options.Home) ? options.Home : "/";
        // Interactive login first, as a terminal starts it; a shell whose interactive start-up fails or hangs without a terminal gets
        // one login-only try. csh and tcsh take -l only as their sole option and read their rc files anyway.
        string[][] attempts = name is "csh" or "tcsh" ? [["-i", "-c", command], ["-c", command]] : [["-l", "-i", "-c", command], ["-l", "-c", command]];
        string? first = null;
        foreach (var arguments in attempts)
        {
            string problem;
            try
            {
                var result = await ChildProcess.RunAsync(Shell, directory, arguments, options.Timeout, cancellationToken, environment).ConfigureAwait(false);
                if (Between(result.Output, marker) is { Length: > 0 } path) return (path, "shell", "");
                problem = $"Your login shell ({name}) exited with code {result.ExitCode} without printing its PATH, so tools are searched in the usual folders.";
            }
            catch (ChildProcess.ExpiredException)
            {
                problem = $"Your login shell ({name}) did not finish within {options.Timeout.TotalSeconds:0} s, so tools are searched in the usual folders. Check your shell start-up files.";
            }
            catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
            {
                return (null, "", $"Your login shell ({name}) could not start: {error.Message}");
            }
            first ??= problem;
        }
        return (null, "", first!);
    }

    /// <summary>What the shell printed between the first and the last <paramref name="marker"/>, without the final line break; null without both markers.</summary>
    internal static string? Between(string output, string marker)
    {
        var start = output.IndexOf(marker, StringComparison.Ordinal);
        var end = output.LastIndexOf(marker, StringComparison.Ordinal);
        if (start < 0 || end <= start) return null;
        return output[(start + marker.Length)..end].TrimEnd('\n', '\r');
    }

    /// <summary>The machine PATH then the user PATH from the registry, variables expanded: what a new Explorer window would give a program.</summary>
    private (string? Path, string Source, string Problem) ReadRegistry()
    {
        try
        {
            var machine = options.Registry(EnvironmentVariableTarget.Machine) ?? "";
            var user = options.Registry(EnvironmentVariableTarget.User) ?? "";
            var joined = Environment.ExpandEnvironmentVariables(string.Join(';', new[] { machine, user }.Where(part => part.Length > 0)));
            return joined.Length == 0 ? (null, "", "Windows has no PATH in the registry, so tools are searched in the usual folders.") : (joined, "registry", "");
        }
        catch (Exception error) when (error is System.Security.SecurityException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return (null, "", "The PATH in the Windows registry could not be read: " + error.Message);
        }
    }

    /// <summary>The usual tool folders of the platform, before checking which exist.</summary>
    internal IEnumerable<string> WellKnown()
    {
        if (options.WellKnown is { } given) return given;
        var home = options.Home;
        if (options.Windows)
        {
            static string Env(string name) => Environment.GetEnvironmentVariable(name) ?? "";
            return new[]
            {
                Path.Combine(Env("LOCALAPPDATA"), "Microsoft", "WinGet", "Links"), Path.Combine(Env("LOCALAPPDATA"), "mise", "shims"),
                Path.Combine(Env("APPDATA"), "npm"), Path.Combine(Env("ProgramFiles"), "Git", "cmd"), Path.Combine(Env("ProgramFiles"), "GitHub CLI"),
                Path.Combine(Env("ProgramFiles"), "Go", "bin"), Path.Combine(Env("ProgramFiles"), "nodejs"),
                Path.Combine(home, "scoop", "shims"), Path.Combine(home, ".cargo", "bin"), Path.Combine(home, "go", "bin"), Path.Combine(home, ".local", "bin"),
                Path.Combine(home, ".bun", "bin"), Path.Combine(home, ".dotnet", "tools"),
            };
        }
        var folders = new List<string>
        {
            "/opt/homebrew/bin", "/opt/homebrew/sbin", "/usr/local/bin", "/usr/local/sbin", "/home/linuxbrew/.linuxbrew/bin",
            Path.Combine(home, ".local", "bin"), Path.Combine(home, "bin"),
            Environment.GetEnvironmentVariable("GOPATH") is { Length: > 0 } gopath ? Path.Combine(gopath, "bin") : Path.Combine(home, "go", "bin"),
            Environment.GetEnvironmentVariable("CARGO_HOME") is { Length: > 0 } cargo ? Path.Combine(cargo, "bin") : Path.Combine(home, ".cargo", "bin"),
            Path.Combine(home, ".local", "share", "mise", "shims"), Path.Combine(home, ".asdf", "shims"), Path.Combine(home, ".volta", "bin"),
            Path.Combine(home, ".bun", "bin"), Path.Combine(home, ".deno", "bin"), Path.Combine(home, ".dotnet", "tools"),
            Path.Combine(home, ".pyenv", "shims"), Path.Combine(home, ".rbenv", "shims"), Path.Combine(home, "Library", "pnpm"),
            Path.Combine(home, ".local", "share", "pnpm"), Path.Combine(home, ".nix-profile", "bin"), "/nix/var/nix/profiles/default/bin",
            "/run/current-system/sw/bin", "/snap/bin", "/usr/bin", "/bin", "/usr/sbin", "/sbin",
        };
        try
        {
            // SDKMAN keeps one current version per candidate; nvm's newest installed Node stands in for its default.
            var sdkman = Path.Combine(home, ".sdkman", "candidates");
            if (Directory.Exists(sdkman)) folders.AddRange(Directory.GetDirectories(sdkman).Order(StringComparer.Ordinal).Select(candidate => Path.Combine(candidate, "current", "bin")));
            var nvm = Path.Combine(home, ".nvm", "versions", "node");
            if (Directory.Exists(nvm) && Directory.GetDirectories(nvm).Select(Path.GetFileName).OfType<string>()
                .Select(name => (Name: name, Version: Version.TryParse(name.TrimStart('v'), out var version) ? version : null))
                .Where(entry => entry.Version is not null).MaxBy(entry => entry.Version) is { Name: { } newest })
                folders.Add(Path.Combine(nvm, newest, "bin"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return folders;
    }

    private string[] ExistingWellKnown()
    {
        try { return WellKnown().Where(folder => folder.Length > 0 && Directory.Exists(folder)).ToArray(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>The start-up files of the usual shells, system and user, whose change can change the login PATH.</summary>
    private IEnumerable<string> ConfigFiles()
    {
        if (options.ConfigFiles is { } given) return given;
        var home = options.Home;
        var zdot = Environment.GetEnvironmentVariable("ZDOTDIR") is { Length: > 0 } configured ? configured : home;
        return
        [
            Path.Combine(zdot, ".zshenv"), Path.Combine(zdot, ".zprofile"), Path.Combine(zdot, ".zshrc"), Path.Combine(zdot, ".zlogin"),
            Path.Combine(home, ".bash_profile"), Path.Combine(home, ".bash_login"), Path.Combine(home, ".profile"), Path.Combine(home, ".bashrc"),
            Path.Combine(home, ".config", "fish", "config.fish"), Path.Combine(home, ".config", "fish", "conf.d"),
            "/etc/paths", "/etc/paths.d", "/etc/profile", "/etc/zshenv", "/etc/zprofile", "/etc/environment",
        ];
    }

    /// <summary>A cheap summary of the start-up files (size and time of each that exists), or of the registry's PATH on Windows.</summary>
    private string Fingerprint()
    {
        if (options.Windows)
        {
            try { return (options.Registry(EnvironmentVariableTarget.Machine) ?? "") + "\n" + (options.Registry(EnvironmentVariableTarget.User) ?? ""); }
            catch (Exception error) when (error is System.Security.SecurityException or IOException or UnauthorizedAccessException or PlatformNotSupportedException) { return ""; }
        }
        var text = new StringBuilder(Shell);
        foreach (var file in ConfigFiles())
        {
            try
            {
                FileSystemInfo info = Directory.Exists(file) ? new DirectoryInfo(file) : new FileInfo(file);
                if (!info.Exists) continue;
                text.Append('\n').Append(file).Append(' ').Append(info.LastWriteTimeUtc.Ticks).Append(' ').Append(info is FileInfo { Length: var length } ? length : 0);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return text.ToString();
    }

    private string? ReadCache()
    {
        if (options.CacheFile is not { } file) return null;
        try
        {
            if (!File.Exists(file)) return null;
            var cached = JsonSerializer.Deserialize(File.ReadAllText(file), ToolPathJson.Default.CachedToolPath);
            return cached is { Shell: { } shell, Path: { Length: > 0 } path } && shell == Shell ? path : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private void WriteCache(string path)
    {
        if (options.CacheFile is not { } file) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(new CachedToolPath(Shell, path), ToolPathJson.Default.CachedToolPath));
                File.Move(temporary, file, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}

internal sealed record CachedToolPath(string? Shell, string? Path);

[JsonSerializable(typeof(CachedToolPath))]
internal sealed partial class ToolPathJson : JsonSerializerContext;
/// <summary>For the app's own views: waits for the in-process host's tool PATH without reaching the plugin host API.</summary>
public static class ToolPathResolution
{
    /// <summary>Completes once the host has resolved the user's PATH, or failed to; at once when it is not resolving.</summary>
    /// <param name="cancellationToken">Stops the wait, not the resolution.</param>
    public static Task WhenResolvedAsync(CancellationToken cancellationToken = default) => ExecutableSearch.WhenResolvedAsync(cancellationToken);
}