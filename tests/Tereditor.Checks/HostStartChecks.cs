using System.Diagnostics;

using Tereditor.Host.Core;
using Tereditor.UI.Panels;

namespace Tereditor.Checks;

/// <summary>
/// The shell start commands, pasted into interactive shells. Fakes stand in for the download, the macOS disk image tools and the
/// host, so nothing uses the network.
/// </summary>
internal static partial class HostLaunchChecks
{
    // Writes the asked file: SHA256SUMS holds the real sum of the fake download. FAKE_FAIL names a file whose download fails,
    // FAKE_BAD makes the sum wrong, FAKE_EXIT makes the host end at once with that code, and FAKE_UID is the user id.
    private const string FakeCurl = """
        #!/bin/sh
        out=$3
        file=${4##*/}
        if [ "${FAKE_FAIL:-}" = "$file" ] || { [ "${FAKE_FAIL:-}" = app ] && [ "$file" != SHA256SUMS ]; }; then echo 'curl: (22) The requested URL returned error: 404' >&2; exit 22; fi
        dir=$(dirname "$out")
        if [ "$file" != SHA256SUMS ]; then cp "$FAKES/app" "$out"; exit 0; fi
        for app in "$dir"/tereditor-nightly*; do
          sum=$(shasum -a 256 "$app" | cut -d' ' -f1)
          [ -z "${FAKE_BAD:-}" ] || sum=$(printf '%064d' 0)
          echo "$sum  ${app##*/}" > "$out"
        done
        """;

    // The downloaded AppImage: unpacking it leaves the fake host as AppRun.
    private const string FakeApp = """
        #!/bin/sh
        mkdir squashfs-root && cp "$FAKES/host" squashfs-root/AppRun
        """;

    // Stays a shell script while it runs, so its command line names the install folder, as the uninstall requires. It handles
    // Ctrl+C like the real host: a shell without a trap can miss a signal that arrives between two commands.
    private const string FakeHost = """
        #!/bin/sh
        echo "$$ $1 $TEREDITOR_ROOT" > "$HOME/host.ran"
        [ -z "${FAKE_EXIT:-}" ] || exit "$FAKE_EXIT"
        trap 'exit 130' INT
        echo "fake host $((6*7)) ready"
        while :; do sleep 1; done
        """;

    private const string FakeHdiutil = """
        #!/bin/sh
        if [ "$1" = detach ]; then rm -rf -- "$3"; exit 0; fi
        mkdir -p "$6/tereditor.app/Contents/MacOS" && cp "$FAKES/host" "$6/tereditor.app/Contents/MacOS/tereditor"
        """;

    // Waits until the process runs no more. sh gives its prompt back without waiting for the host to finish exiting, and an
    // exited process stays listed as a zombie until it is reaped.
    private static async Task Stopped(string scratch, string id, string message)
    {
        var clock = Stopwatch.StartNew();
        while (Sh(scratch, "ps -o stat= -p " + id).Output.Trim() is { Length: > 0 } state && !state.StartsWith('Z'))
        {
            Require(clock.Elapsed < TimeSpan.FromSeconds(30), message);
            await Task.Delay(20);
        }
    }

