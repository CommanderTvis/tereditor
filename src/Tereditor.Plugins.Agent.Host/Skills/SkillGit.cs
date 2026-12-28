using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.Agent.Host.Skills;

/// <summary>What git answered. <paramref name="Error"/> has no user names or passwords in it.</summary>
internal sealed record SkillGitResult(int ExitCode, byte[] Output, string Error)
{
    public bool Ok => ExitCode == 0;
}

/// <summary>
/// Downloads one commit of a repository that is not trusted. It fetches into a bare repository and never checks anything out, so no hook, filter,
/// submodule, LFS download or symbolic link of the repository can do anything: files are read as Git objects. Git asks no questions, so a
/// repository that needs a sign-in works only with the credentials git already has. The host's own <c>GitAsync</c> is not used, since it reports no progress.
/// </summary>
/// <param name="limits">The limits of a download.</param>
/// <param name="protocols">The transports git may use, for <c>GIT_ALLOW_PROTOCOL</c>. The checks add <c>file</c>.</param>
internal sealed partial class SkillGit(SkillLimits limits, string protocols = SkillGit.Protocols)
{
    public const string Protocols = "https:ssh";

    private static readonly string[] Options =
    [
        "-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null"), "-c", "core.fsmonitor=false", "-c", "submodule.recurse=false",
        "-c", "transfer.bundleURI=false", "-c", "gc.auto=0", "-c", "maintenance.auto=false"
    ];

    // A terminal's git variables would point this git at the project's repository, and the traces would write addresses and headers to the log.
    private static readonly string[] Removed =
    [
        "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_COMMON_DIR", "GIT_NAMESPACE",
        "GIT_TEMPLATE_DIR", "GIT_CURL_VERBOSE", "GIT_PREFIX", "GIT_SHALLOW_FILE"
    ];

    /// <summary>Fetches the first of the attempts that exists into <paramref name="folder"/>, an empty folder. Returns the commit and the folder the attempt names.</summary>
    public async Task<(string Commit, string Folder)> DownloadAsync(SkillSource source, string folder, Action<string> progress, CancellationToken cancellationToken)
    {
        if (await RunAsync(folder, ["init", "--quiet", "--bare", "--template=", "."], cancellationToken) is { Ok: false } failed)
            throw new InvalidOperationException("Git could not start the download: " + LastLine(failed.Error));
        var config = await File.ReadAllBytesAsync(Path.Combine(folder, "config"), cancellationToken);
        var batch = await AsksNothingOverSshAsync(folder, cancellationToken);
        using var time = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        time.CancelAfter(limits.DownloadTime);
        foreach (var (reference, place) in source.Attempts)
        {
            SkillGitResult fetched;
            try
            {
                fetched = await RunAsync(folder, ["fetch", "--depth", "1", "--no-tags", "--no-recurse-submodules", $"--filter=blob:limit={limits.FileBytes}", "--progress", "--", source.Url, reference.Length > 0 ? reference : "HEAD"],
                    time.Token, progress: progress, watched: folder, batchSsh: batch);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new InvalidOperationException("The download took too long and was stopped."); }
            if (!fetched.Ok)
            {
                if (NoSuchRef().IsMatch(fetched.Error)) continue;
                throw new InvalidOperationException(Explain(fetched.Error, source.Label));
            }
            // The fetch records the address as a place to get left-out files from; without it nothing later can reach the network.
            await File.WriteAllBytesAsync(Path.Combine(folder, "config"), config, cancellationToken);
            var commit = await RunAsync(folder, ["rev-parse", "--verify", "--quiet", "FETCH_HEAD^{commit}"], cancellationToken);
            if (!commit.Ok) throw new InvalidOperationException("The repository has no commit there.");
            return (Encoding.ASCII.GetString(commit.Output).Trim(), place);
        }
        throw new InvalidOperationException(source.Attempts is [{ Ref: "" }] ? $"{source.Label} is empty." : $"{source.Label} has no such branch, tag or commit.");
    }

    // ssh would otherwise ask for a passphrase or an unknown host on a terminal nobody sees. A command the user chose stays as it is.
    private async Task<bool> AsksNothingOverSshAsync(string folder, CancellationToken cancellationToken) =>
        Environment.GetEnvironmentVariable("GIT_SSH") is not { Length: > 0 } && Environment.GetEnvironmentVariable("GIT_SSH_COMMAND") is not { Length: > 0 }
        && !(await RunAsync(folder, ["config", "--get", "core.sshCommand"], cancellationToken)).Ok;

    /// <summary>Runs git in <paramref name="folder"/>. Canceling, passing <paramref name="limit"/> and growing past the download limit stop it and its children.</summary>
    public async Task<SkillGitResult> RunAsync(string folder, IReadOnlyList<string> arguments, CancellationToken cancellationToken, string input = "", int limit = 1 << 20,
        Action<string>? progress = null, string? watched = null, bool batchSsh = false)
    {
        var start = new ProcessStartInfo("git", [.. Options, .. arguments])
        {
            WorkingDirectory = folder,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var name in start.Environment.Keys.Where(name => Removed.Contains(name) || name.StartsWith("GIT_TRACE", StringComparison.Ordinal)).ToArray()) start.Environment.Remove(name);
        foreach (var (name, value) in new[]
        {
            ("GIT_DIR", "."), ("GIT_ALLOW_PROTOCOL", protocols), ("GIT_NO_LAZY_FETCH", "1"), ("GIT_TERMINAL_PROMPT", "0"), ("GIT_ASKPASS", ""), ("SSH_ASKPASS", ""),
            ("SSH_ASKPASS_REQUIRE", "never"), ("GCM_INTERACTIVE", "never"), ("GIT_OPTIONAL_LOCKS", "0"), ("LC_ALL", "C")
        }) start.Environment[name] = value;
        if (batchSsh) start.Environment["GIT_SSH_COMMAND"] = "ssh -oBatchMode=yes";

        Process process;
        try { process = Process.Start(start) ?? throw new InvalidOperationException("Git could not be started."); }
        catch (System.ComponentModel.Win32Exception) { throw new InvalidOperationException("Git was not found on the computer the project is on. Install Git and try again."); }
        using (process)
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            try
            {
                var errors = ErrorsAsync(process.StandardError, progress, stop.Token);
                var output = OutputAsync(process.StandardOutput.BaseStream, limit, stop.Token);
                var feed = FeedAsync(process, input, stop.Token);
                var ended = Task.WhenAll(errors, output, feed, process.WaitForExitAsync(stop.Token));
                while (watched is not null && await Task.WhenAny(ended, output, Task.Delay(250, stop.Token)) != ended)
                {
                    if (output.IsFaulted) break;
                    stop.Token.ThrowIfCancellationRequested();
                    if (Size(watched) > limits.DownloadBytes) throw new InvalidOperationException($"This repository is larger than {limits.DownloadBytes >> 20} MB. tereditor does not download it.");
                }
                // A pipe that failed (too much output) must not wait for a process that then waits for the pipe.
                await (await Task.WhenAny(ended, output));
                await ended;
                return new(process.ExitCode, await output, Redact(await errors));
            }
            catch
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception kill) when (kill is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                await stop.CancelAsync();
                // The folder can only be deleted once git let go of it.
                try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None); } catch (TimeoutException) { }
                throw;
            }
        }
    }

    private static async Task FeedAsync(Process process, string input, CancellationToken cancellationToken)
    {
        try
        {
            if (input.Length > 0) await process.StandardInput.WriteAsync(input.AsMemory(), cancellationToken);
            process.StandardInput.Close();
        }
        catch (IOException) { } // Git ended first; its exit code says why.
    }

    private static async Task<byte[]> OutputAsync(Stream stream, int limit, CancellationToken cancellationToken)
    {
        using var kept = new MemoryStream();
        var buffer = new byte[81920];
        while (await stream.ReadAsync(buffer, cancellationToken) is var read and > 0)
        {
            if (kept.Length + read > limit) throw new InvalidOperationException("This repository holds too many files.");
            kept.Write(buffer, 0, read);
        }
        return kept.ToArray();
    }

    // Progress lines end in a carriage return and replace each other; the rest is kept for the error text, bounded.
    private static async Task<string> ErrorsAsync(StreamReader reader, Action<string>? progress, CancellationToken cancellationToken)
    {
        var (kept, line, said, buffer) = (new StringBuilder(), new StringBuilder(), "", new char[1024]);
        void End()
        {
            var text = line.ToString();
            line.Clear();
            if (Percent().Match(text) is { Success: true } match)
            {
                var now = (match.Groups[1].Value switch { "Receiving objects" => "Downloading", "Resolving deltas" => "Unpacking", _ => "Preparing" }) + $"… {match.Groups[2].Value}%";
                if (now != said) progress?.Invoke(said = now);
            }
            else if (kept.Length < 16_000) kept.Append(text).Append('\n');
        }
        while (await reader.ReadAsync(buffer, cancellationToken) is var read and > 0)
            foreach (var character in buffer.AsSpan(0, read))
            {
                if (character is '\r' or '\n') End();
                else if (line.Length < 2000) line.Append(character);
            }
        End();
        return kept.ToString();
    }

    private static long Size(string folder)
    {
        try { return new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }).Sum(file => file.Length); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return 0; } // Git renames its files while it works.
    }

    /// <summary>Takes the user name and password out of every address: a setting of the user's git may put one there.</summary>
    internal static string Redact(string text) => UserInfo().Replace(text, "://");

    /// <summary>What went wrong, in words the user can act on.</summary>
    internal static string Explain(string error, string label)
    {
        bool Says(params string[] texts) => texts.Any(text => error.Contains(text, StringComparison.OrdinalIgnoreCase));
        if (Says("Host key verification failed")) return "ssh does not know this server yet. Connect to it once in a terminal, then try again.";
        if (Says("could not read Username", "terminal prompts disabled", "Authentication failed", "Permission denied", "Repository not found", "could not read Password", "access rights", "returned error: 40", "not found"))
            return $"{label} was not found, or git may not read it. Check the address. For a private repository, sign in to git in a terminal first.";
        if (Says("Could not resolve host", "Failed to connect", "Connection timed out", "Connection refused", "unable to access")) return $"The server of {label} did not answer. Check your connection.";
        if (Says("transport '", "not allowed")) return "tereditor downloads only over https or ssh, and your git settings lead somewhere else.";
        return "Git could not download the repository: " + LastLine(error);
    }

    private static string LastLine(string text) =>
        text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } lines ? (lines.LastOrDefault(line => line.StartsWith("fatal:", StringComparison.Ordinal)) ?? lines[^1]) : "it gave no reason.";

    [GeneratedRegex(@"(Counting objects|Compressing objects|Receiving objects|Resolving deltas):\s+(\d+)%")]
    private static partial Regex Percent();

    [GeneratedRegex(@"://[^/\s@']*@")]
    private static partial Regex UserInfo();

    [GeneratedRegex(@"couldn't find remote ref|not our ref|unadvertised object", RegexOptions.IgnoreCase)]
    private static partial Regex NoSuchRef();
}