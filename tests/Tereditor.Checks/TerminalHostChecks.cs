using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.Host.Protocol;
using Tereditor.Host.Remote;

namespace Tereditor.Checks;

// Host PTY sessions through the direct adapter and a real authenticated WebSocket RPC host.
internal static partial class TerminalHostChecks
{
    public static async Task Run(string root, bool watchReplayOnly = false)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
        {
            Console.WriteLine("SKIP host terminal checks: PTYs require macOS or Linux.");
            return;
        }
        var workspace = Path.Combine(root, "terminal host");
        Directory.CreateDirectory(workspace);
        // Keep the login shell but not the user's startup files, which can consume typed-ahead input.
        var startup = Path.Combine(root, "terminal-startup");
        Directory.CreateDirectory(startup);
        var previous = Environment.GetEnvironmentVariable("ZDOTDIR");
        var logname = Environment.GetEnvironmentVariable("LOGNAME");
        var home = Environment.GetEnvironmentVariable("HOME");
        Environment.SetEnvironmentVariable("ZDOTDIR", startup);
        // bash reads its startup files from HOME: a .bashrc that titles every prompt would replace the titles checked here.
        Environment.SetEnvironmentVariable("HOME", startup);
        // Without LOGNAME a login shell would ask getlogin(), which can read a stale utmpx record.
        Environment.SetEnvironmentVariable("LOGNAME", null);
        try
        {
            OuterIdentityIsStripped();
            await RunIsolated(root, workspace, watchReplayOnly);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ZDOTDIR", previous);
            Environment.SetEnvironmentVariable("LOGNAME", logname);
            Environment.SetEnvironmentVariable("HOME", home);
        }
    }

    // An outer tereditor's per-terminal status URLs are not inherited; the inner host's own contribution and a user's configuration stay.
    private static void OuterIdentityIsStripped()
    {
        string[] names = ["TEREDITOR_CODEX_STATUS_URL", "TEREDITOR_AGENT_STATUS_URL", "TEREDITOR_OMP_IDE_URL", "TEREDITOR_STATE_DIR"];
        var saved = names.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            foreach (var name in names) Environment.SetEnvironmentVariable(name, "outer");
            var inherited = PtyTerminalService.ShellEnvironment().OfType<string>().ToArray();
            Require(!inherited.Any(line => line.Contains("_STATUS_URL=", StringComparison.Ordinal) || line.Contains("_IDE_URL=", StringComparison.Ordinal)) && inherited.Contains("TEREDITOR_STATE_DIR=outer"),
                "An outer terminal's status and IDE URLs must not reach an inner host's terminals, while configuration variables stay.");
            var own = PtyTerminalService.ShellEnvironment(null, new Dictionary<string, string> { ["TEREDITOR_AGENT_STATUS_URL"] = "inner" }).OfType<string>();
            Require(own.Contains("TEREDITOR_AGENT_STATUS_URL=inner"), "The inner host's own contribution is applied after the strip.");
            // The instrumented native build starts the app with allocator stack logging; no terminal or child may inherit it.
            string[] malloc = ["MallocStackLogging", "MallocStackLoggingNoCompact"];
            var savedMalloc = malloc.Select(Environment.GetEnvironmentVariable).ToArray();
            try
            {
                foreach (var name in malloc) Environment.SetEnvironmentVariable(name, "1");
                Require(!PtyTerminalService.ShellEnvironment().OfType<string>().Any(line => line.StartsWith("MallocStack", StringComparison.Ordinal)),
                    "Allocator stack logging must not reach the app's terminals.");
                if (!OperatingSystem.IsWindows())
                {
                    var child = ChildProcess.RunAsync("/usr/bin/env", Environment.CurrentDirectory, [], TimeSpan.FromSeconds(10), CancellationToken.None).GetAwaiter().GetResult();
                    Require(!child.Output.Contains("MallocStack", StringComparison.Ordinal), "Allocator stack logging must not reach other child processes.");
                }
                _ = new HostStateStore(null);
                Require(Environment.GetEnvironmentVariable("MallocStackLogging") is null, "The host takes the stack-logging switches out of the process environment its children copy.");
            }
            finally { for (var i = 0; i < malloc.Length; i++) Environment.SetEnvironmentVariable(malloc[i], savedMalloc[i]); }
        }
        finally { for (var i = 0; i < names.Length; i++) Environment.SetEnvironmentVariable(names[i], saved[i]); }
    }

    private static async Task RunIsolated(string root, string workspace, bool watchReplayOnly)
    {
        if (watchReplayOnly)
        {
            await using var local = new PtyTerminalService();
            await LiveInputModes(new LocalTerminalAdapter(local), workspace, "local");
            await using var host = RemoteServer.Create(root, IPAddress.Loopback, 0, "watch-replay");
            await host.StartAsync();
            try
            {
                var endpoint = new Uri(host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
                using var remote = new RemoteTerminalAdapter(endpoint, "watch-replay");
                await LiveInputModes(remote, workspace, "remote");
            }
            finally { await host.StopAsync(); }
            return;
        }
        TerminalReplayChecks.Run();
        await ShutdownEndsTrees(root, workspace);
        await using (var local = new PtyTerminalService())
        {
            await Exercise(new LocalTerminalAdapter(local), workspace, "local");
            await Sessions(new LocalTerminalAdapter(local), workspace, "local");
            await Yielding(new LocalTerminalAdapter(local), workspace, "local");
            await Watching(new LocalTerminalAdapter(local), workspace, "local");
            await LiveInputModes(new LocalTerminalAdapter(local), workspace, "local");
            await Programs(new LocalTerminalAdapter(local), workspace, "local");
            await PasswordInput(new LocalTerminalAdapter(local), workspace, "local");
            var state = new HostStateStore(null) { Terminals = local };
            await ProjectClosure(new LocalTerminalAdapter(local), new LocalStateAdapter(state), workspace, "local", state);
            TitleScanner();
            await ProgramTitles(new LocalTerminalAdapter(local), new LocalStateAdapter(state), state, workspace, "local");
        }

        await RevivalLocal(root, workspace);
        await RevivalRemote(root, workspace);
        RevivalRecorder();
        await Limits(root, workspace);
        await Backpressure(root, workspace);
        await Catalog(root, workspace);
        await Signals(root, workspace);
        await ReplaySize(root, workspace);
        await ExitClosesTab(root, workspace);
        await FinalOutputSurvivesIdlePoll(workspace);

        await using var app = RemoteServer.Create(root, IPAddress.Loopback, 0, "terminal-token");
        await app.StartAsync();
        try
        {
            var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            using (var remote = new RemoteTerminalAdapter(address, "terminal-token"))
            {
                await Exercise(remote, workspace, "remote");
                await Sessions(remote, workspace, "remote");
                await Yielding(remote, workspace, "remote");
                await Watching(remote, workspace, "remote");
                await LiveInputModes(remote, workspace, "remote");
                await Programs(remote, workspace, "remote");
                await PasswordInput(remote, workspace, "remote");
                using var state = new RemoteStateAdapter(address, "terminal-token");
                await ProjectClosure(remote, state, workspace, "remote");
                await ProgramTitles(remote, state, (HostStateStore)app.Services.GetRequiredService<IHostStateService>(), workspace, "remote");
            }
            await Reconnects(address, workspace);
            // blueprint_check comes from the Blueprint builtin, which is off by default.
            E2E.E2eWorkspace.EnableOptionalPlugins(app.Services.GetRequiredService<IHostStateService>());
            await Mcp(address, workspace);
            using var rejected = new RemoteTerminalAdapter(address, "wrong-token");
            try
            {
                await using var session = await rejected.AttachAsync(new("rejected", workspace, "client"));
                throw new InvalidOperationException("The remote terminal accepted a bad token.");
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.Unauthenticated) { }
            try
            {
                await rejected.IsBusyAsync("rejected");
                throw new InvalidOperationException("The remote terminal busy query accepted a bad token.");
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.Unauthenticated) { }
        }
        finally { await app.StopAsync(); }
        Console.WriteLine("PASS host terminals: local/remote PTY echo, worktree root, controlling tty, UTF-8, resize, user identity from the uid, busy foreground, exit status, detach and close, start failure and auth rejection");
    }

    private static async Task<(ITerminalSession Session, Screen Screen)> Open(ITerminalService terminals, string id, string workspace)
    {
        var session = await terminals.AttachAsync(new(id, workspace, "client", 100, 30));
        return (session, new Screen(session));
    }

    // A terminal started with a program runs it through the login shell without typing it, shows a failing exit
    // status, then leaves an interactive shell in the same directory. A program on an attach that joins an existing
    // session is ignored.
    private static async Task Programs(ITerminalService terminals, string workspace, string mode)
    {
        var id = "program-" + Guid.NewGuid().ToString("N");
        var session = await terminals.AttachAsync(new(id, workspace, "client", 100, 30) { Program = "printf 'PRO%sRAM_%s_\\n' G ran; sh -c 'exit 3'" });
        var screen = new Screen(session);
        try
        {
            Require(session.Created && session.Prefill is null, mode + " a program is not handed to the client to type");
            await screen.WaitFor("PROGRAM_ran_", mode + " program");
            await screen.WaitFor("[exited with status 3]", mode + " program exit status");
            await screen.Run($"[ \"$PWD\" -ef '{workspace}' ] && printf 'AFTER_%s_\\n' SHELL");
            await screen.WaitFor("AFTER_SHELL_", mode + " interactive shell in the program's directory");
            Require(!screen.Text.Contains("PRO%sRAM", StringComparison.Ordinal), mode + " the program line never reaches the terminal as typed input: " + screen.Text);
            var joined = await terminals.AttachAsync(new(id, workspace, "client", 100, 30) { Program = "printf 'NEVER_%s_\\n' RUN" });
            var again = new Screen(joined);
            await again.Run("printf 'JOINED_%s_\\n' OK");
            await again.WaitFor("JOINED_OK_", mode + " joined session");
            Require(!again.Text.Contains("NEVER_RUN_", StringComparison.Ordinal), mode + " joining a running session never runs its program");
            await joined.DisposeAsync();
            Console.WriteLine($"PASS host terminal programs ({mode}): a program runs through the login shell without being typed, a failing status shows, an interactive shell follows in its directory, and joining never reruns it");
        }
        finally
        {
            await session.DisposeAsync();
            await terminals.CloseAsync(id);
        }
    }

    private static async Task RevivalLocal(string root, string workspace)
    {
        var directory = Path.Combine(root, "revival-local");
        var id = "revive-" + Guid.NewGuid().ToString("N");
        var closed = "closed-" + Guid.NewGuid().ToString("N");
        var absent = Path.Combine(workspace, "revival-absent");
        await using (var first = new PtyTerminalService(recordingsDirectory: directory))
        {
            var (session, screen) = await Open(first, id, workspace);
            await screen.Run("printf '\\033[6n\\033]10;?\\007\\033[?u\\033[c'; printf 'MARK_%s\\n' ONE");
            await screen.WaitFor("MARK_ONE", "revival");
            await screen.Run("printf '\\033[?%s' 1049h; printf 'ALT_%s' HIDDEN; printf '\\033[?%s' 1000h; printf '\\033[?%s' 1049l; printf '\\033[?%s' 1000l; printf 'MARK_%s\\n' TWO");
            await screen.WaitFor("MARK_TWO", "revival");
            var (_, other) = await Open(first, closed, workspace);
            await other.Run("printf 'GONE_%s\\n' X");
            await other.WaitFor("GONE_X", "revival");
            await first.CloseAsync(closed);
            await session.DisposeAsync();
        }
        Require(!Directory.EnumerateFiles(directory).Any(file => Path.GetFileName(file).StartsWith(Convert.ToHexString(Encoding.UTF8.GetBytes(closed)), StringComparison.Ordinal)),
            "Closing a tab must remove its recording.");
        Require(Directory.EnumerateFiles(directory, "*.rec").Count() == 1, "Only the open tab should leave a recording.");

        // A failed spawn keeps the recording for the retry.
        await using (var second = new PtyTerminalService(recordingsDirectory: directory))
        {
            try { await second.AttachAsync(new(id, absent, "client")); throw new InvalidOperationException("A terminal started in a missing folder."); }
            catch (IOException) { }
            var (session, screen) = await Open(second, id, workspace);
            Require(session.Created, "A revived tab starts a new shell.");
            var text = screen.Replay;
            Require(text.Contains("MARK_ONE", StringComparison.Ordinal) && text.Contains("MARK_TWO", StringComparison.Ordinal), "The revived replay lacks the recorded output: " + text);
            Require(!text.Contains("\x1b[6n", StringComparison.Ordinal) && !text.Contains("\x1b]10;?", StringComparison.Ordinal) &&
                !text.Contains("\x1b[?u", StringComparison.Ordinal) && !text.Contains("\x1b[c", StringComparison.Ordinal), "Revival must not query a new shell on behalf of the old process.");
            Require(!text.Contains("ALT_HIDDEN", StringComparison.Ordinal) && !text.Contains("?1049", StringComparison.Ordinal) && !text.Contains("?1000", StringComparison.Ordinal),
                "Alternate screen output and mouse modes must not be revived: " + text);
            await screen.Run("printf 'NEW_%s\\n' SHELL");
            await screen.WaitFor("NEW_SHELL", "revival");
            await session.DisposeAsync();
        }

        // A revive hook's program runs as the revived terminal's program: the recorded screen first, then its output,
        // with nothing typed into the shell; when it ends the tab is an interactive shell in the same directory.
        await using (var third = new PtyTerminalService(recordingsDirectory: directory))
        {
            third.RevivePrefill = _ => new("printf 'REV%sVED_%s_\\n' I agent", false) { Program = true };
            var session = await third.AttachAsync(new(id, workspace, "client", 100, 30) { TabKey = "revived-agent" });
            var screen = new Screen(session);
            Require(session.Created && session.Prefill is null, "A program revival hands the client nothing to type.");
            Require(screen.Replay.Contains("NEW_SHELL", StringComparison.Ordinal), "The revived program's terminal shows the recorded screen first.");
            await screen.WaitFor("REVIVED_agent_", "program revival");
            await screen.Run($"[ \"$PWD\" -ef '{workspace}' ] && printf 'BACK_%s_\\n' SHELL");
            await screen.WaitFor("BACK_SHELL_", "program revival leaves a shell in the directory");
            Require(!screen.Text.Contains("REV%sVED", StringComparison.Ordinal), "The revived command is never typed into the shell: " + screen.Text);
            await session.DisposeAsync();
        }

        // Corrupt, oversized and surplus files are ignored.
        var junk = Path.Combine(root, "revival-junk");
        Directory.CreateDirectory(junk);
        File.WriteAllBytes(Path.Combine(junk, "not-hex.rec"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(junk, Convert.ToHexString("big"u8) + ".rec"), new byte[TerminalRecordingStore.MaxBytes + 1]);
        var store = new TerminalRecordingStore(junk);
        for (var index = 0; index < TerminalRecordingStore.MaxEntries + 10; index++) store.Save("s" + index, "x"u8.ToArray());
        Require(store.ListAll().Count == TerminalRecordingStore.MaxEntries, "The recording store must honor its entry cap.");
        Require(store.Load("big") is null, "An oversized recording must be ignored.");
        Require(new TerminalRecordingStore(Path.Combine(root, "revival-none")).ListAll().Count == 0, "A missing store must be empty.");
        Console.WriteLine("PASS host terminal revival (local): recorded screen shown by a new shell, close removes it, failed start keeps it, alternate screen and mouse modes dropped, corrupt/oversized/surplus files ignored");
    }

    private static async Task RevivalRemote(string root, string workspace)
    {
        var state = Path.Combine(root, "revival-remote");
        var id = "revive-remote-" + Guid.NewGuid().ToString("N");
        async Task<WebApplication> Start() { var host = RemoteServer.Create(root, IPAddress.Loopback, 0, "revive-token", state); await host.StartAsync(); return host; }
        Uri Address(WebApplication host) => new(host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        var app = await Start();
        try
        {
            using var remote = new RemoteTerminalAdapter(Address(app), "revive-token");
            var (session, screen) = await Open(remote, id, workspace);
            await screen.Run("printf '\\033[6n\\033]11;?\\007'; printf 'REMOTE_%s\\n' MARK");
            await screen.WaitFor("REMOTE_MARK", "remote revival");
            await session.DisposeAsync();
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); }
        app = await Start();
        try
        {
            using var remote = new RemoteTerminalAdapter(Address(app), "revive-token");
            var (session, screen) = await Open(remote, id, workspace);
            Require(session.Created && screen.Replay.Contains("REMOTE_MARK", StringComparison.Ordinal), "A restarted host must revive the recorded screen.");
            var replay = screen.Replay;
            Require(!replay.Contains("\x1b[6n", StringComparison.Ordinal) && !replay.Contains("\x1b]11;?", StringComparison.Ordinal),
                "Remote revival must remove historical cursor and color queries.");
            await screen.Run("printf 'AGAIN_%s\\n' OK");
            await screen.WaitFor("AGAIN_OK", "remote revival");
            await session.DisposeAsync();
            await remote.CloseAsync(id);
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); }
        Console.WriteLine("PASS host terminal revival (remote): a stopped and restarted host over one state directory revives the tab with a fresh shell");
    }

    private static void RevivalRecorder()
    {
        var recorder = new TerminalRecorder();
        recorder.Push("\x1b[?25l\x1b[?2004hhello\r\nworld\r\n"u8);
        var snapshot = recorder.Snapshot();
        var restored = new TerminalRecorder();
        restored.Restore(snapshot);
        Require(restored.Snapshot().AsSpan().SequenceEqual(snapshot), "Restore then Snapshot must round-trip without duplicating the preamble.");
        restored.Restore(restored.Snapshot());
        Require(Count(Encoding.UTF8.GetString(restored.Snapshot()), "\x1b[?2004h") == 1, "The mode preamble must not be duplicated.");
        var big = new TerminalRecorder();
        big.Restore(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("line of output\n", 20_000))));
        Require(big.Snapshot().Length <= TerminalRecorder.SnapshotBytes + 64, "Restored bytes must be capped.");
        Console.WriteLine("PASS terminal recorder restore: snapshot round-trips, modes re-parsed, size capped");
        ResumeRingGrows();
    }

    // The resume ring grows with the output and then behaves as the full ring: every resume position answers the same bytes as
    // a reference copy of the whole output would, before, across and after the growth steps and the first wrap.
    private static void ResumeRingGrows()
    {
        const int capacity = 64 * 1024;
        // A terminal only the host's own process shows is never resumed: it keeps no ring, whatever it prints.
        var local = new TerminalRecorder(snapshotBytes: 0, resumeBytes: capacity);
        local.Push(new byte[3 * capacity]);
        Require(local.RetainedBytes < 64 && local.From(local.Position) is { Length: 0 } && local.From(local.Position - 1) is null,
            "A recorder nobody can resume must keep nothing to resume from: " + local.RetainedBytes);
        // A client that can resume arrives later: output counts from there, across growth and wrap, and not from before.
        local.Resumable = true;
        var from = local.Position;
        var later = new byte[capacity + 5000];
        new Random(3).NextBytes(later);
        foreach (var piece in later.Chunk(7001)) local.Push(piece);
        Require(local.From(from) is null && local.From(local.Position - capacity) is { } kept && kept.AsSpan().SequenceEqual(later.AsSpan(5000)),
            "A ring started late must resume the exact bytes since.");
        local.Resumable = false;
        Require(local.From(local.Position - 1) is null, "A recorder that stopped keeping output must drop what it had.");
        var recorder = new TerminalRecorder(resumeBytes: capacity) { Resumable = true };
        Require(recorder.RetainedBytes < TerminalRecorder.MinResumeBytes + 64, "A recorder with no output must not hold a resume ring: " + recorder.RetainedBytes);
        var all = new List<byte>();
        var random = new Random(7);
        foreach (var size in new[] { 1, 100, 5000, 12_000, 1, 30_000, 20_000, 64 * 1024, 3, 70_000, 9000 })
        {
            var chunk = new byte[size];
            random.NextBytes(chunk);
            recorder.Push(chunk);
            all.AddRange(chunk);
            if (all.Count < TerminalRecorder.MinResumeBytes)
                Require(recorder.RetainedBytes < TerminalRecorder.MinResumeBytes + 64 * 1024, "A quiet terminal must keep a small ring.");
            foreach (var back in new[] { 0, 1, 777, all.Count / 2, capacity - 1, capacity, capacity + 1, all.Count })
            {
                var position = (long)all.Count - back;
                if (position < 0) continue;
                var bytes = recorder.From(position);
                if (back > capacity) Require(bytes is null, $"Output {back} bytes back is no longer retained after {all.Count} bytes.");
                else Require(bytes is not null && bytes.AsSpan().SequenceEqual(all.Skip((int)position).ToArray()), $"Resuming {back} bytes back after {all.Count} bytes returned the wrong bytes.");
            }
        }
        Console.WriteLine("PASS terminal resume ring: grows with output, resumes exactly across growth and wrap");
    }

    private static async Task Exercise(ITerminalService terminals, string workspace, string mode)
    {
        try
        {
            await using var missing = await terminals.AttachAsync(new(mode + "-missing", Path.Combine(workspace, "absent"), "client"));
            throw new InvalidOperationException($"{mode}: a terminal started in a missing folder.");
        }
        catch (IOException error) when (error.Message.Contains("absent", StringComparison.Ordinal)) { }

        var id = mode + "-" + Guid.NewGuid().ToString("N");
        var session = await terminals.AttachAsync(new(id, workspace, "client", 100, 30));
        var screen = new Screen(session);
        try
        {
            await screen.Run("printf 'TR_%s\\n' ECHO");
            await screen.WaitFor("TR_ECHO", mode);
            await screen.Run("printf 'PWD_%s\\n' \"$(pwd -P)\"");
            await screen.WaitFor("PWD_" + workspace, mode);
            await screen.Run("exec 3</dev/tty && printf 'CTTY_%s\\n' OK");
            await screen.WaitFor("CTTY_OK", mode);
            await screen.Run("printf 'LEN_%s\\n' \"$(printf %s привет | wc -m | tr -d ' ')\"");
            await screen.WaitFor("LEN_6", mode);
            await screen.Run("printf 'SIZE_%s\\n' \"$(stty size | tr ' ' x)\"");
            await screen.WaitFor("SIZE_30x100", mode);
            await session.ResizeAsync(120, 40);
            await screen.Run("printf 'RESIZED_%s\\n' \"$(stty size | tr ' ' x)\"");
            await screen.WaitFor("RESIZED_40x120", mode);
            if (!OperatingSystem.IsWindows())
            {
                // The grid's pixels reach the window size programs read to size images, locally and over the wire.
                await session.ResizeWithPixelsAsync(120, 40, 1080, 800);
                await screen.Run($"perl -e 'ioctl(STDIN,{(OperatingSystem.IsMacOS() ? "0x40087468" : "0x5413")},$b=pack(q(x8)));@s=unpack(q(S4),$b);print qq(PIXELS_$s[2]x$s[3]_\\n)'");
                await screen.WaitFor("PIXELS_1080x800_", mode);
            }
            await screen.Run("printf 'TOKEN_%s\\n' \"${TEREDITOR_TOKEN-unset}\"");
            await screen.WaitFor("TOKEN_unset", mode);
            await screen.Run("printf 'USER_%s_%s\\n' \"$LOGNAME\" \"$USER\"");
            await screen.WaitFor($"USER_{Environment.UserName}_{Environment.UserName}", mode);
            Require(!await terminals.IsBusyAsync(id), $"{mode}: an idle shell reported a busy foreground.");
            await screen.Run("sleep 30");
            await Until(async () => await terminals.IsBusyAsync(id), mode + " busy foreground");
            // An interrupt sent while the shell is still handing the terminal to its child can be lost; resend it.
            var interrupted = DateTime.MinValue;
            await Until(async () =>
            {
                if (!await terminals.IsBusyAsync(id)) return true;
                if (Awake.Now - interrupted > TimeSpan.FromMilliseconds(500))
                {
                    await session.WriteAsync("\u0003"u8.ToArray());
                    interrupted = Awake.Now;
                }
                return false;
            }, mode + " interrupted foreground");
            await screen.Run("printf 'PID_%s_\\n' \"$$\"");
            var pid = int.Parse(await screen.WaitForMatch(@"PID_(\d+)_", mode));
            await screen.Run("printf 'FINAL_%s\\n' OUTPUT; exit 7");
            Require(await session.Exit.WaitAsync(TimeSpan.FromSeconds(20)) == 7, $"{mode}: the exit status was not reported.");
            await screen.Completed;
            Require(screen.Text.Contains("FINAL_OUTPUT", StringComparison.Ordinal), $"{mode}: final output was lost before exit.");
            Require(!await terminals.IsBusyAsync(id), $"{mode}: an exited shell reported a busy foreground.");
            Require(!Running(pid), $"{mode}: the exited shell is still running.");
        }
        finally { await session.DisposeAsync(); await terminals.CloseAsync(id); }

        // Detaching leaves the shell running on the host; closing the session ends it.
        var closing = mode + "-close-" + Guid.NewGuid().ToString("N");
        var detached = await terminals.AttachAsync(new(closing, workspace, "client"));
        var second = new Screen(detached);
        await second.Run("printf 'PID_%s_\\n' \"$$\"");
        var shell = int.Parse(await second.WaitForMatch(@"PID_(\d+)_", mode));
        await detached.DisposeAsync();
        await Task.Delay(300);
        Require(Running(shell), $"{mode}: detaching ended the shell.");
        await terminals.CloseAsync(closing);
        await Until(() => Task.FromResult(!Running(shell)), mode + " closing ends the shell");
    }

    // Host-owned sessions: exactly-once replay, takeover, displaced input, resume and exit while detached.
    private static async Task Sessions(ITerminalService terminals, string workspace, string mode)
    {
        var id = mode + "-shared-" + Guid.NewGuid().ToString("N");
        var first = await terminals.AttachAsync(new(id, workspace, "window-a", 100, 30));
        Require(first.Created, $"{mode}: the first attach must start the shell.");
        var a = new Screen(first);
        await a.Run("printf 'ONCE_%s\\n' MARK");
        await a.WaitFor("ONCE_MARK", mode);
        await first.DisposeAsync();

        var second = await terminals.AttachAsync(new(id, workspace, "window-b", 100, 30));
        var b = new Screen(second);
        Require(!second.Created && Count(b.Text, "ONCE_MARK") == 1, $"{mode}: a reattach must replay earlier output exactly once, without a second shell.");

        var third = await terminals.AttachAsync(new(id, workspace, "window-a", 100, 30));
        var c = new Screen(third);
        await second.Detached.WaitAsync(TimeSpan.FromSeconds(10));
        await b.Completed.WaitAsync(TimeSpan.FromSeconds(10));
        await b.Run("printf 'GHOST_%s\\n' INPUT");
        await c.Run("printf 'LIVE_%s\\n' INPUT");
        await c.WaitFor("LIVE_INPUT", mode);
        Require(!c.Text.Contains("GHOST_INPUT", StringComparison.Ordinal) && !b.Text.Contains("LIVE_INPUT", StringComparison.Ordinal),
            $"{mode}: a displaced client must neither drive the shell nor receive its output.");

        await using var displaced = await terminals.AttachAsync(new(id, workspace, "window-b", 100, 30, second.Position));
        _ = new Screen(displaced);
        await displaced.Detached.WaitAsync(TimeSpan.FromSeconds(10));
        await c.Run("printf 'STILL_%s\\n' OWNED");
        await c.WaitFor("STILL_OWNED", mode);
        Require(!third.Detached.IsCompleted, $"{mode}: a displaced client's resume must not take the session back.");

        var seen = third.Position;
        await c.Run("sleep 1; printf 'MISSED_%s\\n' WHILE_AWAY");
        await Task.Delay(300);
        await third.DisposeAsync();
        await Task.Delay(1500);
        var resumed = await terminals.AttachAsync(new(id, workspace, "window-a", 100, 30, seen));
        var r = new Screen(resumed);
        await r.WaitFor("MISSED_WHILE_AWAY", mode);
        Require(!r.Text.Contains("STILL_OWNED", StringComparison.Ordinal) && Count(r.Text, "MISSED_WHILE_AWAY") == 1,
            $"{mode}: a resume must replay only the output its client missed. Screen: {r.Text}");

        await r.Run("sleep 1; printf 'LAST_%s\\n' WORDS; exit 5");
        await Task.Delay(300);
        await resumed.DisposeAsync();
        await Task.Delay(2000);
        Require(!await terminals.IsBusyAsync(id), $"{mode}: an exited shell reported a busy foreground.");
        var late = await terminals.AttachAsync(new(id, workspace, "window-c", 100, 30));
        var l = new Screen(late);
        Require(await late.Exit.WaitAsync(TimeSpan.FromSeconds(10)) == 5 && !late.Created, $"{mode}: a shell that exited while detached must report its exit, not start again.");
        await l.Completed;
        Require(l.Text.Contains("LAST_WORDS", StringComparison.Ordinal), $"{mode}: final output of a shell that exited while detached was lost.");
        await late.DisposeAsync();
        await terminals.CloseAsync(id);
        await using var fresh = await terminals.AttachAsync(new(id, workspace, "window-a", 100, 30));
        Require(fresh.Created, $"{mode}: a closed session's id must start a new shell.");
        await terminals.CloseAsync(id);
        Console.WriteLine($"PASS host terminal sessions ({mode}): detach keeps the shell, exactly-once replay, takeover with notice, displaced input ignored, resume without duplicates and exit while detached");
    }

    // A yielding attach starts or joins a session nobody holds and leaves a held one, with its size, alone.
    private static async Task Yielding(ITerminalService terminals, string workspace, string mode)
    {
        const string size = "echo \"SIZE_$(stty size | tr ' ' x)_{0}\"";
        var id = mode + "-yield-" + Guid.NewGuid().ToString("N");
        await using var holder = await terminals.AttachAsync(new(id, workspace, "window-a", 100, 30) { Yield = true });
        var a = new Screen(holder);
        Require(holder.Created && !holder.Detached.IsCompleted, $"{mode}: a yielding attach must start a session nobody holds.");
        await using var passive = await terminals.AttachAsync(new(id, workspace, "window-b", 61, 17) { Yield = true });
        Require(passive.Detached.IsCompleted && !passive.Created && passive.Replay.IsEmpty, $"{mode}: a yielding attach must return detached from a session another client holds.");
        _ = new Screen(passive);
        await passive.ResizeAsync(40, 10);
        await passive.WriteAsync(Encoding.UTF8.GetBytes("printf 'GHOST_%s\\n' YIELDED\r"));
        await a.Run(string.Format(size, "HELD"));
        await a.WaitFor("SIZE_30x100_HELD", mode);
        Require(!holder.Detached.IsCompleted && !a.Text.Contains("GHOST_YIELDED", StringComparison.Ordinal), $"{mode}: a yielding attach must not detach, resize or drive the holder's session.");

        var taker = await terminals.AttachAsync(new(id, workspace, "window-b", 61, 17));
        var b = new Screen(taker);
        await holder.Detached.WaitAsync(TimeSpan.FromSeconds(10));
        await holder.ResizeAsync(100, 30);
        await b.Run(string.Format(size, "TAKEN"));
        await b.WaitFor("SIZE_17x61_TAKEN", mode);
        Require(!taker.Detached.IsCompleted, $"{mode}: a plain attach must take the session over at its own size, whatever the displaced client resizes.");

        await taker.DisposeAsync();
        await Task.Delay(500);
        await using var free = await terminals.AttachAsync(new(id, workspace, "window-c", 80, 24) { Yield = true });
        var c = new Screen(free);
        await c.Run(string.Format(size, "FREE"));
        await c.WaitFor("SIZE_24x80_FREE", mode);
        Require(!free.Created && !free.Detached.IsCompleted, $"{mode}: a yielding attach must join a session its holder left.");
        await terminals.CloseAsync(id);
        Console.WriteLine($"PASS host terminal yielding ({mode}): a held session keeps its client and size, a free one is joined, takeover resizes");
    }

    // Any number of clients watch a held session live without driving it; a take-over swaps the roles and the grid.
    private static async Task Watching(ITerminalService terminals, string workspace, string mode)
    {
        const string size = "echo \"SIZE_$(stty size | tr ' ' x)_{0}\"";
        var watch = new TerminalAttachRequest("", workspace, "", 61, 17) { Yield = true, Watch = true, Resumable = true };
        var id = mode + "-watch-" + Guid.NewGuid().ToString("N");
        var holder = await terminals.AttachAsync(new(id, workspace, "window-a", 100, 30));
        var a = new Screen(holder);
        await a.Run("printf 'BEFORE_%s\\n' WATCH");
        await a.WaitFor("BEFORE_WATCH", mode);
        await using var watching = await terminals.AttachAsync(watch with { SessionId = id, ClientId = "window-b" });
        Require(watching is { Watching: true, Created: false, Grid: (100, 30), Prefill: null } && !watching.Detached.IsCompleted &&
            Count(Encoding.UTF8.GetString(watching.Replay.Span), "BEFORE_WATCH") == 1, $"{mode}: a watching attach must receive the held session's screen and grid.");
        var b = new Screen(watching);
        await using var stalled = await terminals.AttachAsync(watch with { SessionId = id, ClientId = "window-c" });
        await watching.ResizeAsync(40, 10);
        await watching.WriteAsync(Encoding.UTF8.GetBytes("printf 'GHOST_%s\\n' WATCHER\r"));
        await watching.KillAsync();
        await a.Run(string.Format(size, "HELD"));
        await a.WaitFor("SIZE_30x100_HELD", mode);
        await b.WaitFor("SIZE_30x100_HELD", mode);
        Require(!holder.Detached.IsCompleted && !holder.Exit.IsCompleted && !a.Text.Contains("GHOST_WATCHER", StringComparison.Ordinal),
            $"{mode}: a watcher must see live output without detaching, resizing, driving or ending the held session.");

        // Nobody reads the third attachment: the shell, its holder and the other watcher go on regardless.
        await a.Run("head -c 3000000 /dev/zero | tr '\\0' x; printf 'FLOOD_%s\\n' DONE");
        await a.WaitFor("FLOOD_DONE", mode);
        await b.WaitFor("FLOOD_DONE", mode);
        var c = new Screen(stalled);
        await a.Run("printf 'AFTER_%s\\n' STALL");
        await c.WaitFor("AFTER_STALL", mode);
        // The transport's own windows may hold a remote watcher's whole flood; the host's bound is the local one.
        Require(mode != "local" || c.Text.Contains("\x1bc", StringComparison.Ordinal) && c.Text.Length < Attachment.BacklogBytes,
            $"{mode}: a watcher that fell behind must start over from a fresh screen, not receive the backlog ({c.Text.Length} characters).");

        await using var taker = await terminals.AttachAsync(new(id, workspace, "window-b", 61, 17));
        var t = new Screen(taker);
        await holder.Detached.WaitAsync(TimeSpan.FromSeconds(10));
        await using var was = await terminals.AttachAsync(watch with { SessionId = id, ClientId = "window-a", Columns = 100, Rows = 30 });
        Require(was is { Watching: true, Grid: (61, 17) } && !taker.Watching, $"{mode}: after a take-over the previous holder must watch the session at the new holder's grid.");
        var w = new Screen(was);
        await t.Run(string.Format(size, "TAKEN"));
        await t.WaitFor("SIZE_17x61_TAKEN", mode);
        await w.WaitFor("SIZE_17x61_TAKEN", mode);
        await Until(() => Task.FromResult(watching.Grid == (61, 17)), mode + " a watcher learns the grid of a take-over");
        await taker.ResizeAsync(90, 20);
        await Until(() => Task.FromResult(watching.Grid == (90, 20) && was.Grid == (90, 20)), mode + " watchers follow the holder's resize without output");

        var seen = was.Position;
        await was.DisposeAsync();
        await t.Run("printf 'MISSED_%s\\n' WATCH");
        await t.WaitFor("MISSED_WATCH", mode);
        await using var resumed = await terminals.AttachAsync(watch with { SessionId = id, ClientId = "window-a", Offset = seen });
        var r = new Screen(resumed);
        await r.WaitFor("MISSED_WATCH", mode);
        Require(resumed.Watching && !taker.Detached.IsCompleted && Count(r.Text, "MISSED_WATCH") == 1 && !r.Text.Contains("SIZE_17x61_TAKEN", StringComparison.Ordinal),
            $"{mode}: a watcher's resume must keep watching and replay only what it missed. Screen: {r.Text}");

        await t.Run("exit 3");
        Require(await watching.Exit.WaitAsync(TimeSpan.FromSeconds(10)) == 3 && await resumed.Exit.WaitAsync(TimeSpan.FromSeconds(10)) == 3 &&
            await taker.Exit.WaitAsync(TimeSpan.FromSeconds(10)) == 3, $"{mode}: the shell's exit must reach its holder and every watcher.");
        await b.Completed.WaitAsync(TimeSpan.FromSeconds(10));
        await using var late = await terminals.AttachAsync(watch with { SessionId = id, ClientId = "window-d" });
        var l = new Screen(late);
        Require(await late.Exit.WaitAsync(TimeSpan.FromSeconds(10)) == 3, $"{mode}: watching an exited session must report its exit.");
        await l.Completed;
        Require(l.Text.Contains("MISSED_WATCH", StringComparison.Ordinal), $"{mode}: watching an exited session must show its final screen.");
        await holder.DisposeAsync();
        await terminals.CloseAsync(id);
        Console.WriteLine($"PASS host terminal watching ({mode}): watchers get the screen, live output and the holder's grid, drive nothing, a stalled one holds nobody back and starts over, take-over swaps roles and size, resume and exit reach watchers");
    }

    // A remote session reconnects through a severed connection and resumes without duplicating output,
    // and final output still precedes the exit status after the host's exit went unseen.
    private static async Task Reconnects(Uri address, string workspace)
    {
        await using var proxy = new TcpProxy(address);
        using var terminals = new RemoteTerminalAdapter(proxy.Address, "terminal-token");
        var id = "reconnect-" + Guid.NewGuid().ToString("N");
        var session = await terminals.AttachAsync(new(id, workspace, "window-a", 100, 30));
        var screen = new Screen(session);
        await screen.Run("printf 'BEFORE_%s\\n' DROP");
        await screen.WaitFor("BEFORE_DROP", "reconnect");
        proxy.Sever();
        // Input sent before the client notices the drop can be lost with the connection, as with ssh.
        await Until(() => Task.FromResult(proxy.Connections > 1), "reconnect");
        await Task.Delay(500);
        await screen.Run("printf 'AFTER_%s\\n' DROP");
        await screen.WaitFor("AFTER_DROP", "reconnect");
        Require(proxy.Connections > 1 && Count(screen.Text, "BEFORE_DROP") == 1, "A reconnect must resume without replaying output twice.");
        await screen.Run("sleep 1; printf 'FINAL_%s\\n' DURING_DROP; exit 7");
        await Task.Delay(200);
        var release = proxy.Hold();
        proxy.Sever();
        await Task.Delay(2000);
        release.SetResult();
        Require(await session.Exit.WaitAsync(TimeSpan.FromSeconds(20)) == 7, "The exit status after a reconnect was not reported.");
        await screen.Completed;
        Require(Count(screen.Text, "FINAL_DURING_DROP") == 1, "Final output must be delivered once before the exit after a reconnect.");
        await session.DisposeAsync();
        await terminals.CloseAsync(id);
        Console.WriteLine("PASS host terminal reconnects: a severed WebSocket RPC connection resumes the same shell without duplicates, and output written while disconnected precedes the exit status");
    }

    private static int Count(string text, string marker)
    {
        var count = 0;
        for (var index = text.IndexOf(marker, StringComparison.Ordinal); index >= 0; index = text.IndexOf(marker, index + marker.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    private static bool Running(int pid)
    {
        try { using var process = System.Diagnostics.Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task Until(Func<Task<bool>> condition, string description)
    {
        var deadline = Awake.Now.AddSeconds(20);
        while (!await condition())
        {
            if (Awake.Now > deadline) throw new InvalidOperationException("Terminal condition timed out: " + description);
            await Task.Delay(50);
        }
    }
    // An agent in a host terminal reaches a builtin plugin's tool, Blueprint's, over MCP at the URL stamped into its shell.
    private static async Task Mcp(Uri address, string workspace)
    {
        await File.WriteAllTextAsync(Path.Combine(workspace, "BLUEPRINT.md"), "```yaml\nsurfaceId: plan\ncomponents:\n  - {id: needle, component: CheckBox, label: Needle, value: {\"@path\": /needle}}\ndataModel:\n  needle: true\n```\n\n# The root\n\n<!-- A2UI object ref needle -->\n");
        using var terminals = new RemoteTerminalAdapter(address, "terminal-token");
        string[] claude = ["CLAUDECODE", "CLAUDE_CODE_CHILD_SESSION", "CLAUDE_CONFIG_DIR"];
        var inherited = claude.Select(Environment.GetEnvironmentVariable).ToArray();
        foreach (var (name, value) in claude.Zip(["1", "1", "checks-config"])) Environment.SetEnvironmentVariable(name, value);
        var id = "mcp-" + Guid.NewGuid().ToString("N");
        var session = await terminals.AttachAsync(new(id, workspace, "client", 100, 30));
        var screen = new Screen(session);
        string url;
        try
        {
            await screen.Run("printf 'MCP_%s_\\n' \"$TEREDITOR_MCP_URL\"");
            url = await screen.WaitForMatch(@"MCP_(http://127\.0\.0\.1:\d+/mcp/[0-9a-f]+)_", "remote");
            // A host started from inside a Claude Code session keeps its configuration but not its identity.
            await screen.Run("printf 'CLAUDE_%s_%s_%s_\\n' \"$CLAUDECODE\" \"$CLAUDE_CODE_CHILD_SESSION\" \"$CLAUDE_CONFIG_DIR\"");
            await screen.WaitFor("CLAUDE___checks-config_", "remote");
        }
        finally
        {
            await session.DisposeAsync();
            foreach (var (name, value) in claude.Zip(inherited)) Environment.SetEnvironmentVariable(name, value);
        }
        using var http = new HttpClient();
        async Task<JsonNode?> Call(string method, object? parameters = null)
        {
            using var reply = await http.PostAsync(url, JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params = parameters }));
            Require(reply.IsSuccessStatusCode, $"MCP {method} failed with {reply.StatusCode}.");
            return JsonNode.Parse(await reply.Content.ReadAsStringAsync());
        }
        var initialized = await Call("initialize", new { protocolVersion = "2025-03-26" });
        Require(initialized?["result"]?["protocolVersion"]?.GetValue<string>() == "2025-03-26", "MCP initialize must echo a known protocol version.");
        Require(initialized?["result"]?["capabilities"]?["resources"] is not null, "MCP initialize must advertise resources.");
        string[] tools = [];
        await Until(async () =>
        {
            tools = [.. (await Call("tools/list"))!["result"]!["tools"]!.AsArray().Select(tool => tool!["name"]!.GetValue<string>())];
            return tools.Contains("blueprint_check");
        }, "MCP must list Blueprint's tool");
        var got = await Call("tools/call", new { name = "blueprint_check", arguments = new { } });
        Require(got!["result"]!["content"]![0]!["text"]!.GetValue<string>().Contains("needle", StringComparison.Ordinal), "blueprint_check must read the terminal's workspace: " + got.ToJsonString());
        var invalid = await Call("tools/call", new { name = "blueprint_check", arguments = new { reference = "wrong" } });
        Require(invalid!["result"]!["isError"]?.GetValue<bool>() == true, "A schema mismatch must be an isError result.");
        var listedResources = await Call("resources/list");
        Require(listedResources?["result"]?["resources"] is JsonArray, "The terminal MCP route must list resources.");
        var unknown = await Call("tereditor/unknown");
        Require(unknown!["error"]!["code"]!.GetValue<int>() == -32601, "An unknown method must be a JSON-RPC error.");
        using (var notification = await http.PostAsync(url, JsonContent.Create(new { jsonrpc = "2.0", method = "notifications/initialized" })))
            Require((int)notification.StatusCode == 202, "A notification must be acknowledged with 202.");
        using (var stranger = await http.PostAsync(url[..(url.LastIndexOf('/') + 1)] + "0000", JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "ping" })))
            Require(stranger.StatusCode == HttpStatusCode.NotFound, "An unminted token must be refused at the route.");
        await terminals.CloseAsync(id);
        using (var closed = await http.PostAsync(url, JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "ping" })))
            Require(closed.StatusCode == HttpStatusCode.NotFound, "A closed terminal's token must stop working.");
        File.Delete(Path.Combine(workspace, "BLUEPRINT.md"));
        Console.WriteLine("PASS host terminal MCP: the per-terminal URL is stamped into the shell and serves blueprint_check for its workspace; unknown and closed tokens are 404");
    }

    // A fresh view of a live full-screen program gets its alternate screen and mouse modes back after the
    // snapshot; once the program leaves the alternate screen they are not replayed.
    private static async Task LiveInputModes(ITerminalService terminals, string workspace, string mode)
    {
        const string modes = "\x1b[?1049h\x1b[?1000h\x1b[?1006h\x1b[?1007h";
        var id = mode + "-modes-" + Guid.NewGuid().ToString("N");
        var first = await terminals.AttachAsync(new(id, workspace, "window-a", 100, 30));
        var a = new Screen(first);
        await a.Run("printf '\\033[?1049h\\033[?1000;1006h\\033[?1007hFULL_%s\\n' SCREEN; read -r _; printf 'UPDATE_%s\\n' SCREEN; read -r _; printf '\\033[?1049lBACK_%s\\n' NORMAL");
        await a.WaitFor("FULL_SCREEN", mode);
        await using var watcher = await terminals.AttachAsync(new(id, workspace, "watcher", 61, 17) { Yield = true, Watch = true, Resumable = true });
        Require(watcher.Watching && watcher.Grid == (100, 30) && !first.Detached.IsCompleted &&
            Encoding.UTF8.GetString(watcher.Replay.Span).Contains("FULL_SCREEN", StringComparison.Ordinal),
            $"{mode}: a read-only alternate-screen attach must show existing content without resizing or displacing its holder.");
        var offset = watcher.Position;
        await watcher.DisposeAsync();
        await first.WriteAsync(Encoding.UTF8.GetBytes("\r"));
        await a.WaitFor("UPDATE_SCREEN", mode);
        await using var resumedWatcher = await terminals.AttachAsync(new(id, workspace, "watcher", 61, 17) { Yield = true, Watch = true, Offset = offset });
        Require(resumedWatcher.Watching && !first.Detached.IsCompleted &&
            Encoding.UTF8.GetString(resumedWatcher.Replay.Span).Contains("UPDATE_SCREEN", StringComparison.Ordinal) &&
            !Encoding.UTF8.GetString(resumedWatcher.Replay.Span).Contains("FULL_SCREEN", StringComparison.Ordinal),
            $"{mode}: an alternate watcher reconnect must receive only missed output and keep its read-only role.");
        var second = await terminals.AttachAsync(new(id, workspace, "window-b", 100, 30));
        var replay = Encoding.UTF8.GetString(second.Replay.Span);
        Require(replay.Contains("FULL_SCREEN", StringComparison.Ordinal) && replay.Contains("\x1b[?1049h", StringComparison.Ordinal) && replay.EndsWith(modes[8..], StringComparison.Ordinal), $"{mode}: a live reattach lost the full-screen input modes. Replay: {replay}");
        var b = new Screen(second);
        await b.Run("");
        await b.WaitFor("BACK_NORMAL", mode);
        await second.DisposeAsync();
        await using var third = await terminals.AttachAsync(new(id, workspace, "window-a", 100, 30));
        var after = Encoding.UTF8.GetString(third.Replay.Span);
        Require(!after.Contains("\x1b[?1000h", StringComparison.Ordinal), $"{mode}: an exited program's mouse tracking was replayed. Replay: {after}");
        await first.DisposeAsync();
        await terminals.CloseAsync(id);
        Console.WriteLine($"PASS host terminal input modes ({mode}): a live full-screen program's modes are restored on reattach and dropped after it leaves");
    }

    private static async Task ProjectClosure(ITerminalService terminals, IHostStateService state, string workspace, string mode, HostStateStore? store = null)
    {
        using var git = new E2E.IsolatedGit(workspace + "-git-" + mode);
        workspace = E2E.IsolatedGit.Repository(workspace + "-project-" + mode);
        var worktree = workspace + "-worktree";
        E2E.IsolatedGit.Run(workspace, "worktree", "add", "--detach", worktree);
        var other = workspace + "-other";
        Directory.CreateDirectory(other);
        await state.ChangeAsync([HostStateChange.OpenProject(workspace), HostStateChange.OpenProject(other)]);
        var unstarted = new Tereditor.Plugins.Api.TerminalRef(worktree, "unstarted");
        store?.SetTerminalAgent(unstarted, new("codex", "codex resume"));
        var token = store?.Terminals?.Token(unstarted);
        var id = mode + "-project-close";
        await using var closing = await terminals.AttachAsync(new(id, workspace, "closing"));
        await using var retained = await terminals.AttachAsync(new(id + "-other", other, "retained"));
        await using var inactive = await terminals.AttachAsync(new(id + "-worktree", worktree, "inactive"));
        _ = new Screen(inactive);
        var screen = new Screen(closing);
        await screen.Run("printf 'PROJECT_PID=%s\\n' \"$$\"");
        var pid = int.Parse(await screen.WaitForMatch("PROJECT_PID=([0-9]+)", mode), System.Globalization.CultureInfo.InvariantCulture);
        using var process = System.Diagnostics.Process.GetProcessById(pid);
        _ = new Screen(retained);
        await closing.DisposeAsync();
        await state.ChangeAsync([HostStateChange.CloseProject(workspace)]);
        await Until(() => Task.FromResult(process.HasExited), $"{mode}: project closure must terminate its detached shell process.");
        await inactive.Exit.WaitAsync(TimeSpan.FromSeconds(10));
        Require((await state.GetStateAsync()).TerminalAgents.All(agent => agent.Terminal != unstarted), $"{mode}: project closure must forget unstarted agent records.");
        if (token is not null) Require(store!.Terminals!.McpOwner(token) is null, "Project closure must revoke tokens minted without an attached shell.");
        Require(!retained.Exit.IsCompleted, $"{mode}: closing one project must keep another project's shell alive.");
        await state.ChangeAsync([HostStateChange.OpenProject(workspace)]);
        await using var reopened = await terminals.AttachAsync(new(id, workspace, "reopened"));
        Require(reopened.Created, $"{mode}: reopening a closed project must start a fresh shell.");
        await state.ChangeAsync([HostStateChange.CloseProject(workspace), HostStateChange.CloseProject(other)]);
        await retained.Exit.WaitAsync(TimeSpan.FromSeconds(10));
        Console.WriteLine($"PASS {mode} project closure ends detached shells and reopening starts fresh");
    }

    private sealed class Screen
    {
        private readonly StringBuilder text = new();
        private readonly ITerminalSession session;
        public Task Completed { get; }
        /// <summary>What the attach replayed, kept here: the session lets go of it once it is read.</summary>
        public string Replay { get; }
        public string Text { get { lock (text) return text.ToString(); } }

        public Screen(ITerminalSession session)
        {
            this.session = session;
            Replay = Encoding.UTF8.GetString(session.Replay.Span);
            text.Append(Replay);
            Completed = Task.Run(async () =>
            {
                try { await foreach (var chunk in session.ReadAsync()) lock (text) text.Append(Encoding.UTF8.GetString(chunk.Span)); }
                catch (Exception) when (session.Exit.IsFaulted || session.Exit.IsCanceled || session.Detached.IsCompleted) { }
            });
        }

        public async Task Run(string command) => await session.WriteAsync(Encoding.UTF8.GetBytes(command + "\r"));

        public async Task WaitFor(string marker, string mode) =>
            await Until(() => Task.FromResult(Text.Contains(marker, StringComparison.Ordinal)), $"{mode} output {marker}; screen: {Text}");

        public async Task<string> WaitForMatch(string pattern, string mode)
        {
            await Until(() => Task.FromResult(System.Text.RegularExpressions.Regex.IsMatch(Text, pattern)), $"{mode} output {pattern}");
            return System.Text.RegularExpressions.Regex.Match(Text, pattern).Groups[1].Value;
        }
    }

    // Stopping the host ends every terminal's process tree: a job in its own process group that ignores HUP and TERM (as
    // the agent that outlived a tereditor instance did) is killed with its shell. Only the pid this check started is signalled.
    private static async Task ShutdownEndsTrees(string root, string workspace)
    {
        var pidFile = Path.Combine(root, "shutdown-tree.pid");
        File.Delete(pidFile);
        int pid;
        try
        {
            var local = new PtyTerminalService("/bin/sh");
            var session = await new LocalTerminalAdapter(local).AttachAsync(new("shutdown-tree", workspace, "client", 100, 30));
            await session.WriteAsync(Encoding.UTF8.GetBytes($"set -m; /bin/sh -c 'trap \"\" HUP TERM; echo $$ > \"$0\"; while :; do sleep 1; done' '{pidFile}' &\n"));
            await Until(() => Task.FromResult(File.Exists(pidFile) && File.ReadAllText(pidFile).Trim().Length > 0), "the stubborn job started");
            pid = int.Parse(File.ReadAllText(pidFile).Trim(), System.Globalization.CultureInfo.InvariantCulture);
            Require(Posix_Alive(pid), "The job runs before shutdown.");
            await local.DisposeAsync();
            await Until(() => Task.FromResult(!Posix_Alive(pid)), "the job ending with the host");
        }
        finally
        {
            if (File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile).Trim(), out var left))
                try { using var process = System.Diagnostics.Process.GetProcessById(left); process.Kill(true); } catch (Exception error) when (error is ArgumentException or InvalidOperationException) { }
        }
        Console.WriteLine("PASS terminal shutdown: a job in its own process group that ignores HUP and TERM ends with the host");
    }

    private static bool Posix_Alive(int pid)
    {
        try { using var process = System.Diagnostics.Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
    }
}