    private static async Task CheckStartCommands(string scratch, string uninstall)
    {
        var fakes = Path.Combine(scratch, "fakes");
        Directory.CreateDirectory(fakes);
        void Fake(string name, string text)
        {
            var file = Path.Combine(fakes, name);
            File.WriteAllText(file, text + "\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Fake("curl", FakeCurl);
        // The scripts refuse root, and these checks may run as root.
        Fake("id", "#!/bin/sh\necho \"${FAKE_UID:-1000}\"");
        Fake("app", FakeApp);
        Fake("host", FakeHost);
        Fake("hdiutil", FakeHdiutil);
        Fake("ditto", "#!/bin/sh\ncp -R \"$1\" \"$2\"");
        // A Mac without sha256sum still runs the Linux script against its real checksum line.
        if (!File.Exists("/usr/bin/sha256sum") && !File.Exists("/bin/sha256sum") && !File.Exists("/sbin/sha256sum"))
            Fake("sha256sum", "#!/bin/sh\nexec shasum -a 256 \"$@\"");

        await using var terminals = new PtyTerminalService(shell: "/bin/sh");
        var number = 100;
        var shells = Shells();
        foreach (var shell in shells)
            foreach (var id in new[] { "macos-script", "linux-script" })
            {
                var command = HostLaunch.All.Single(option => option.Id == id).Command;

                async Task<(Terminal Terminal, string Home, string Install)> Paste(string settings)
                {
                    var home = Path.Combine(scratch, "start" + ++number, "home");
                    Directory.CreateDirectory(home);
                    var terminal = await Terminal.Open(terminals, scratch, number);
                    await terminal.Type($"exec env -i HOME='{home}' FAKES='{fakes}' PATH='{fakes}':/usr/bin:/bin:/usr/sbin:/sbin TERM=dumb {settings} {shell.Path} {shell.Arguments}\n");
                    await terminal.Type("before=$-\n");
                    await terminal.Type(command + "\n");
                    return (terminal, home, Path.Combine(home, ".tereditor", "host-install"));
                }
                async Task Alive(Terminal terminal, string what)
                {
                    await terminal.Type("[ \"$before\" = \"$-\" ] && echo same-$((40+2))\n");
                    await terminal.Wait("same-42", what + ": the shell stays open with its options unchanged");
                }

                foreach (var (settings, failure) in new[]
                {
                    ("FAKE_FAIL=app", "This step failed: download of tereditor-nightly"),
                    ("FAKE_FAIL=SHA256SUMS", "This step failed: download of SHA256SUMS"),
                    ("FAKE_BAD=1", "This step failed: checksum check of tereditor-nightly"),
                    ("FAKE_EXIT=3", "The host stopped with exit code 3."),
                    ("FAKE_UID=0", "Run this as a normal user, not as root.\r")
                })
                {
                    var what = $"{shell.Path}, {id}, {settings}";
                    var (terminal, home, _) = await Paste(settings);
                    await using var closing = terminal;
                    await terminal.Wait(failure, what);
                    await Alive(terminal, what);
                    Require(File.Exists(Path.Combine(home, "host.ran")) == (settings == "FAKE_EXIT=3"), what + ": a failed step starts no host.");
                }

                foreach (var interrupt in new[] { false, true })
                {
                    var what = $"{shell.Path}, {id}, " + (interrupt ? "Ctrl+C" : "uninstall");
                    var (terminal, home, install) = await Paste("");
                    await using var closing = terminal;
                    await terminal.Wait("fake host 42 ready", what);
                    var ran = File.ReadAllText(Path.Combine(home, "host.ran")).Trim().Split(' ', 3);
                    Require(File.ReadAllText(Path.Combine(install, "host.pid")).Trim() == ran[0] && ran[1] == "--host-only" && Path.GetFileName(ran[2]) == Path.GetFileName(scratch), what + ": host.pid holds the host's process id, and the host serves the current folder: " + string.Join(' ', ran));
                    if (interrupt)
                    {
                        await terminal.CtrlC();
                        await Alive(terminal, what);
                        await Stopped(scratch, ran[0], what + ": Ctrl+C stops the host.");
                    }
                    var run = Sh(scratch, uninstall, home);
                    Require(run.Code == 0 && !Directory.Exists(install) && run.Output.Contains("Stopped the host") != interrupt, what + ": the uninstall removes the install and stops a host that still runs: " + run.Output);
                    if (!interrupt)
                    {
                        await terminal.Wait("The host stopped with exit code", what);
                        await Alive(terminal, what);
                    }
                }
            }
        Console.WriteLine("Start commands ran in " + string.Join(", ", shells.Select(shell => shell.Path)));
    }
}