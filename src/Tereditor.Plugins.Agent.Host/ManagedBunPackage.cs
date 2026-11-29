using System.Diagnostics;
using System.Text.Json;

using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Agent.Host;

/// <summary>An agent's npm package at one exact version.</summary>
/// <param name="Name">The agent's name in messages.</param>
/// <param name="Package">The npm package.</param>
/// <param name="Version">The exact version.</param>
/// <param name="Integrity">The npm registry's <c>dist.integrity</c> of that version.</param>
/// <param name="Entry">The script Bun runs, as a path inside the package with forward slashes.</param>
internal sealed record PinnedPackage(string Name, string Package, string Version, string Integrity, string Entry);

/// <summary>What the pinned copy says now. <paramref name="ManagedVersion"/> is the pinned copy's version or an earlier pin's.</summary>
internal sealed record ManagedState(string InstalledVersion, string ManagedVersion, bool Installing, string Progress, string Error);

/// <summary>What the program that runs a pinned copy says and sets (<see cref="ManagedBunPackage.WriteProgram"/>).</summary>
/// <param name="Missing">The sentence printed while the checked copy or a needed file is missing.</param>
/// <param name="NoBun">The sentence printed while Bun is not there.</param>
internal sealed partial record BunProgram(string Missing, string NoBun)
{
    /// <summary>Files the program refuses to start without, besides the copy itself.</summary>
    public IReadOnlyList<string> Needed { get; init; } = [];

    /// <summary>Fixed variables exported after Bun's environment.</summary>
    public IReadOnlyList<(string Name, string Value)> Variables { get; init; } = [];

    /// <summary>The plugin's own POSIX shell lines, run just before Bun.</summary>
    public IReadOnlyList<string> PosixLines { get; init; } = [];

    /// <summary>The plugin's own Windows batch lines, run just before Bun.</summary>
    public IReadOnlyList<string> WindowsLines { get; init; } = [];

    /// <summary>A word quoted for a POSIX shell.</summary>
    public static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    public static bool IsVariable(string name) => VariableName().IsMatch(name);

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial System.Text.RegularExpressions.Regex VariableName();
}

/// <summary>
/// A pinned agent that tereditor downloads: the npm package at one exact version, installed with Bun into
/// <c>&lt;root&gt;/&lt;version&gt;</c> and run as <c>bun --bun &lt;entry&gt;</c> (the way <c>bunx --bun</c> would), never the one on PATH.
/// Bun's lock file must record the pinned integrity of the package before the copy counts as installed.
/// Only <see cref="EnsureAsync"/> downloads, and only a plugin's Download request may call it.
/// </summary>
internal class ManagedBunPackage(PinnedPackage pin, string root, Func<string, CancellationToken, Task<RuntimeResolution>> resolveBun)
{
    private const string Registry = "https://registry.npmjs.org/";
    private const string Marker = ".tereditor-verified";

    private readonly Lock gate = new();
    private Task? running;
    private CancellationTokenSource? cancel;
    private string progress = "";
    private string error = "";

    public string Name => pin.Name;

    public string Root => root;

    private string VersionDirectory => Path.Combine(root, pin.Version);

    /// <summary>The record of a checked download; a copy without it is not installed.</summary>
    protected string MarkerPath => Path.Combine(VersionDirectory, Marker);

    private string PackageDirectory(string install) => Path.Combine([install, "node_modules", .. pin.Package.Split('/')]);

    private string Script(string install) => Path.Combine([PackageDirectory(install), .. pin.Entry.Split('/')]);

    /// <summary>The script Bun runs.</summary>
    public string EntryPoint => Script(VersionDirectory);

    /// <summary>The installed version, or empty when the pinned copy is not downloaded or its record does not match the pin.</summary>
    public string InstalledVersion()
    {
        try
        {
            if (!File.Exists(EntryPoint) || File.ReadAllText(MarkerPath).Trim() != pin.Version + "\n" + pin.Integrity) return "";
            using var package = JsonDocument.Parse(File.ReadAllText(Path.Combine(PackageDirectory(VersionDirectory), "package.json")));
            return package.RootElement.TryGetProperty("version", out var version) && version.GetString() == pin.Version ? pin.Version : "";
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or JsonException) { return ""; }
    }

    /// <summary>What the last download failed with; empty when it did not fail or one runs.</summary>
    public string LastError
    {
        get { lock (gate) return running is { IsCompleted: false } ? "" : error; }
    }

    public bool Running
    {
        get { lock (gate) return running is { IsCompleted: false }; }
    }

