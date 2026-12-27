using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.AirContext.Host;

internal static partial class ContextOutput
{
    [GeneratedRegex("""(?i)(bearer\s+|["']?authorization["']?\s*[=:]\s*["']?(?:bearer\s+)?|["']?(?:[\w-]*(?:token|secret|password)|credential|api[-_]?key)["']?\s*[=:]\s*["']?)[^\s,}"']+""")]
    private static partial Regex Secrets();
    [GeneratedRegex(@"(https?://[^\s?]+)\?[^\s]+")]
    private static partial Regex UrlQueries();
    // The CLI has no documented message or exit code for a missing or expired sign-in, so this matches the phrases seen in its own log
    // (0.9.23.1883): "need to log in", and the 401 retry lines ("Token is expired", "HTTPStatusException$Unauthorized", "did not produce a client").
    // "could not be authenticat" (a prefix, so a cut-off copy still matches), "no session would issue" and "jbcontext log(in)" are the
    // workspace answer: "The selected workspace could not be authenticated: no session would issue a token ... Run `jbcontext login`".
    [GeneratedRegex(@"(?i)need to log in|not (?:authenticated|logged in|signed in)|could not be authenticat|no session would issue|jbcontext (?:log ?in|login)|authentication (?:required|failed)|(?:sign|log) ?in (?:again|required)|please (?:sign|log) ?in|(?:token|session|credentials?|login|sign-?in)\s+(?:is |has |have |was )?(?:expired|invalid|revoked)|expired (?:token|session|login)|\bunauthori[sz]ed\b|auth(?:entication)? refresh did not produce|\b401\b[^\n]{0,80}(?:token|expired|auth)|(?:token|expired|auth)[^\n]{0,80}\b401\b")]
    private static partial Regex LoginPhrases();
    [GeneratedRegex(@"(?i)expired|\b401\b|\bunauthori[sz]ed\b|refresh did not produce|invalid token|revoked|could not be authenticat|no session would issue")]
    private static partial Regex ExpiredPhrases();
    [GeneratedRegex(@"[\p{C}\s]+")]
    private static partial Regex Blank();
    internal static bool RequiresLogin(string text) => LoginPhrases().IsMatch(text);
    internal static bool IsExpired(string text) => ExpiredPhrases().IsMatch(text);
    /// <summary>The login exception for output that <see cref="RequiresLogin"/> matched, worded as expired when the output says so.</summary>
    internal static ContextLoginRequiredException Login(string text) => new(IsExpired(text));
    /// <summary>One line, redacted and cut to a length that fits a status line, for output tereditor does not recognize.</summary>
    internal static string Excerpt(string text, int limit = 200)
    {
        var line = Blank().Replace(Sanitize(text), " ").Trim();
        return line.Length > limit ? line[..limit].TrimEnd() + "…" : line;
    }
    internal static string Describe(string what, string text) => Excerpt(text) is { Length: > 0 } excerpt ? what + ": " + excerpt : what;
    internal static string Sanitize(string text) => UrlQueries().Replace(Secrets().Replace(text, "$1[redacted]"), "$1?[redacted]");
}

