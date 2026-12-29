using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Agent.Host;

/// <summary>How to run one program's sign-in. The arguments are fixed words: nothing the user types is ever one of them.</summary>
internal sealed record AgentSignInCommand(string Program, IReadOnlyList<string> Args, IReadOnlyDictionary<string, string> Environment)
{
    /// <summary>The program's prompt for a code, as it writes it; null for a program that asks for none.</summary>
    public string? CodePrompt { get; init; }

    /// <summary>The program shows a one-time code to type on its page.</summary>
    public bool ShowsPageCode { get; init; }
}

/// <summary>
/// Runs an agent program's own sign-in without a terminal, one at a time: reads the page and the code it prints, writes the code the user
/// sends to its standard input, and ends it on cancel, when nobody asks about it, or after its limit. The output is neither logged nor
/// kept after the end. The program keeps the login; nothing here reads it.
/// </summary>
internal sealed partial class AgentSignInFlows(Func<AgentSignInParams, AgentSignInCommand> command, Func<Task> signedIn) : IDisposable
{
    /// <summary>How long a sign-in lives when nobody asks about it: a view that is away on another tab does not ask.</summary>
    public TimeSpan Unasked { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The one-time codes of both programs live about this long.</summary>
    public TimeSpan Limit { get; init; } = TimeSpan.FromMinutes(15);

    private const int Kept = 32 * 1024;
    private readonly Lock gate = new();
    private Running? current;
    private bool disposed;

    private sealed class Running
    {
        public readonly string Id = Guid.NewGuid().ToString("N");
        public readonly CancellationTokenSource Cancel = new();
        public readonly StringBuilder Output = new(), Errors = new();
        public AgentSignIn State = null!;
        public Process? Process;
        public string Code = "";
        /// <summary>How much of <see cref="Errors"/> was written before the last code was sent.</summary>
        public int Seen = -1;
        public long Asked = System.Environment.TickCount64;
    }

    public async ValueTask<AgentSignIn> HandleAsync(AgentSignInParams request)
    {
        if (request.Action == AgentSignInParams.Start) return Start(request);
        Running? flow;
        lock (gate) flow = current;
        if (flow is null) return new(request.Id, request.Id.Length == 0 ? AgentSignIn.None : AgentSignIn.Canceled);
        if (request.Id.Length > 0 && request.Id != flow.Id) return new(request.Id, AgentSignIn.Canceled);
        lock (gate)
        {
            // A view that just came asks for what runs; a finished sign-in is nothing to show it.
            if (request.Id.Length == 0 && flow.State.Ended) return new("", AgentSignIn.None);
            flow.Asked = System.Environment.TickCount64;
        }
        if (request.Action == AgentSignInParams.Cancel) flow.Cancel.Cancel();
        else if (request.Action == AgentSignInParams.SendCode) await SendAsync(flow, request.Code);
        lock (gate) return flow.State;
    }

    private AgentSignIn Start(AgentSignInParams request)
    {
        var flow = new Running();
        flow.State = new(flow.Id, AgentSignIn.Working);
        lock (gate)
        {
            if (disposed) return new("", AgentSignIn.Canceled);
            current?.Cancel.Cancel();
            current = flow;
        }
        _ = Task.Run(() => RunAsync(flow, request));
        return flow.State;
    }

    private async Task SendAsync(Running flow, string typed)
    {
        var code = typed.Trim();
        if (code.Length is 0 or > 4096 || code.Any(char.IsControl)) return;
        Process? process;
        lock (gate)
        {
            process = flow.Process;
            if (process is null || !flow.State.AsksCode || flow.State.Ended) return;
            flow.Code = code;
            flow.Seen = flow.Errors.Length;
            flow.State = flow.State with { Message = "" };
        }
        try
        {
            await process.StandardInput.WriteLineAsync(code.AsMemory(), flow.Cancel.Token);
            await process.StandardInput.FlushAsync(flow.Cancel.Token);
        }
        // The program has just ended; its end says how it went.
        catch (Exception error) when (error is IOException or InvalidOperationException or ObjectDisposedException or OperationCanceledException) { }
    }

    private async Task RunAsync(Running flow, AgentSignInParams request)
    {
        string state = AgentSignIn.Failed, message = "";
        Process? process = null;
        try
        {
            var run = command(request);
            flow.Cancel.CancelAfter(Limit);
            var program = await ExecutableSearch.FindAsync(run.Program, flow.Cancel.Token) ?? throw new Win32Exception(2);
            var start = new ProcessStartInfo(program)
            {
                // The user's home: no project settings of a repository apply to a sign-in.
                WorkingDirectory = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile) is { Length: > 0 } home ? home : Path.GetTempPath(),
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                StandardInputEncoding = new UTF8Encoding(false),
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in run.Args) start.ArgumentList.Add(arg);
            foreach (var (name, value) in run.Environment) start.Environment[name] = value;
            flow.Cancel.Token.ThrowIfCancellationRequested();
            process = Process.Start(start) ?? throw new Win32Exception(2);
            lock (gate) flow.Process = process;
            var reading = Task.WhenAll(ReadAsync(flow, run, process.StandardOutput, flow.Output), ReadAsync(flow, run, process.StandardError, flow.Errors));
            using var watch = new Timer(_ =>
            {
                lock (gate) if (System.Environment.TickCount64 - flow.Asked <= Unasked.TotalMilliseconds) return;
                flow.Cancel.Cancel();
            }, null, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500));
            await process.WaitForExitAsync(flow.Cancel.Token);
            // A browser the program opened may hold the pipes, so the end does not wait for them for long.
            try { await reading.WaitAsync(TimeSpan.FromMilliseconds(500), CancellationToken.None); }
            catch (TimeoutException) { }
            if (process.ExitCode == 0) state = AgentSignIn.Done;
            else lock (gate) message = Reason(flow.Errors.ToString(), flow.Code);
        }
        catch (OperationCanceledException)
        {
            state = AgentSignIn.Canceled;
            if (process is not null)
            {
                Stop(process);
                // A kill returns before the program is gone. Until then it could still save a login that the read below would miss.
                try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (TimeoutException) { }
            }
        }
        catch (Exception error) when (error is Win32Exception) { message = "The program was not found or could not start. Check its launch command in Settings."; }
        catch (InvalidOperationException error) { message = error.Message; }
        // Also after a cancel: the program may have saved the login just before it was stopped.
        try { await signedIn(); }
        catch (Exception error) when (error is not OutOfMemoryException) { }
        lock (gate)
        {
            flow.State = new(flow.Id, state, state == AgentSignIn.Failed && message.Length == 0 ? "The sign-in did not finish. Try again." : message);
            flow.Process = null;
            flow.Code = "";
            flow.Output.Clear();
            flow.Errors.Clear();
        }
        process?.Dispose();
    }

    private async Task ReadAsync(Running flow, AgentSignInCommand run, StreamReader reader, StringBuilder into)
    {
        // By chunks: a prompt for a code ends without a line break.
        var buffer = new char[2048];
        try
        {
            while (await reader.ReadAsync(buffer) is var count and > 0)
                lock (gate)
                {
                    if (flow.State.Ended || into.Length + count > Kept) continue;
                    into.Append(buffer, 0, count);
                    Update(flow, run);
                }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    // Caller holds the gate.
    private static void Update(Running flow, AgentSignInCommand run)
    {
        var output = Plain(flow.Output.ToString());
        var errors = Plain(flow.Errors.ToString());
        // Whole lines only, so half an address or code is never shown.
        var lines = (output[..(output.LastIndexOf('\n') + 1)] + errors[..(errors.LastIndexOf('\n') + 1)]).Split('\n');
        var page = flow.State.Page.Length > 0 ? flow.State.Page : lines.Select(line => Address().Match(line).Value).FirstOrDefault(Usable) ?? "";
        var pageCode = run.ShowsPageCode ? lines.Select(line => OneTimeCode().Match(line.Trim()).Value).FirstOrDefault(code => code.Length > 0) ?? "" : "";
        var asks = run.CodePrompt is { } prompt && output.Contains(prompt, StringComparison.OrdinalIgnoreCase);
        if (page.Length == 0 || run.ShowsPageCode && pageCode.Length == 0) return;
        var said = flow.Seen >= 0 && flow.Errors.Length > flow.Seen ? Reason(flow.Errors.ToString()[flow.Seen..], flow.Code) : flow.State.Message;
        flow.State = new(flow.Id, AgentSignIn.Waiting, said) { Page = page, PageCode = pageCode, AsksCode = asks };
    }

    private static bool Usable(string address) => Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0;

    private static string Plain(string text) => Escapes().Replace(text, "").Replace("\r", "", StringComparison.Ordinal);

    /// <summary>The program's last complaint, without addresses and without the code the user sent.</summary>
    private static string Reason(string errors, string code)
    {
        var line = Plain(errors).Split('\n').Select(line => line.Trim()).LastOrDefault(line => line.Length > 0 && !line.StartsWith("WARNING", StringComparison.OrdinalIgnoreCase)) ?? "";
        if (code.Length > 0) line = line.Replace(code, "…", StringComparison.Ordinal);
        line = Address().Replace(line, "…");
        return line.Length > 300 ? line[..300] + "…" : line;
    }

    // Only the program and what it started under its own names: a browser it opened stays open.
    private static void Stop(Process process)
    {
        try
        {
            if (ProcessSnapshot.Capture() is not { } snapshot) { process.Kill(entireProcessTree: true); return; }
            var own = new List<int>();
            var next = new Queue<(int Pid, int Depth)>([(process.Id, 0)]);
            while (next.TryDequeue(out var item))
                foreach (var child in snapshot.ChildrenOf(item.Pid))
                {
                    if (snapshot.NameOf(child) is { } name && Helper().IsMatch(name)) own.Add(child);
                    if (item.Depth < ProcessSnapshot.MaxDescendantDepth) next.Enqueue((child, item.Depth + 1));
                }
            process.Kill();
            foreach (var pid in own)
                try { using var child = Process.GetProcessById(pid); child.Kill(); }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception) { }
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException) { }
    }

    public void Dispose()
    {
        Running? flow;
        lock (gate) { disposed = true; flow = current; }
        flow?.Cancel.Cancel();
    }

    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]|\x1B\][^\x07\x1B]*(\x07|\x1B\\)")]
    private static partial Regex Escapes();

    [GeneratedRegex(@"https?://[^\s""'<>]+")]
    private static partial Regex Address();

    [GeneratedRegex(@"^[A-Z0-9]{4,5}-[A-Z0-9]{4,6}$")]
    private static partial Regex OneTimeCode();

    [GeneratedRegex(@"^(claude|codex|node|bun)", RegexOptions.IgnoreCase)]
    private static partial Regex Helper();
}