    /// <summary>The pinned copy's version, a download that runs and a failure.</summary>
    public ManagedState State()
    {
        var installed = InstalledVersion();
        var found = installed.Length > 0 ? installed : OlderVersion();
        bool installing;
        string doing;
        lock (gate) (installing, doing) = (running is { IsCompleted: false }, progress);
        return new(installed, found, installing, installing ? doing : "", LastError);
    }

    /// <summary>The version of a copy downloaded for an earlier pin, which an update replaces; empty when none.</summary>
    private string OlderVersion()
    {
        try { return Directory.Exists(root) ? new DirectoryInfo(root).EnumerateDirectories().FirstOrDefault(directory => !directory.Name.StartsWith('.') && directory.Name != pin.Version)?.Name ?? "" : ""; }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { return ""; }
    }

    /// <summary>Starts the download unless one runs, and waits for it. The caller's token only stops the waiting; <see cref="Cancel"/> stops the download.</summary>
    public async Task EnsureAsync(string workspace, CancellationToken token)
    {
        if (InstalledVersion().Length > 0) return;
        Task job;
        lock (gate)
        {
            if (running is not { IsCompleted: false })
            {
                cancel?.Dispose();
                cancel = new CancellationTokenSource();
                error = "";
                progress = "Looking for Bun…";
                var source = cancel.Token;
                running = Task.Run(() => InstallAsync(workspace, source), CancellationToken.None);
            }
            job = running;
        }
        await job.WaitAsync(token);
    }

    public void Cancel()
    {
        lock (gate) cancel?.Cancel();
    }

    /// <summary>Deletes everything the download made.</summary>
    public void Remove()
    {
        Cancel();
        PluginDownloads.Purge(Downloads);
        lock (gate) error = "";
    }

    /// <summary>The folder next to the managed one (<c>&lt;root&gt;/../shim</c>) that holds the program in <c>bin</c> and any files it needs.</summary>
    public string ShimDirectory => Path.Combine(Path.GetDirectoryName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? root, "shim");

    /// <summary>The folder with the program alone.</summary>
    protected string ProgramDirectory => Path.Combine(ShimDirectory, "bin");

    /// <summary>
    /// The program a terminal's launch line starts (<see cref="WriteProgram"/>): it keeps the agent's own name, so other plugins' launch
    /// contributions still find their word. Forward slashes on Windows, where a line is not quoted for backslashes.
    /// </summary>
    public string ShimPath
    {
        get
        {
            var path = Path.Combine(ProgramDirectory, ProgramFile);
            return OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;
        }
    }

    private string ProgramFile => pin.Name.ToLowerInvariant() + (OperatingSystem.IsWindows() ? ".cmd" : "");

