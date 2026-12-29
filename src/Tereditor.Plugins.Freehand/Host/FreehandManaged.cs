using System.Diagnostics;

using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Freehand.Host;

/// <summary>A program's exit code and output, or null when it could not start or did not finish in time.</summary>
internal sealed record FreehandRun(int ExitCode, string Output);

/// <summary>Runs a short program off the caller's thread with a time limit and kills its tree when the limit or the token ends it.</summary>
internal static class FreehandProcess
{
    public static async Task<FreehandRun?> RunAsync(string program, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env, TimeSpan limit,
        CancellationToken token, int? keep = null, Action<int>? started = null)
    {
        var start = new ProcessStartInfo(program, args) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var (name, value) in env) start.Environment[name] = value;
        Process? process;
        try { process = Process.Start(start); }
        catch (Exception problem) when (problem is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
        if (process is null) return null;
        using (process)
        {
            started?.Invoke(process.Id);
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try { await process.WaitForExitAsync(token).WaitAsync(limit, token); }
            catch (Exception problem) when (problem is OperationCanceledException or TimeoutException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                if (problem is OperationCanceledException) throw;
                return null;
            }
            await Task.WhenAll(output, errors);
            var text = await output + "\n" + await errors;
            return new(process.ExitCode, keep is { } most && text.Length > most ? text[^most..] : text);
        }
    }
}

/// <summary>
/// The pinned Freehand that tereditor downloads (<see cref="FreehandLaunch.PinnedVersion"/>), only after a click on Download. uv comes from Runtimes
/// for tooling (the user's pin, its own copy or PATH, downloaded without a second question, since the click asked for it). It installs the wheel at its pinned URL, which uv checks against
/// <see cref="FreehandLaunch.WheelSha256"/>, into <c>managed/&lt;version&gt;</c> with a Python it downloads there (<c>--managed-python</c>), so nothing
/// outside the folder is used later. Freehand does not pin its dependencies; uv resolves them as of <see cref="FreehandLaunch.ExcludeNewer"/>.
/// A copy counts once its marker file is written, after the program ran; a failed or canceled download deletes the folder.
/// </summary>
internal sealed class FreehandManaged(string root, Func<string, CancellationToken, Task<RuntimeResolution>> resolveUv, Action<RuntimeResolution, int>? track = null)
{
    private const string MarkerFile = ".tereditor-pin";
    private readonly Lock gate = new();
    private Task? running;
    private CancellationTokenSource? cancel;
    private string progress = "", error = "";

    /// <summary>Runs on the download's thread when it ends, however it ended.</summary>
    public Action? Finished { get; set; }

    private string VersionDirectory => Path.Combine(root, FreehandLaunch.PinnedVersion);
    public string ProgramPath => Path.Combine(VersionDirectory, "bin", FreehandLaunch.Executable);
    private string MarkerPath => Path.Combine(VersionDirectory, MarkerFile);

    /// <summary>uv for the download the user clicked: one that is there, else the pinned copy from Runtimes, which the same click allows. A failure is an unavailable answer.</summary>
    public static async Task<RuntimeResolution> ResolveUvAsync(IPluginHostContext context, string folder, CancellationToken token)
    {
        var uv = (await context.RuntimeStatusAsync(token)).FirstOrDefault(status => status.Kind == RuntimeKind.Uv);
        // With Runtimes off nothing is downloaded, and the resolution below says so.
        if (uv is { Source: null, Downloadable: true })
            try { await context.DownloadRuntimeAsync(RuntimeKind.Uv, token); }
            catch (Exception problem) when (problem is IOException or HttpRequestException or InvalidDataException or UnauthorizedAccessException)
            {
                return RuntimeResolution.Unavailable(RuntimeKind.Uv, "uv could not be downloaded: " + problem.Message);
            }
        return await context.ResolveRuntimeAsync(RuntimeKind.Uv, folder, token);
    }

    /// <summary>The version downloaded and checked: the pinned one, or empty.</summary>
    public string InstalledVersion()
    {
        try { return File.Exists(MarkerPath) && File.ReadAllText(MarkerPath).StartsWith(FreehandLaunch.PinnedVersion + "\n" + FreehandLaunch.WheelSha256, StringComparison.Ordinal) && File.Exists(ProgramPath) ? FreehandLaunch.PinnedVersion : ""; }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { return ""; }
    }

    public (bool Installing, string Progress, string Error) State()
    {
        lock (gate) return (running is { IsCompleted: false }, running is { IsCompleted: false } ? progress : "", error);
    }

