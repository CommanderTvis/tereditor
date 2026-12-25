using System.Diagnostics;
using System.Text;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;

namespace Tereditor.Checks;

/// <summary>The page's uninstall command on a real terminal: pasted into interactive shells, or piped into one.</summary>
internal static partial class HostLaunchChecks
{
    private static (string Path, string Arguments)[] Shells() =>
        new (string Path, string Arguments)[] { ("/bin/sh", "-i"), ("/bin/bash", "--norc --noprofile -i"), ("/bin/zsh", "-f -i") }
            .Where(shell => File.Exists(shell.Path)).ToArray();

    private static async Task CheckUninstallQuestion(string scratch)
    {
        var script = ShellUninstall;
        var fakes = Path.Combine(scratch, "fakes");
        var plain = "env -i HOME='{0}' REPO='" + FindRepo() + "' PATH='" + fakes + "':/usr/bin:/bin:/usr/sbin:/sbin TERM=dumb ";
        var shells = Shells();
        await using var terminals = new PtyTerminalService(shell: "/bin/sh");
        var number = 0;
        foreach (var shell in shells)
            foreach (var (answer, deletes) in new[] { ("y", true), ("Yes", true), ("n", false), ("", false), ("maybe", false) })
            {
                var (home, install, state) = Installed(Path.Combine(scratch, "tty" + ++number));
                await using var terminal = await Terminal.Open(terminals, scratch, number);
                await terminal.Type("exec " + string.Format(plain, home) + shell.Path + " " + shell.Arguments + "\n");
                // Pasted as the Copy button gives it, then Enter.
                await terminal.Type(script + "\n");
                var what = $"{shell.Path}, answer '{answer}'";
                await terminal.Wait(state + " holds the host's settings", what);
                Require(!Directory.Exists(install) && Directory.Exists(state), what + ": the host is removed first, and the data waits for the answer.");
                await terminal.Type(answer + "\n");
                await terminal.Wait((deletes ? "Deleted " : "Kept ") + state, what);
                Require(Directory.Exists(state) != deletes, what + ": only y or yes deletes the data.");
                // The shell the script was pasted into is still there.
                await terminal.Type("echo alive-$((40+2))\n");
                await terminal.Wait("alive-42", what);
            }
        {
            // The command itself arrives on standard input: the answer still comes from the terminal, and the next line is not taken for it.
            var (home, _, state) = Installed(Path.Combine(scratch, "piped"));
            var file = Path.Combine(scratch, "piped.sh");
            File.WriteAllText(file, script + "\necho after-$((1+1))\n");
            await using var terminal = await Terminal.Open(terminals, scratch, ++number);
            await terminal.Type(string.Format(plain, home) + $"/bin/sh < '{file}'\n");
            await terminal.Wait(state + " holds the host's settings", "piped");
            await terminal.Type("y\n");
            await terminal.Wait("after-2", "piped");
            Require(!Directory.Exists(state), "A piped script must read the typed answer.");
        }
        {
            var (home, install, state) = Installed(Path.Combine(scratch, "no-tty"));
            var run = Sh(scratch, script, home);
            Require(run.Code == 0 && !Directory.Exists(install) && Directory.Exists(state) && run.Output.Contains("no terminal"), "Without a terminal the data is kept and the script says so: " + run.Output);
        }
        {
            var (home, install, state) = Installed(Path.Combine(scratch, "elsewhere"));
            var elsewhere = Path.Combine(home, "elsewhere");
            Directory.CreateDirectory(elsewhere);
            File.WriteAllText(Path.Combine(install, "manifest.txt"), Marker + "\nstate=" + elsewhere + "\n");
            var run = Sh(scratch, script, home);
            Require(run.Code == 0 && Directory.Exists(elsewhere) && run.Output.Contains("not under ~/.tereditor"), "A state folder outside ~/.tereditor is never offered for deletion: " + run.Output);
        }
        Console.WriteLine("Uninstall question ran in " + string.Join(", ", shells.Select(shell => shell.Path)));
    }

    private static (string Home, string Install, string State) Installed(string root)
    {
        var home = Path.Combine(root, "home");
        var install = Path.Combine(home, ".tereditor", "host-install");
        var state = Path.Combine(home, ".tereditor", "host");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(state);
        File.WriteAllText(Path.Combine(state, "state.json"), "{}");
        File.WriteAllText(Path.Combine(install, "SHA256SUMS"), "x");
        File.WriteAllText(Path.Combine(install, "manifest.txt"), string.Join('\n', Marker, "state=" + state, "path=" + Path.Combine(install, "SHA256SUMS")) + "\n");
        return (home, install, state);
    }

    private sealed class Terminal : IAsyncDisposable
    {
        private readonly ITerminalSession session;
        private readonly StringBuilder output = new();
        private readonly CancellationTokenSource stop = new();
        private readonly Task reader;

        private Terminal(ITerminalSession session)
        {
            this.session = session;
            output.Append(Encoding.UTF8.GetString(session.Replay.Span));
            reader = Task.Run(async () =>
            {
                try
                {
                    await foreach (var chunk in session.ReadAsync(stop.Token))
                        lock (output) output.Append(Encoding.UTF8.GetString(chunk.Span));
                }
                catch (OperationCanceledException) { }
            });
        }

        public static async Task<Terminal> Open(PtyTerminalService service, string directory, int number) =>
            new(await service.AttachAsync(new("uninstall-" + number, directory, "checks", 250, 50)));

        public async Task Type(string text)
        {
            // A terminal sends Return as a carriage return; one line per write keeps each within the line discipline's buffer.
            foreach (var line in text.Split('\n').SkipLast(1))
                await session.WriteAsync(Encoding.UTF8.GetBytes(line + "\r"));
        }

        public async Task CtrlC() => await session.WriteAsync(new byte[] { 3 });

        public async Task Wait(string text, string what)
        {
            var clock = Stopwatch.StartNew();
            while (true)
            {
                lock (output)
                {
                    var at = output.ToString().IndexOf(text, StringComparison.Ordinal);
                    if (at >= 0) { output.Remove(0, at + text.Length); return; }
                    if (clock.Elapsed > TimeSpan.FromSeconds(30)) throw new InvalidOperationException($"{what}: the terminal never showed '{text}'. It showed:\n{output}");
                }
                await Task.Delay(20);
            }
        }

        public async ValueTask DisposeAsync()
        {
            // The output ends once the shell has exited. Detaching before that would leave it running after the check.
            await session.WriteAsync("exit\r"u8.ToArray());
            stop.CancelAfter(TimeSpan.FromSeconds(30));
            await reader;
            Require(!stop.IsCancellationRequested, "The terminal's shell did not exit.");
            await session.DisposeAsync();
            stop.Dispose();
        }
    }
}