/// <summary>
/// Runs the user's JetBrains Context CLI for one workspace. It uses the user's own JetBrains account and index cache: a private
/// <c>-Duser.home</c> did not isolate the CLI's configuration, so no launch pretends to. tereditor never changes <c>HOME</c> or
/// <c>CODEX_HOME</c> and never runs <c>setup-agent</c>, <c>refresh-agents</c>, <c>remove-agent</c> or <c>upgrade</c>.
/// </summary>
/// <remarks>
/// <c>index</c> also registers the workspace on the CLI's watch list and starts its detached watch daemon, which outlives the job. Search sees
/// uncommitted changes through that daemon, so <c>JBCONTEXT_DISABLE_LOCAL_OVERLAY</c> is left alone. These facts and those at
/// <see cref="AutoUpdateVariable"/> come from reading the pinned 0.9.22.1774 macOS ARM64 binary, not from running it.
/// </remarks>
internal sealed class ContextRuntime(string executable, string workspace, Action<string> log, Func<CancellationToken, Task> authorize,
    Action<IDictionary<string, string?>>? hostEnvironment = null) : IContextRuntime
{
    /// <summary>
    /// The CLI's switch for its background self-update, set to <c>false</c> unless the host environment already has it, so the build that runs
    /// stays the one whose digest was checked. It outranks the CLI's own <c>updates.auto-update</c> setting, which is on by default. It does not
    /// cover the watch daemon: that hands over to the build <c>~/.jbcontext/bin/active-version.txt</c> names, which tereditor never checked.
    /// </summary>
    internal const string AutoUpdateVariable = "JBCONTEXT_AUTO_UPDATE";

    private ContextMcpConnection? mcp;
    private readonly SemaphoreSlim search = new(1);
    private readonly CancellationTokenSource lifetime = new();
    private JsonObject? searchSchema;
    private int disposed;

    // Every CLI process tereditor starts itself comes from here. The checks use hostEnvironment to stand in for the inherited one.
    private ProcessStartInfo Start(params string[] arguments)
    {
        var start = new ProcessStartInfo(executable) { WorkingDirectory = workspace, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        hostEnvironment?.Invoke(start.Environment);
        start.Environment.TryAdd(AutoUpdateVariable, "false");
        return start;
    }

    public async Task<string> PrepareLoginAsync(CancellationToken token)
    {
        await authorize(token);
        // The terminal runs this in the user's shell, whatever it is, so sh applies the same default to its environment.
        return "sh -c '" + AutoUpdateVariable + "=\"${" + AutoUpdateVariable + "-false}\" exec \"$0\" login' '" + executable.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    /// <summary>How long the sign-in started from Air Context may run before tereditor stops it. Checks shorten it.</summary>
    internal static TimeSpan SignInTimeout { get; set; } = TimeSpan.FromMinutes(2);

    // The CLI's own login, started without a shell and with its input closed, so it cannot wait for a prompt. Its output is kept for the
    // workspace's logs; the reply is its last line, redacted and short. A failing exit is a plain error with that line.
    // A pipe that a leftover child keeps open must not hold the reply: after five seconds its text so far is what there is.
    private static async Task<string> ReadBoundedAsync(Task<string> read)
    {
        try { return await read.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { return ""; }
    }

    public async Task<string> SignInAsync(CancellationToken token)
    {
        await authorize(token);
        var start = Start("login");
        start.RedirectStandardInput = true; start.RedirectStandardOutput = true; start.RedirectStandardError = true;
        Process process;
        try { process = Process.Start(start) ?? throw new IOException("The JetBrains Context command could not be started."); }
        catch (System.ComponentModel.Win32Exception) { throw new IOException("The JetBrains Context command could not be found. Check the CLI in the Air Context section."); }
        using (process)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token))
        {
            try
            {
                deadline.CancelAfter(SignInTimeout);
                process.StandardInput.Close();
                var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
                try { await process.WaitForExitAsync(deadline.Token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && !lifetime.IsCancellationRequested)
                {
                    throw new IOException("The JetBrains sign-in did not finish in time. Try Sign in again.");
                }
                var output = await ReadBoundedAsync(stdout);
                var error = await ReadBoundedAsync(stderr);
                var text = output + "\n" + error;
                log(ContextOutput.Sanitize(text));
                var last = (error.Trim().Length > 0 ? error : output).Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } lines ? lines[^1] : "";
                if (process.ExitCode != 0) throw new IOException(ContextOutput.Describe("The JetBrains sign-in exited with code " + process.ExitCode, last) + ". View this workspace's Context logs.");
                return ContextOutput.Excerpt(last);
            }
            finally
            {
                if (!process.HasExited) { try { process.Kill(true); } catch (InvalidOperationException) { } await process.WaitForExitAsync(CancellationToken.None); }
            }
        }
    }

    public async Task LogoutAsync(CancellationToken token)
    {
        await authorize(token);
        // A live MCP session holds the old login; the next search starts a fresh one.
        await search.WaitAsync(token);
        try { if (mcp is { } connection) { mcp = null; searchSchema = null; await connection.DisposeAsync(); } }
        finally { search.Release(); }
        await RunAsync(["logout"], TimeSpan.FromMinutes(1), token);
    }

    // A successful exit does not prove that every module is covered; the CLI's own status and search output say what is available.
    public async Task IndexAsync(CancellationToken token)
    {
        await authorize(token);
        await RunAsync(["index", "--project-path=" + workspace, "--json-output"], TimeSpan.FromMinutes(30), token, progress: true);
    }

    public async Task<string> StatusAsync(CancellationToken token)
    {
        await authorize(token);
        return await RunAsync(["status", "--project-path=" + workspace, "--json-output"], TimeSpan.FromMinutes(1), token);
    }

    public async Task<string> SearchAsync(string query, string path, int limit, CancellationToken token)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        var queryToken = operation.Token;
        await search.WaitAsync(queryToken);
        try
        {
            if (mcp is null)
            {
                await authorize(queryToken);
                queryToken.ThrowIfCancellationRequested();
                mcp = new(Start("mcp"), workspace, log);
                var tools = await mcp.InitializeAsync(queryToken);
                searchSchema = tools["tools"]?.AsArray().OfType<JsonObject>().SingleOrDefault(tool => tool["name"]?.ToString() == "code_search")?["inputSchema"] as JsonObject
                    ?? throw new IOException("This Context build does not advertise code_search.");
            }
            var properties = searchSchema?["properties"] as JsonObject ?? throw new IOException("Context code_search schema is missing.");
            var queryName = properties.ContainsKey("text") ? "text" : properties.ContainsKey("query") ? "query" : throw new IOException("Unsupported Context code_search query schema.");
            var args = new JsonObject { [queryName] = query };
            if (properties.ContainsKey("pathFilter")) args["pathFilter"] = path;
            else if (path != ".") throw new IOException("This Context build does not support path filters.");
            if (properties.ContainsKey("limit")) args["limit"] = limit;
            var result = await mcp.SearchAsync(args, queryToken);
            var content = result["content"]?.AsArray().OfType<JsonObject>().Where(item => item["type"]?.ToString() == "text").Select(item => item["text"]?.ToString() ?? "").ToArray()
                ?? throw new IOException("Context returned no text content.");
            if (result["isError"]?.GetValue<bool>() == true)
            {
                var reason = string.Join('\n', content);
                if (ContextOutput.RequiresLogin(reason)) throw ContextOutput.Login(reason);
                throw new IOException(ContextOutput.Describe("JetBrains Context reported an error", reason));
            }
            var text = string.Join('\n', content);
            return text.Length > 30_000 ? text[..30_000] + "\n[Output truncated; narrow the query or path filter.]" : text;
        }
        catch
        {
            if (mcp is { } failed) { mcp = null; searchSchema = null; await failed.DisposeAsync(); }
            throw;
        }
        finally { search.Release(); }
    }

    private async Task<string> RunAsync(string[] arguments, TimeSpan timeout, CancellationToken token, bool progress = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token); deadline.CancelAfter(timeout);
        var start = Start(arguments);
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        using var process = Process.Start(start) ?? throw new IOException("JetBrains Context did not start.");
        process.StandardInput.Close();
        using var stop = deadline.Token.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } });
        async Task<string> ReadAsync(StreamReader reader)
        {
            var output = new StringBuilder(); var pendingLog = new StringBuilder(); var buffer = new char[2048]; int count;
            while ((count = await reader.ReadAsync(buffer, deadline.Token)) > 0)
            {
                if (progress)
                {
                    pendingLog.Append(buffer, 0, count);
                    var lines = pendingLog.ToString().Split('\n');
                    foreach (var line in lines.SkipLast(1)) log(ContextOutput.Sanitize(line));
                    pendingLog.Clear(); pendingLog.Append(lines[^1]);
                }
                output.Append(buffer, 0, count);
                if (output.Length > 1_048_576) { if (!process.HasExited) process.Kill(true); throw new IOException("Context output exceeded 1 MiB."); }
            }
            if (progress && pendingLog.Length > 0) log(ContextOutput.Sanitize(pendingLog.ToString()));
            return output.ToString();
        }
        try
        {
            var stdout = ReadAsync(process.StandardOutput); var stderr = ReadAsync(process.StandardError);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(deadline.Token));
            var output = await stdout; var error = await stderr;
            var text = output + "\n" + error;
            // A successful exit is judged by what it printed; a failing one also by its error output (the CLI prints the 401 there).
            if (ContextOutput.RequiresLogin(process.ExitCode == 0 ? output : text)) throw ContextOutput.Login(process.ExitCode == 0 ? output : text);
            if (process.ExitCode != 0)
            {
                log(ContextOutput.Sanitize(text));
                var last = (error.Trim().Length > 0 ? error : output).Trim().Split('\n')[^1];
                throw new IOException(ContextOutput.Describe("JetBrains Context exited with code " + process.ExitCode, last) + ". View this workspace's Context logs.");
            }
            return ContextOutput.Sanitize(output.Length > 30_000 ? output[..30_000] + "\n[Output truncated.]" : output);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel();
        await search.WaitAsync();
        try { if (mcp is { } connection) await connection.DisposeAsync(); }
        finally { search.Release(); lifetime.Dispose(); }
    }
}

internal sealed class ContextLoginRequiredException(bool expired = false) : IOException(expired
    ? "Your JetBrains sign-in has expired. Sign in again from Settings › Code Intelligence."
    : "JetBrains Context requires login. Sign in from Settings › Code Intelligence.")
{
    internal bool Expired { get; } = expired;
}