    /// <summary>Starts the download unless one runs or the copy is there. It returns at once; <see cref="State"/> says how it goes.</summary>
    public void Start()
    {
        if (InstalledVersion().Length > 0) return;
        lock (gate)
        {
            if (running is { IsCompleted: false }) return;
            cancel?.Dispose();
            cancel = new CancellationTokenSource();
            (error, progress) = ("", "Looking for uv…");
            var token = cancel.Token;
            running = Task.Run(() => InstallAsync(token), CancellationToken.None);
        }
    }

    public void Cancel()
    {
        lock (gate) cancel?.Cancel();
    }

    /// <summary>Deletes everything the download made: the copy, its Python and uv's files there.</summary>
    public void Remove()
    {
        Cancel();
        PluginDownloads.Purge([root]);
        lock (gate) error = "";
    }

    private void Say(string text)
    {
        lock (gate) progress = text;
    }

    private async Task InstallAsync(CancellationToken token)
    {
        try
        {
            Directory.CreateDirectory(root);
            var uv = await resolveUv(root, token);
            if (!uv.Available) throw new InvalidOperationException(uv.Message);
            if (Directory.Exists(VersionDirectory)) PluginDownloads.Purge([VersionDirectory]);
            Directory.CreateDirectory(VersionDirectory);
            Say($"Downloading Freehand {FreehandLaunch.PinnedVersion} and Python {FreehandLaunch.Python}…");
            var env = new Dictionary<string, string>(uv.Env)
            {
                ["UV_TOOL_DIR"] = Path.Combine(VersionDirectory, "tools"),
                ["UV_TOOL_BIN_DIR"] = Path.Combine(VersionDirectory, "bin"),
                ["UV_PYTHON_INSTALL_DIR"] = Path.Combine(VersionDirectory, "python"),
                ["UV_PYTHON_BIN_DIR"] = Path.Combine(VersionDirectory, "python-bin"),
                // The user's uv settings and a project's pyproject.toml cannot change what is installed or where it comes from.
                ["UV_NO_CONFIG"] = "1"
            };
            var spec = $"{FreehandLaunch.Package} @ {FreehandLaunch.WheelUrl}#sha256={FreehandLaunch.WheelSha256}";
            // uv.Args is how Runtimes runs a tool ("tool run"); an install is its own command, so only the program is used. This command and
            // environment were run by hand with uv 0.11.32.
            string[] args = ["tool", "install", "--no-config", "--managed-python", "--python", FreehandLaunch.Python, "--exclude-newer", FreehandLaunch.ExcludeNewer,
                "--index-url", "https://pypi.org/simple", "--no-progress", spec];
            var result = await FreehandProcess.RunAsync(uv.Command, args, env, TimeSpan.FromMinutes(10), token, 4000, pid => track?.Invoke(uv, pid))
                ?? throw new InvalidOperationException("uv did not finish in time.");
            if (result.ExitCode != 0)
            {
                var lines = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var reason = lines.LastOrDefault(line => line.StartsWith("error", StringComparison.OrdinalIgnoreCase)) ?? lines.LastOrDefault() ?? $"uv exited with code {result.ExitCode}.";
                throw new InvalidOperationException($"uv could not install it ({reason}). Check your network, then press Download again. If it fails again, set uv in Runtimes or install Freehand yourself.");
            }
            Say("Checking Freehand…");
            var version = await FreehandProcess.RunAsync(ProgramPath, ["--version"], new Dictionary<string, string>(), TimeSpan.FromSeconds(30), token);
            if (version is not { ExitCode: 0 } || !version.Output.Contains(FreehandLaunch.PinnedVersion, StringComparison.Ordinal))
                throw new InvalidOperationException($"The downloaded Freehand did not report version {FreehandLaunch.PinnedVersion}.");
            File.WriteAllText(MarkerPath, FreehandLaunch.PinnedVersion + "\n" + FreehandLaunch.WheelSha256 + "\n");
            foreach (var other in new DirectoryInfo(root).EnumerateDirectories().Where(directory => directory.Name != FreehandLaunch.PinnedVersion))
                PluginDownloads.Purge([other.FullName]);
        }
        catch (Exception problem) when (problem is OperationCanceledException or InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            lock (gate) error = problem is OperationCanceledException ? "The download was canceled." : "Freehand could not be downloaded. " + problem.Message;
            try { PluginDownloads.Purge([VersionDirectory]); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
        finally
        {
            Say("");
            Finished?.Invoke();
        }
    }
}