    /// <summary>
    /// Writes the program that runs the pinned copy on Bun (<c>bun --bun &lt;entry&gt; "$@"</c>) with Bun's environment, and a <c>.cmd</c> on Windows.
    /// After Bun's environment it exports <see cref="BunProgram.Variables"/>, then adds the plugin's own lines. It prints
    /// <see cref="BunProgram.Missing"/> and exits 1 while the checked copy or a needed file is missing, and <see cref="BunProgram.NoBun"/> when
    /// <paramref name="bun"/> is null (Bun is not there yet). The file is written atomically and only when its text changed, so a new pin or Bun
    /// path rewrites it. Returns <see cref="ShimPath"/>.
    /// </summary>
    protected string WriteProgram(RuntimeResolution? bun, BunProgram program)
    {
        var environment = bun?.Env.Where(pair => BunProgram.IsVariable(pair.Key)).ToArray() ?? [];
        var variables = program.Variables.Where(pair => BunProgram.IsVariable(pair.Name)).ToArray();
        string[] needed = [EntryPoint, MarkerPath, .. program.Needed];
        string text;
        if (OperatingSystem.IsWindows())
        {
            static string Cmd(string value) => value.Replace("%", "%%");
            var lines = new List<string> { "@echo off", "setlocal" };
            if (bun is { Available: true })
            {
                lines.AddRange(needed.Select(file => $"if not exist \"{file}\" goto missing"));
                lines.AddRange(environment.Select(pair => $"set \"{pair.Key}={Cmd(pair.Value)}\""));
                lines.AddRange(variables.Select(pair => $"set \"{pair.Name}={Cmd(pair.Value)}\""));
                lines.AddRange(program.WindowsLines);
                lines.Add($"\"{bun.Command}\" --bun \"{EntryPoint}\" %*");
                lines.Add("exit /b %errorlevel%");
                lines.Add(":missing");
                lines.Add($"echo {program.Missing} 1>&2");
            }
            else lines.Add($"echo {program.NoBun} 1>&2");
            lines.Add("exit /b 1");
            text = string.Join("\r\n", lines) + "\r\n";
        }
        else
        {
            var heading = $"#!/bin/sh\n# Written by tereditor: runs the pinned {pin.Name} on Bun.\n";
            text = bun is { Available: true }
                ? heading +
                  $"if {string.Join(" || ", needed.Select(file => $"[ ! -f {BunProgram.Quote(file)} ]"))}; then echo {BunProgram.Quote(program.Missing)} >&2; exit 1; fi\n" +
                  string.Concat(environment.Select(pair => $"export {pair.Key}={BunProgram.Quote(pair.Value)}\n")) +
                  string.Concat(variables.Select(pair => $"export {pair.Name}={BunProgram.Quote(pair.Value)}\n")) +
                  string.Concat(program.PosixLines.Select(line => line + "\n")) +
                  $"exec {BunProgram.Quote(bun.Command)} --bun {BunProgram.Quote(EntryPoint)} \"$@\"\n"
                : heading + $"echo {BunProgram.Quote(program.NoBun)} >&2\nexit 1\n";
        }
        OwnedFile.Write(Path.Combine(ProgramDirectory, ProgramFile), text,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        return ShimPath;
    }

    /// <summary>The folders <see cref="Remove"/> deletes.</summary>
    protected virtual IEnumerable<string> Downloads => [root];

    /// <summary>Called once a checked download is in place.</summary>
    protected virtual void Installed(RuntimeResolution bun) { }

    private void Say(string text)
    {
        lock (gate) progress = text;
    }

    private async Task InstallAsync(string workspace, CancellationToken token)
    {
        string? temporary = null;
        try
        {
            Directory.CreateDirectory(root);
            var bun = await resolveBun(workspace.Length > 0 ? workspace : root, token);
            if (!bun.Available) throw new InvalidOperationException(bun.Message);
            temporary = Path.Combine(root, ".installing-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temporary);
            File.WriteAllText(Path.Combine(temporary, "package.json"), "{\"name\":\"tereditor-" + pin.Name.ToLowerInvariant() + "\",\"private\":true,\"dependencies\":{\"" + pin.Package + "\":\"" + pin.Version + "\"}}");
            Say($"Downloading {pin.Name} {pin.Version}…");
            await RunBunAsync(bun, temporary, token);
            Say($"Checking {pin.Name}…");
            var lockFile = Path.Combine(temporary, "bun.lock");
            if (!File.Exists(lockFile)) throw new InvalidOperationException("Bun did not write a lock file, so the download could not be checked. Update Bun.");
            if (!File.ReadAllText(lockFile).Contains(pin.Integrity, StringComparison.Ordinal)) throw new InvalidOperationException($"The download of {pin.Name} {pin.Version} does not match the pinned checksum. It was deleted.");
            if (!File.Exists(Script(temporary))) throw new InvalidOperationException($"The download has no {pin.Name} program.");
            File.WriteAllText(Path.Combine(temporary, Marker), pin.Version + "\n" + pin.Integrity);
            if (Directory.Exists(VersionDirectory)) PluginDownloads.Purge([VersionDirectory]);
            Directory.Move(temporary, VersionDirectory);
            temporary = null;
            foreach (var other in new DirectoryInfo(root).EnumerateDirectories().Where(directory => directory.Name != pin.Version))
                PluginDownloads.Purge([other.FullName]);
            Installed(bun);
        }
        catch (OperationCanceledException)
        {
            lock (gate) error = "The download was canceled.";
            throw;
        }
        catch (Exception problem) when (problem is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            lock (gate) error = pin.Name + " could not be downloaded: " + problem.Message;
            throw;
        }
        finally
        {
            if (temporary is not null) { try { PluginDownloads.Purge([temporary]); } catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { } }
            Say("");
        }
    }

    private static async Task RunBunAsync(RuntimeResolution bun, string directory, CancellationToken token)
    {
        // The package's own install scripts never run, and a registry setting in the user's files cannot send the download elsewhere.
        var start = new ProcessStartInfo(bun.Command, ["install", "--ignore-scripts", "--no-progress", "--registry=" + Registry])
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var (name, value) in bun.Env) start.Environment[name] = value;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Bun could not be started.");
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromMinutes(10), token);
        }
        catch (Exception problem) when (problem is OperationCanceledException or TimeoutException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (problem is TimeoutException) throw new InvalidOperationException("Bun took too long.");
            throw;
        }
        await Task.WhenAll(output, errors);
        if (process.ExitCode != 0)
        {
            var lines = (errors.Result + "\n" + output.Result).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            throw new InvalidOperationException(lines.Length > 0 ? lines[^1] : $"Bun exited with code {process.ExitCode}.");
        }
    }
}