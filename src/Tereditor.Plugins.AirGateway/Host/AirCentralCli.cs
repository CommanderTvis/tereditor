using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.AirGateway.Host;

/// <summary>Where the host looks for Central and the agents' configuration; checks point it at a fixture home.</summary>
internal sealed record AirEnvironment(string Home, string SearchPath, string? ClaudeDirectory = null, string? CodexDirectory = null)
{
    /// <summary>Checks only: loopback endpoints standing in for the fixed production table. Nothing outside the checks sets it.</summary>
    internal AirAccessEndpoints? TestEndpoints { get; init; }

    public static AirEnvironment Current() => new(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetEnvironmentVariable("PATH") ?? "",
        Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"), Environment.GetEnvironmentVariable("CODEX_HOME"));
}

/// <param name="Outcome">exited, launch-failed, timed-out or output-too-large.</param>
internal sealed record AirProcessResult(string Outcome, int ExitCode, string Stdout);

internal sealed record AirVersion(int Major, int Minor, int Patch)
{
    public string Text => $"{Major}.{Minor}.{Patch}";

    public static AirVersion? Parse(string output)
    {
        var match = Regex.Match(output.Trim(), @"^central\s+(\d+)\.(\d+)\.(\d+)(?:\s|$)", RegexOptions.CultureInvariant);
        if (!match.Success) return null;
        return int.TryParse(match.Groups[1].Value, out var major) && int.TryParse(match.Groups[2].Value, out var minor) && int.TryParse(match.Groups[3].Value, out var patch)
            ? new AirVersion(major, minor, patch) : null;
    }

    public int CompareTo(AirVersion other) => Major != other.Major ? Major.CompareTo(other.Major) : Minor != other.Minor ? Minor.CompareTo(other.Minor) : Patch.CompareTo(other.Patch);
}

/// <summary>
/// The adapter around the user's <c>central</c> binary, ported from the fork's <c>jbcentral</c> module: bounded
/// output, per-call timeouts, the version gate and the status-row parse. Its output is untrusted data: only the
/// version, the sign-in and proxy verdicts, the credits, the signed-in identity and sanitized access-source names ever leave this class.
/// It never passes <c>--accept-tos</c>, and <see cref="InstallCommand"/> is only shown, never run: both are the user's decisions.
/// </summary>
internal sealed partial class AirCentralCli(AirEnvironment environment)
{
    internal static readonly AirVersion Minimum = new(1, 4, 0);
    internal static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan ActionTimeout = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan UpdateTimeout = TimeSpan.FromMinutes(5);
    internal const int MaxOutput = 16 * 1024;
    internal const string InstallBase = "https://central-cli.labs.jb.gg";

    public AirEnvironment Environment { get; } = environment;

    public static string InstallCommand => RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
        ? $"irm {InstallBase}/install.ps1 | iex"
        : $"curl -fsSL {InstallBase}/install.sh | bash";

    private static string ExecutableName => RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "central.exe" : "central";

    /// <summary>The absolute path of <c>central</c> on the search path, else in <c>~/.local/bin</c>.</summary>
    public string? Locate()
    {
        foreach (var directory in Environment.SearchPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Path.IsPathRooted(directory)) continue;
            var candidate = Path.Combine(directory, ExecutableName);
            if (File.Exists(candidate)) return candidate;
        }
        var local = Path.Combine(Environment.Home, ".local", "bin", ExecutableName);
        return File.Exists(local) ? local : null;
    }

    private ProcessStartInfo Start(string executable, IReadOnlyList<string> arguments)
    {
        var start = new ProcessStartInfo(executable)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["HOME"] = Environment.Home;
        start.Environment["USERPROFILE"] = Environment.Home;
        return start;
    }

