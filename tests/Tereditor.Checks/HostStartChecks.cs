using System.Diagnostics;

using Tereditor.Host.Core;

namespace Tereditor.Checks;

/// <summary>
/// The page's start command, pasted into interactive shells. Fakes stand in for the network, the macOS .dmg tools, the system's
/// name and the host. The fake curl serves the repository's own script, so bash reads it from a pipe as it does for a visitor.
/// </summary>
internal static partial class HostLaunchChecks
{
    // "curl -fsSL <address>" prints the script and "curl -fsSL -o <file> <address>" writes a release file. SHA256SUMS holds the real
    // sum of the fake download, after a line for a file with a similar name. FAKE_FAIL names a file whose download fails, FAKE_BAD
    // makes the sum wrong, FAKE_EXIT makes the host end at once with that code, FAKE_UID is the user id, and FAKE_SYSTEM and
    // FAKE_MACHINE are what uname says.
    private const string FakeCurl = """
        #!/bin/sh
        if [ "$2" != -o ]; then exec cat "$REPO/${2#https://raw.githubusercontent.com/CommanderTvis/tereditor/main/}"; fi
        out=$3
        file=${4##*/}
        echo "$4" >> "$HOME/downloads"
        if [ "${FAKE_FAIL:-}" = "$file" ] || { [ "${FAKE_FAIL:-}" = app ] && [ "$file" != SHA256SUMS ]; }; then echo 'curl: (22) The requested URL returned error: 404' >&2; exit 22; fi
        dir=$(dirname "$out")
        if [ "$file" != SHA256SUMS ]; then cp "$FAKES/app" "$out"; exit 0; fi
        for app in "$dir"/tereditor-nightly*; do
          sum=$(shasum -a 256 "$app" | cut -d' ' -f1)
          [ -z "${FAKE_BAD:-}" ] || sum=$(printf '%064d' 0)
          printf '%064d  %s\n%s  %s\n' 1 "old-${app##*/}" "$sum" "${app##*/}" > "$out"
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
        if [ -n "${FAKE_READ:-}" ]; then IFS= read -r line; echo "read-$line-$((40+2))"; fi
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

    private static void WriteFakes(string scratch)
    {
        var fakes = Directory.CreateDirectory(Path.Combine(scratch, "fakes")).FullName;
        void Fake(string name, string text)
        {
            var file = Path.Combine(fakes, name);
            File.WriteAllText(file, text + "\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Fake("curl", FakeCurl);
        // The script refuses root, and these checks may run as root.
        Fake("id", "#!/bin/sh\necho \"${FAKE_UID:-1000}\"");
        Fake("uname", "#!/bin/sh\nif [ \"$1\" = -s ]; then echo \"${FAKE_SYSTEM:-Linux}\"; else echo \"${FAKE_MACHINE:-x86_64}\"; fi");
        Fake("sysctl", "#!/bin/sh\necho \"${FAKE_ARM:-0}\"");
        Fake("app", FakeApp);
        Fake("host", FakeHost);
        Fake("hdiutil", FakeHdiutil);
        Fake("ditto", "#!/bin/sh\ncp -R \"$1\" \"$2\"");

        // A Mac's programs: shasum and no sha256sum.
        var mac = Directory.CreateDirectory(Path.Combine(scratch, "mac")).FullName;
        foreach (var name in "awk bash cat chmod cp cut date dirname env grep head kill mkdir perl pkill printf ps rm rmdir sed sh shasum sleep tail tr".Split(' '))
            if (new[] { "/usr/bin/", "/bin/" }.Select(folder => folder + name).FirstOrDefault(File.Exists) is { } program) File.CreateSymbolicLink(Path.Combine(mac, name), program);
    }

    // A download cut at the end of any line, or anywhere in the last one, runs nothing, whatever the command was.
    private static void CheckCutScript(string scratch)
    {
        var script = Script("host.sh");
        var last = script.LastIndexOf('\n', script.Length - 2) + 1;
        var cuts = Enumerable.Range(1, last).Where(length => script[length - 1] == '\n').Concat(Enumerable.Range(last + 1, script.Length - last - 2)).ToArray();
        var (home, install, state) = Installed(Path.Combine(scratch, "cut"));
        var empty = Directory.CreateDirectory(Path.Combine(scratch, "cut-empty")).FullName;
        var run = Sh(scratch, $"for n in {string.Join(' ', cuts)}; do head -c $n \"$REPO/scripts/host.sh\" | bash -s -- uninstall 2>/dev/null; head -c $n \"$REPO/scripts/host.sh\" | HOME='{empty}' bash 2>/dev/null; done; echo cuts-done", home);
        Require(run.Output.Trim() == "cuts-done" && File.Exists(Path.Combine(install, "SHA256SUMS")) && Directory.Exists(state) && !Directory.EnumerateFileSystemEntries(empty).Any(), "A cut script must run nothing: " + run.Output);
        Require(script.All(char.IsAscii), "The cut lengths count bytes.");
    }

    private static async Task CheckStartCommands(string scratch)
    {
        var fakes = Path.Combine(scratch, "fakes");
        const string systemPath = "/usr/bin:/bin:/usr/sbin:/sbin";
        await using var terminals = new PtyTerminalService(shell: "/bin/sh");
        var number = 100;
        var shells = Shells();
        foreach (var shell in shells)
            foreach (var (system, asset, path) in new[]
            {
                ("FAKE_SYSTEM=Darwin FAKE_MACHINE=arm64", "tereditor-nightly.dmg", Path.Combine(scratch, "mac")),
                ("FAKE_SYSTEM=Linux FAKE_MACHINE=x86_64", "tereditor-nightly-linux-x64.AppImage", systemPath),
                ("FAKE_SYSTEM=Linux FAKE_MACHINE=aarch64", "tereditor-nightly-linux-arm64.AppImage", systemPath)
            })
            {
                async Task<(Terminal Terminal, string Home, string Install)> Paste(string settings)
                {
                    var home = Path.Combine(scratch, "start" + ++number, "home");
                    Directory.CreateDirectory(home);
                    var terminal = await Terminal.Open(terminals, scratch, number);
                    await terminal.Type($"exec env -i HOME='{home}' REPO='{FindRepo()}' FAKES='{fakes}' PATH='{fakes}:{path}' TERM=dumb {system} {settings} {shell.Path} {shell.Arguments}\n");
                    await terminal.Type("before=$-\n");
                    await terminal.Type(ShellStart + "\n");
                    return (terminal, home, Path.Combine(home, ".tereditor", "host-install"));
                }
                async Task Alive(Terminal terminal, string what)
                {
                    await terminal.Type("[ \"$before\" = \"$-\" ] && echo same-$((40+2))\n");
                    await terminal.Wait("same-42", what + ": the shell stays open with its options unchanged");
                }

                foreach (var (settings, failure, again) in new[]
                {
                    ("FAKE_FAIL=app", "This step failed: download of " + asset, "is not complete. Run the uninstall command"),
                    ("FAKE_FAIL=SHA256SUMS", "This step failed: download of SHA256SUMS", "is not complete. Run the uninstall command"),
                    ("FAKE_BAD=1", "This step failed: checksum check of " + asset, "is not complete. Run the uninstall command"),
                    ("FAKE_EXIT=3", "The host stopped with exit code 3.", "Starting the installed host."),
                    ("FAKE_UID=0", "Run this as a normal user, not as root.\r", "Run this as a normal user, not as root.\r")
                })
                {
                    var what = $"{shell.Path}, {system}, {settings}";
                    var (terminal, home, _) = await Paste(settings);
                    await using var closing = terminal;
                    await terminal.Wait(failure, what);
                    await Alive(terminal, what);
                    Require(File.Exists(Path.Combine(home, "host.ran")) == (settings == "FAKE_EXIT=3"), what + ": a failed step starts no host.");
                    await terminal.Type(ShellStart + "\n");
                    await terminal.Wait(again, what + ", again");
                    await Alive(terminal, what + ", again");
                    Require(File.Exists(Path.Combine(home, "host.ran")) == (settings == "FAKE_EXIT=3"), what + ": a second run starts no unfinished install.");
                }

                foreach (var interrupt in new[] { false, true })
                {
                    var what = $"{shell.Path}, {system}, " + (interrupt ? "Ctrl+C" : "uninstall");
                    var (terminal, home, install) = await Paste(interrupt ? "" : "FAKE_READ=1");
                    await using var closing = terminal;
                    await terminal.Wait("fake host 42 ready", what);
                    string[] Ran() => File.ReadAllText(Path.Combine(home, "host.ran")).Trim().Split(' ', 3);
                    var ran = Ran();
                    Require(File.ReadAllText(Path.Combine(install, "host.pid")).Trim() == ran[0] && ran[1] == "--host-only" && Path.GetFileName(ran[2]) == Path.GetFileName(scratch), what + ": host.pid holds the host's process id, and the host serves the current folder: " + string.Join(' ', ran));
                    var downloads = File.ReadAllLines(Path.Combine(home, "downloads"));
                    Require(downloads.Select(link => link.Split('/')[^1]).SequenceEqual([asset, "SHA256SUMS"]) && !File.Exists(Path.Combine(install, asset)), what + ": it downloads this system's build and keeps no archive: " + string.Join(' ', downloads));
                    if (interrupt)
                    {
                        await terminal.CtrlC();
                        await Alive(terminal, what);
                        await Stopped(scratch, ran[0], what + ": Ctrl+C stops the host.");
                        await terminal.Type(ShellStart + "\n");
                        await terminal.Wait("Starting the installed host. To get a newer nightly, uninstall it and run this again.", what);
                        await terminal.Wait("fake host 42 ready", what + ": a second run starts the installed host");
                        Require(Ran()[0] != ran[0] && File.ReadAllLines(Path.Combine(home, "downloads")).Length == downloads.Length, what + ": a second run downloads nothing.");
                        ran = Ran();
                        await terminal.CtrlC();
                        await Alive(terminal, what);
                        await Stopped(scratch, ran[0], what + ": Ctrl+C stops the host that a second run started.");
                    }
                    else
                    {
                        await terminal.Type("hello\n");
                        await terminal.Wait("read-hello-42", what + ": the host reads the terminal, not the script");
                        var twice = Sh(scratch, ShellStart, home, [.. system.Split(' ').Select(setting => (setting.Split('=')[0], setting.Split('=')[1]))]);
                        Require(twice.Code == 1 && twice.Output.Contains($"The host already runs (process {ran[0]})") && File.ReadAllText(Path.Combine(install, "host.pid")).Trim() == ran[0], what + ": a second host does not start beside the first: " + twice.Output);
                    }
                    var run = Sh(scratch, ShellUninstall, home);
                    Require(run.Code == 0 && !Directory.Exists(install) && run.Output.Contains("Stopped the host") != interrupt, what + ": the uninstall removes the install and stops a host that still runs: " + run.Output);
                    if (!interrupt)
                    {
                        await terminal.Wait("The host stopped with exit code", what);
                        await Alive(terminal, what);
                    }
                }
            }

        foreach (var (system, machine, message) in new[] { ("Darwin", "x86_64", "There is no build for Intel Macs."), ("Linux", "riscv64", "There is no build for Linux on riscv64."), ("FreeBSD", "amd64", "There is no build for FreeBSD on amd64.") })
        {
            var home = Directory.CreateDirectory(Path.Combine(scratch, "none-" + system + machine)).FullName;
            var run = Sh(scratch, ShellStart, home, ("FAKE_SYSTEM", system), ("FAKE_MACHINE", machine));
            Require(run.Code == 1 && run.Output.Contains(message) && !Directory.EnumerateFileSystemEntries(home).Any(), $"{system} {machine}: the script says there is no build and leaves nothing behind: {run.Output}");
        }
        {
            // Without a terminal, and from a Rosetta shell: the host still starts, and its exit code is the command's.
            var home = Directory.CreateDirectory(Path.Combine(scratch, "rosetta")).FullName;
            var run = Sh(scratch, ShellStart, home, ("FAKE_SYSTEM", "Darwin"), ("FAKE_MACHINE", "x86_64"), ("FAKE_ARM", "1"), ("FAKE_EXIT", "3"));
            Require(run.Code == 3 && run.Output.Contains("The host stopped with exit code 3."), "The command ends with the host's exit code: " + run.Output);
            var unknown = Sh(scratch, ShellStart + " -s -- purge", home);
            Require(unknown.Code == 1 && unknown.Output.Contains("Unknown command: purge"), "An unknown command does nothing: " + unknown.Output);
        }
        {
            var home = Path.Combine(scratch, "foreign");
            var mine = Path.Combine(Directory.CreateDirectory(Path.Combine(home, ".tereditor", "host-install")).FullName, "mine.txt");
            File.WriteAllText(mine, "x");
            var run = Sh(scratch, ShellStart, home);
            Require(run.Code == 1 && run.Output.Contains("this script did not make it") && File.Exists(mine), "A folder without the marker is not used: " + run.Output);
        }
        Console.WriteLine("Start commands ran in " + string.Join(", ", shells.Select(shell => shell.Path)));
    }
}
