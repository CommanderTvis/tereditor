using System.Diagnostics;

using Avalonia.Controls;
using Avalonia.LogicalTree;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Plugins.Api.Host;
using Tereditor.UI.Panels;

namespace Tereditor.Checks;

/// <summary>
/// <c>--tool-path</c>: an app started from the Dock gets a minimal PATH, so tools the user's shell finds looked missing ("gh was not found
/// on PATH", "Needs Go"). A fake login shell that prints a different PATH among noise from its start-up files, exits nonzero and must
/// never see the host's token stands in for the user's shell. The host takes its PATH, merges the added folders, the usual folders and
/// the launch PATH in that order, caches it, survives a shell that hangs or is missing, follows the Windows registry, shows the result in
/// host state, and lets a lookup made before the PATH arrives wait for it instead of failing.
/// </summary>
internal static class ToolPathChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static async Task Run(string root)
    {
        if (OperatingSystem.IsWindows()) { Console.WriteLine("SKIP tool path: the fake login shells are POSIX scripts"); return; }
        var directory = Path.Combine(root, "tool-path");
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        var home = Directory.CreateDirectory(Path.Combine(directory, "home")).FullName;
        var tools = Directory.CreateDirectory(Path.Combine(directory, "shell tools")).FullName;
        var wellKnown = Directory.CreateDirectory(Path.Combine(directory, "well-known")).FullName;
        var missingWellKnown = Path.Combine(directory, "well-known-missing");
        var extra = Directory.CreateDirectory(Path.Combine(directory, "extra")).FullName;
        Executable(Path.Combine(tools, "fake-gh"), "#!/bin/sh\necho fake-gh-ran\n");
        const string Launch = "/usr/bin:/bin";
        var log = Path.Combine(directory, "shell.log");
        var leak = Path.Combine(directory, "leak");
        var shell = Path.Combine(directory, "fake-zsh");
        // Noise before and after, a decoy PATH line and a multi-line variable outside the markers, a nonzero exit.
        Executable(shell, $$"""
            #!/bin/sh
            echo "Welcome! PATH=/decoy/bin"
            printf '%s\n' "$*" >> '{{log}}'
            [ -n "$TEREDITOR_TOKEN" ] && echo "$TEREDITOR_TOKEN" > '{{leak}}'
            echo "resolving=$TEREDITOR_RESOLVING_ENVIRONMENT" >> '{{log}}'
            PATH='{{tools}}:/usr/bin:/bin:/usr/bin'
            MULTI='first line
            PATH=/decoy/two'
            export PATH MULTI
            shift 3
            /bin/sh -c "$1"
            echo "logout noise PATH=/decoy/three"
            exit 3
            """);
        var previousToken = Environment.GetEnvironmentVariable("TEREDITOR_TOKEN");
        Environment.SetEnvironmentVariable("TEREDITOR_TOKEN", "tool-path-secret");
        try
        {
            var cache = Path.Combine(directory, "state", "tool-path.json");
            string? applied = null;
            var resolver = new ToolPath(Options(shell, home, cache, [wellKnown, missingWellKnown], path => applied = path));
            var started = Stopwatch.StartNew();
            await resolver.StartAsync(CancellationToken.None);
            var status = resolver.Status;
            Require(status.Source == "shell" && status.Problem.Length == 0 && status.Shell == shell, $"The login shell's PATH is used, though it printed noise and exited 3: {status}.");
            Require(status.Path == string.Join(':', tools, "/usr/bin", "/bin", wellKnown), $"The shell's PATH leads, then the usual folders that exist, then the launch PATH, each once: {status.Path}.");
            Require(applied == status.Path, "The merged PATH is applied to the process.");
            Require(resolver.FirstUsable.IsCompleted, "Lookups waiting for the PATH are released.");
            Require(ExecutableSearch.Find("fake-gh", status.Path) == Path.Combine(tools, "fake-gh") && ExecutableSearch.Find("fake-gh", Launch) is null,
                "A tool only the shell's PATH reaches is found on the merged PATH and missing from the launch PATH.");
            var lines = File.ReadAllLines(log);
            Require(lines[0].StartsWith("-l -i -c ", StringComparison.Ordinal) && lines.Contains("resolving=1"), "The shell runs as an interactive login shell and knows the host is only reading its PATH: " + string.Join(" | ", lines));
            Require(!File.Exists(leak), "The host's session token never reaches the user's start-up files.");
            Require(File.Exists(cache) && File.ReadAllText(cache).Contains("shell tools", StringComparison.Ordinal), "The shell's PATH is cached for the next start.");
            Require(started.Elapsed < TimeSpan.FromSeconds(5), "Resolving takes no longer than the shell.");

            resolver.SetExtra([extra, "relative/folder"]);
            Require(!resolver.Status.Path.Contains(extra, StringComparison.Ordinal), "A list with a relative folder is refused whole.");
            resolver.SetExtra([extra, extra + " "]);
            Require(resolver.Status.Path == string.Join(':', tools, "/usr/bin", "/bin", extra, wellKnown) && applied == resolver.Status.Path,
                $"An added folder comes after the shell's PATH and before the usual folders: {resolver.Status.Path}.");

            await Hanging(directory, home, cache, tools);
            await Failing(directory, home);
            await Terminal(home, shell, tools);
            await Registry();
            await State(shell, home, log);
            await EarlyLookup(tools);
            await ChangedStartupFiles(directory, home);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TEREDITOR_TOKEN", previousToken);
        }
        Console.WriteLine("PASS tool path: login shell PATH with noise, merge order, cache, timeout, missing shell, login-only retry, inherited entries first, registry, host state, early lookups, changed start-up files");
    }

    /// <summary>Settings › Host shows the PATH and where it came from, refuses a relative folder, saves added folders to the host and asks the shell again.</summary>
    internal static void Ui(string root)
    {
        if (OperatingSystem.IsWindows()) { Console.WriteLine("SKIP tool path settings: the fake login shell is a POSIX script"); return; }
        var directory = Path.Combine(root, "tool-path-ui");
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        var tools = Directory.CreateDirectory(Path.Combine(directory, "tools")).FullName;
        var log = Path.Combine(directory, "shell.log");
        var shell = Path.Combine(directory, "login-shell");
        Executable(shell, $"#!/bin/sh\necho run >> '{log}'\nPATH='{tools}:/usr/bin:/bin'; export PATH\nshift 3\n/bin/sh -c \"$1\"\n");
        var resolver = new ToolPath(Options(shell, directory, null, []));
        Task.Run(() => resolver.StartAsync(CancellationToken.None)).GetAwaiter().GetResult();
        using var app = new E2E.E2eWorkspace(Path.Combine(directory, "workspace"), openFiles: false);
        app.State!.AttachToolPath(resolver);
        var settings = new SettingsView(app.Window, () => { });
        app.Window.ShowInOverlay(settings);
        settings.ShowSection("Host");
        try
        {
            T Named<T>(string name) where T : Control => settings.GetLogicalDescendants().OfType<T>().Single(control => control.Name == name);
            string Shown() => Named<TextBox>("HostToolsPath").Text ?? "";
            E2E.E2eWorkspace.Until(() => Shown().Split('\n')[0] == tools && Named<TextBlock>("HostToolsSource").Text == "From your login shell (login-shell), then your extra folders and the usual tool folders.");
            Named<TextBox>("HostToolsExtra").Text = "/opt/one\nrelative/bin";
            app.Click(Named<Button>("HostToolsSave"));
            E2E.E2eWorkspace.Until(() => Named<TextBlock>("HostToolsHint").Text == "“relative/bin” is not a full folder path.");
            Require(app.State.Current.Settings.ExtraPath.Length == 0, "A relative folder is not sent to the host.");
            Named<TextBox>("HostToolsExtra").Text = "/opt/one\n  /opt/two \n";
            app.Click(Named<Button>("HostToolsSave"));
            E2E.E2eWorkspace.Until(() => app.State.Current.Settings.ExtraPath == "/opt/one\n/opt/two" && Shown().Contains("/bin\n/opt/one\n/opt/two", StringComparison.Ordinal));
            app.Click(Named<Button>("HostToolsRefresh"));
            E2E.E2eWorkspace.Until(() => File.ReadAllLines(log).Length == 2);
        }
        finally { settings.Close(); }
        Console.WriteLine("PASS tool path settings: Settings › Host shows the PATH and its source, refuses a relative folder, saves added folders and reads the shell again");
    }

    private static ToolPath.Options Options(string shell, string home, string? cache, IReadOnlyList<string> wellKnown, Action<string>? apply = null, TimeSpan? timeout = null) => new()
    {
        Shell = shell,
        Home = home,
        LaunchPath = "/usr/bin:/bin",
        CacheFile = cache,
        WellKnown = wellKnown,
        ConfigFiles = [],
        Apply = apply,
        Windows = false,
        Timeout = timeout ?? TimeSpan.FromSeconds(10),
    };

    // A shell whose start-up files hang is killed at the budget with what it started; the cached PATH from the last start stays in use.
    private static async Task Hanging(string directory, string home, string cache, string tools)
    {
        var shell = Path.Combine(directory, "hanging-shell");
        var pidFile = Path.Combine(directory, "hanging.pid");
        Executable(shell, $"#!/bin/sh\necho slow rc file\nsleep 30 &\necho $! > '{pidFile}'\nwait\n");
        var resolver = new ToolPath(Options(shell, home, cache, [], timeout: TimeSpan.FromSeconds(1)) with { Shell = shell });
        // The cache belongs to another shell, so it is not used for this one.
        var clock = Stopwatch.StartNew();
        await resolver.StartAsync(CancellationToken.None);
        Require(clock.Elapsed < TimeSpan.FromSeconds(4), $"A hanging shell is given up on at its budget, not waited for ({clock.Elapsed}).");
        Require(resolver.Status is { Source: "process" } hung && hung.Problem.Contains("did not finish within 1 s", StringComparison.Ordinal) && hung.Path == "/usr/bin:/bin",
            $"A hanging shell leaves the usual folders and the launch PATH, and says why: {resolver.Status}.");
        if (File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile).Trim(), out var pid))
            Require(Gone(pid), "What the hanging shell started is killed with it.");

        var shellOfCache = Path.Combine(directory, "fake-zsh");
        var cached = new ToolPath(Options(shellOfCache, home, cache, [], timeout: TimeSpan.FromSeconds(1)) with { Shell = shellOfCache });
        File.Move(shellOfCache, shellOfCache + ".away");
        try
        {
            await cached.StartAsync(CancellationToken.None);
            Require(cached.Status is { Source: "cache" } fromCache && fromCache.Path.StartsWith(tools + ":", StringComparison.Ordinal) && fromCache.Problem.Contains("was not found", StringComparison.Ordinal),
                $"The cached PATH of the same shell is used at once and kept when the shell cannot answer now: {cached.Status}.");
        }
        finally { File.Move(shellOfCache + ".away", shellOfCache); }
    }

    private static async Task Failing(string directory, string home)
    {
        var missing = new ToolPath(Options(Path.Combine(directory, "no-such-shell"), home, null, []));
        await missing.StartAsync(CancellationToken.None);
        Require(missing.Status is { Source: "process", Path: "/usr/bin:/bin" } none && none.Problem.Contains("was not found", StringComparison.Ordinal), $"A missing shell is reported, and the launch PATH stays: {missing.Status}.");
        var silent = Path.Combine(directory, "silent-shell");
        Executable(silent, "#!/bin/sh\necho 'zsh: command not found: compinit' >&2\nexit 1\n");
        var quiet = new ToolPath(Options(silent, home, null, []));
        await quiet.StartAsync(CancellationToken.None);
        Require(quiet.Status.Problem.Contains("exited with code 1 without printing its PATH", StringComparison.Ordinal), $"A shell that prints no PATH is reported: {quiet.Status}.");
        // An interactive start-up that fails without a terminal gets one login-only try.
        var picky = Path.Combine(directory, "picky-shell");
        Executable(picky, "#!/bin/sh\ncase \"$2\" in -i) echo 'no terminal' >&2; exit 1;; esac\nPATH='/picky/bin:/usr/bin:/bin'; export PATH\nshift 2\n/bin/sh -c \"$1\"\n");
        var retried = new ToolPath(Options(picky, home, null, []));
        await retried.StartAsync(CancellationToken.None);
        Require(retried.Status is { Source: "shell", Problem: "" } && retried.Status.Path.StartsWith("/picky/bin:", StringComparison.Ordinal), $"A login-only retry reads the PATH: {retried.Status}.");
    }

    // Started from a terminal, the app's PATH may hold what that terminal activated (a virtualenv): entries the login shell lacks keep precedence.
    private static async Task Terminal(string home, string shell, string tools)
    {
        var resolver = new ToolPath(Options(shell, home, null, []) with { LaunchPath = "/activated/venv/bin:/usr/bin" });
        await resolver.StartAsync(CancellationToken.None);
        Require(resolver.Status is { Source: "shell" } && resolver.Status.Path == string.Join(':', "/activated/venv/bin", tools, "/usr/bin", "/bin"),
            $"An inherited entry the login shell lacks stays first: {resolver.Status.Path}.");
    }

    // Windows reads the machine and then the user PATH from the registry: what a newly opened Explorer window would pass on.
    private static async Task Registry()
    {
        var resolver = new ToolPath(new()
        {
            Windows = true,
            Home = @"C:\Users\someone",
            LaunchPath = @"C:\Windows\system32;relative;C:\Old\bin",
            Registry = target => target == EnvironmentVariableTarget.Machine ? @"C:\Windows\system32;C:\Program Files\GitHub CLI\" : @"C:\Users\someone\go\bin",
            WellKnown = [],
            ConfigFiles = [],
        });
        await resolver.StartAsync(CancellationToken.None);
        Require(resolver.Status is { Source: "registry", Shell: "", Problem: "" } && resolver.Status.Path == @"C:\Old\bin;C:\Windows\system32;C:\Program Files\GitHub CLI\;C:\Users\someone\go\bin",
            $"The launch PATH's own entries, then the registry's PATH, without duplicates or relative entries: {resolver.Status.Path}.");
        Require(ToolPath.Merge([@"C:\Tools\"], [], [], [@"c:\tools"], windows: true) == @"C:\Tools\", "Windows entries compare without case and trailing separator.");
    }

    // Host state shows the PATH, the added folders are a validated host setting that reaches the resolver, and Refresh asks the shell again.
    private static async Task State(string shell, string home, string log)
    {
        var resolver = new ToolPath(Options(shell, home, null, []));
        await resolver.StartAsync(CancellationToken.None);
        var store = new HostStateStore(null);
        store.AttachToolPath(resolver);
        Require(store.Current.ToolPath == resolver.Status, "Host state shows the PATH in use.");
        await store.ChangeAsync([HostStateChange.Setting("extra-path", " /opt/one \n\n/opt/two\n/opt/one")]);
        Require(store.Current.Settings.ExtraPath == "/opt/one\n/opt/two", $"Added folders are stored one per line, trimmed and distinct: {store.Current.Settings.ExtraPath}.");
        Require(await Eventually(() => store.Current.ToolPath?.Path.Contains(":/opt/one:/opt/two", StringComparison.Ordinal) == true), $"Added folders reach the PATH and host state: {store.Current.ToolPath}.");
        // Attaching queues the same work with the folders of that moment (none); running after the change it once dropped them.
        store.ApplyToolFolders();
        Require(resolver.Status.Path.Contains(":/opt/one:/opt/two", StringComparison.Ordinal), $"A late run of queued work keeps the added folders: {resolver.Status}.");
        foreach (var refused in new[] { "relative/bin", "/ok\nbin", "/with\0nul" })
        {
            var threw = false;
            try { await store.ChangeAsync([HostStateChange.Setting("extra-path", refused)]); }
            catch (ArgumentException) { threw = true; }
            Require(threw, $"The folder list '{refused.Replace('\0', '0')}' is refused.");
        }
        var before = File.ReadAllLines(log).Count(line => line.StartsWith("-l", StringComparison.Ordinal));
        await store.ChangeAsync([HostStateChange.RefreshToolPath()]);
        Require(await Eventually(() => File.ReadAllLines(log).Count(line => line.StartsWith("-l", StringComparison.Ordinal)) == before + 1), "Refresh runs the login shell again.");
    }

    // A program looked for before the PATH arrives waits for it rather than failing: the root of "gh was not found on PATH" at start.
    private static async Task EarlyLookup(string tools)
    {
        var previous = Environment.GetEnvironmentVariable("PATH");
        var arrival = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Environment.SetEnvironmentVariable("PATH", "/usr/bin:/bin");
        ExecutableSearch.Pending(arrival.Task);
        try
        {
            Require(ExecutableSearch.Resolving, "The search knows the PATH is still being resolved.");
            var run = ChildProcess.RunAsync("fake-gh", tools, [], TimeSpan.FromSeconds(10), CancellationToken.None);
            var find = ExecutableSearch.FindAsync("fake-gh");
            await Task.Delay(200);
            Require(!run.IsCompleted && !find.IsCompleted, "A lookup that misses while the PATH is resolving waits.");
            Environment.SetEnvironmentVariable("PATH", tools + ":/usr/bin:/bin");
            arrival.SetResult();
            var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
            Require(result.ExitCode == 0 && result.Output.Trim() == "fake-gh-ran", "The waiting run starts the program once the PATH arrives.");
            Require(await find.WaitAsync(TimeSpan.FromSeconds(10)) == Path.Combine(tools, "fake-gh"), "The waiting lookup finds it.");
        }
        finally
        {
            ExecutableSearch.Pending(Task.CompletedTask);
            Environment.SetEnvironmentVariable("PATH", previous);
        }
        var threw = false;
        try { await ChildProcess.RunAsync("fake-gh-missing", tools, [], TimeSpan.FromSeconds(10), CancellationToken.None); }
        catch (System.ComponentModel.Win32Exception) { threw = true; }
        Require(threw, "Once resolved, a missing program fails at once.");
    }

    // A tool installed after start, with its folder added in a start-up file, is found by the next run that misses it: the host notices the
    // changed file and asks the shell again. Unchanged files cost no shell run.
    private static async Task ChangedStartupFiles(string directory, string home)
    {
        var rc = Path.Combine(home, ".zshrc");
        var installed = Directory.CreateDirectory(Path.Combine(directory, "installed later")).FullName;
        var runs = Path.Combine(directory, "rc-shell.log");
        var shell = Path.Combine(directory, "rc-shell");
        Executable(shell, $"#!/bin/sh\necho run >> '{runs}'\nPATH=/usr/bin:/bin\n. '{rc}'\nexport PATH\nshift 3\n/bin/sh -c \"$1\"\n");
        File.WriteAllText(rc, "# nothing yet\n");
        File.SetLastWriteTimeUtc(rc, DateTime.UtcNow.AddMinutes(-10));
        var previous = Environment.GetEnvironmentVariable("PATH");
        var resolver = new ToolPath(Options(shell, home, null, []) with { ConfigFiles = [rc], StaleCheckInterval = TimeSpan.Zero, Apply = path => Environment.SetEnvironmentVariable("PATH", path) });
        try
        {
            await resolver.StartAsync(CancellationToken.None);
            ExecutableSearch.OnMiss(resolver.RefreshIfChangedAsync);
            await resolver.RefreshIfChangedAsync(CancellationToken.None);
            Require(File.ReadAllLines(runs).Length == 1, "Unchanged start-up files do not run the shell again.");
            Executable(Path.Combine(installed, "fake-new"), "#!/bin/sh\necho fake-new-ran\n");
            File.WriteAllText(rc, $"PATH='{installed}':$PATH\n");
            var result = await ChildProcess.RunAsync("fake-new", directory, [], TimeSpan.FromSeconds(10), CancellationToken.None);
            Require(result.Output.Trim() == "fake-new-ran" && File.ReadAllLines(runs).Length == 2, "A run that misses a newly installed tool reads the changed start-up file's PATH and starts it.");
        }
        finally
        {
            ExecutableSearch.OnMiss(null);
            Environment.SetEnvironmentVariable("PATH", previous);
        }
    }

    private static async Task<bool> Eventually(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(20);
        }
        return condition();
    }

    private static bool Gone(int pid)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            // An orphan the container's init has not reaped yet is a zombie: it no longer runs.
            if (Posix.Kill(pid, 0) != 0) return true;
            try { if (File.ReadAllText($"/proc/{pid}/stat").Split(") ").LastOrDefault()?.StartsWith('Z') == true) return true; }
            catch (IOException) { }
            Thread.Sleep(20);
        }
        return false;
    }

    private static void Executable(string path, string text)
    {
        File.WriteAllText(path, text.Replace("\r\n", "\n"));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}