    public async Task<AirProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, bool capture, CancellationToken cancellationToken)
    {
        Process process;
        try { process = Process.Start(Start(executable, arguments)) ?? throw new InvalidOperationException(); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or IOException) { return new("launch-failed", -1, ""); }
        using (process)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            try
            {
                process.StandardInput.Close();
                var errors = Discard(process.StandardError, limit.Token);
                var output = await ReadBoundedAsync(process.StandardOutput, capture ? MaxOutput : 0, limit.Token);
                if (output is null) { Kill(process); return new("output-too-large", -1, ""); }
                await process.WaitForExitAsync(limit.Token);
                await errors;
                return new("exited", process.ExitCode, output);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                Kill(process);
                return new("timed-out", -1, "");
            }
            catch (OperationCanceledException) { Kill(process); throw; }
        }
    }

    /// <summary>Starts a long-lived command (sign-in opens a browser) and waits only <paramref name="grace"/> for it to fail fast.</summary>
    public async Task<(string Outcome, int ExitCode, Process? Running)> LaunchAsync(string executable, IReadOnlyList<string> arguments, TimeSpan grace, CancellationToken cancellationToken)
    {
        Process process;
        try { process = Process.Start(Start(executable, arguments)) ?? throw new InvalidOperationException(); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or IOException) { return ("launch-failed", -1, null); }
        process.StandardInput.Close();
        _ = Discard(process.StandardOutput, CancellationToken.None);
        _ = Discard(process.StandardError, CancellationToken.None);
        try { await process.WaitForExitAsync(cancellationToken).WaitAsync(grace, cancellationToken); }
        catch (TimeoutException) { return ("running", -1, process); }
        catch (OperationCanceledException) { Kill(process); process.Dispose(); throw; }
        var code = process.ExitCode;
        process.Dispose();
        return ("exited", code, null);
    }

    public static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(true); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private static async Task Discard(StreamReader reader, CancellationToken cancellationToken)
    {
        var buffer = new char[1024];
        try { while (await reader.ReadAsync(buffer.AsMemory(), cancellationToken) > 0) { } }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    private static async Task<string?> ReadBoundedAsync(StreamReader reader, int maxChars, CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        var buffer = new char[1024];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
        {
            if (text.Length + read > maxChars) return maxChars == 0 ? "" : null;
            text.Append(buffer, 0, read);
        }
        return text.ToString();
    }

    /// <summary>Reads the binary's version only; no sign-in state, no network.</summary>
    public async Task<AirCentral> InspectAsync(CancellationToken cancellationToken)
    {
        var path = Locate();
        var install = InstallCommand;
        if (path is null) return new("absent", "unknown", "unknown", install);
        var result = await RunAsync(path, ["--version"], VersionTimeout, true, cancellationToken);
        if (result.Outcome != "exited" || result.ExitCode != 0) return new("probe-failed", "unknown", "unknown", install, path);
        if (AirVersion.Parse(result.Stdout) is not { } version) return new("malformed-version", "unknown", "unknown", install, path);
        return new(version.CompareTo(Minimum) < 0 ? "outdated" : "supported", "unknown", "unknown", install, path, version.Text);
    }

    [GeneratedRegex("\u001b\\[[0-9;]*m")]
    private static partial Regex Ansi();

    /// <summary>The Auth and Proxy rows of <c>central status</c>; only a positively observed negative sets a flag. The format is the fork's, not checked against the real CLI.</summary>
    public static (string Auth, string Proxy) ParseStatus(string output)
    {
        string auth = "unknown", proxy = "unknown";
        foreach (var raw in Ansi().Replace(output, "").Split('\n'))
        {
            var line = Regex.Replace(raw, @"\s+", " ").Trim();
            if (Regex.Match(line, @"(?:^|\s)Auth\s+(\S.*)$") is { Success: true } authRow)
                auth = authRow.Groups[1].Value.Contains("not connected", StringComparison.Ordinal) ? "signed-out" : "connected";
            if (Regex.Match(line, @"(?:^|\s)Proxy\s+(\S.*)$") is { Success: true } proxyRow)
                proxy = proxyRow.Groups[1].Value == "stopped" ? "stopped" : "running";
        }
        return (auth, proxy);
    }

    public async Task<(string Auth, string Proxy)> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        var result = await RunAsync(path, ["status"], StatusTimeout, true, cancellationToken);
        return result is { Outcome: "exited", ExitCode: 0 } ? ParseStatus(result.Stdout) : ("unknown", "unknown");
    }

    /// <summary>
    /// The numbers of <c>central limit --json</c>: <c>tariffQuota.available</c> and <c>maximum</c> (numeric strings or numbers),
    /// else <c>maxDollars</c> less <c>usedDollars</c>; <c>topUpQuota.available</c> and <c>refillNext</c> when well-formed.
    /// Anything else in the output is dropped here (the identity is read separately by <see cref="ParseIdentity"/>). Malformed or non-finite values give <see langword="null"/>.
    /// </summary>
    public static AirCredits? ParseLimit(string output)
    {
        try
        {
            using var document = JsonDocument.Parse(output);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            var root = document.RootElement;
            double? remaining = null, total = null;
            if (root.TryGetProperty("tariffQuota", out var tariff) && tariff.ValueKind == JsonValueKind.Object)
            { remaining = Amount(tariff, "available"); total = Amount(tariff, "maximum"); }
            else if (Amount(root, "maxDollars") is { } max && Amount(root, "usedDollars") is { } used)
            { total = max; remaining = Math.Max(0, max - used); }
            if (remaining is not { } left || total is not { } size || size <= 0 || left > size) return null;
            var topUp = root.TryGetProperty("topUpQuota", out var top) && top.ValueKind == JsonValueKind.Object ? Amount(top, "available") ?? 0 : 0;
            long? refill = root.TryGetProperty("refillNext", out var next) && next.ValueKind == JsonValueKind.Number && next.TryGetInt64(out var millis) && millis > 0 ? millis : null;
            return new(left, size, topUp, refill);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The signed-in identity of <c>central limit --json</c> (<c>email</c>, <c>licenseName</c>), each only when a plain non-empty string; nothing is stored.</summary>
    public static (string? Email, string? License) ParseIdentity(string output)
    {
        try
        {
            using var document = JsonDocument.Parse(output);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return (null, null);
            string? Text(string name) => document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                && value.GetString() is { Length: > 0 and <= 200 } text && !text.Any(char.IsControl) ? text : null;
            return (Text("email"), Text("licenseName"));
        }
        catch (JsonException) { return (null, null); }
    }

    private static double? Amount(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value)) return null;
        double number;
        var ok = value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetDouble(out number),
            JsonValueKind.String => double.TryParse(value.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out number),
            _ => (number = 0) != 0
        };
        return ok && double.IsFinite(number) && number >= 0 ? number : null;
    }

    public async Task<AirCredits?> LimitAsync(string path, CancellationToken cancellationToken) => (await LimitReadAsync(path, cancellationToken)).Credits;

    /// <summary>One <c>central limit --json</c> run read for both the credits and the identity.</summary>
    public async Task<(AirCredits? Credits, string? Email, string? License)> LimitReadAsync(string path, CancellationToken cancellationToken)
    {
        var result = await RunAsync(path, ["limit", "--json"], StatusTimeout, true, cancellationToken);
        if (result is not { Outcome: "exited", ExitCode: 0 }) return (null, null, null);
        var (email, license) = ParseIdentity(result.Stdout);
        return (ParseLimit(result.Stdout), email, license);
    }

    [GeneratedRegex(@"\b((?:workspace|license):[A-Za-z0-9-]+(?::[A-Za-z0-9-]+)?)\b")]
    private static partial Regex SelectionId();

    public static bool IsSelectionId(string value) => SelectionId().Match(value) is { Success: true } match && match.Value == value;
}