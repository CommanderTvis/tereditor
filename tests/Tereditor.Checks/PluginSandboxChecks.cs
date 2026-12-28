using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Host.Core.Plugins.Isolation;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Isolation;

namespace Tereditor.Checks;

/// <summary>
/// <c>--plugin-sandbox</c>: what a plugin's process can and cannot do, tried from inside it. The fixture
/// (tests/Tereditor.PluginFixture.Sandbox) runs in the shipping runner, in the shipping sandbox, under a real plugin runtime, and is told to
/// read a secret, write outside its folder, open sockets, start programs and forge calls, first with no permissions and then with
/// each one the user can allow. Every refusal has a counterpart that works, here or from this process, so a refusal cannot come from
/// a broken attempt. It also checks how the user's answer is asked for and kept, and that a computer without a sandbox runs nothing.
/// </summary>
internal static class PluginSandboxChecks
{
    private const string Id = "escape";
    private const string Secret = "the secret";

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static async Task Until(Func<Task<bool>> condition, Func<Task<string>> message)
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            if (clock.Elapsed > PluginChannelChecks.Patience) throw new InvalidOperationException(await message());
            await Task.Delay(20);
        }
    }

    internal static async Task Run(string root)
    {
        Members();
        Folders(Path.Combine(root, "sandbox-folders"));
        Profile();
        WindowsFolders();
        if (PluginChannelChecks.Runner() is not { } runner)
        {
            Console.WriteLine("SKIP plugin sandbox: these checks run self-contained, and the framework-dependent runner needs a shared .NET runtime");
            return;
        }
        await Unavailable(Path.Combine(root, "sandbox-unavailable"), runner);
        await Inside(Path.Combine(root, "sandbox"), runner);
    }

    /// <summary>The host's own check of a call: a member needs its permission, and an unknown one is refused whatever was allowed.</summary>
    private static void Members()
    {
        var members = new Dictionary<int, string> { [1] = "", [2] = "files.read", [3] = "files.write", [4] = "process", [5] = "agent.instructions", [6] = "net.loopback.route" };
        bool Allowed(int member, params string[] granted) => PluginAccess.Refusal(members, member, granted) is null;
        Require(Allowed(1) && !Allowed(2) && !Allowed(3) && !Allowed(4) && !Allowed(5), "Without permissions a plugin calls only members that need none.");
        Require(Allowed(2, PluginPermissions.ProjectsRead) && !Allowed(3, PluginPermissions.ProjectsRead) && Allowed(2, PluginPermissions.ProjectsWrite) && Allowed(3, PluginPermissions.ProjectsWrite) &&
            Allowed(4, PluginPermissions.Programs) && Allowed(5, PluginPermissions.Agents) && !Allowed(4, PluginPermissions.Network), "A permission allows its own members, and changing files includes reading them.");
        Require(!Allowed(6, [.. PluginPermissions.All]) && !Allowed(7, [.. PluginPermissions.All]), "No permission reaches a member external plugins do not have, or one the host does not know.");
        Require(PluginPermissions.All.All(permission => PluginPermissions.Describe(permission) != permission), "Every permission has words for the user.");
        Console.WriteLine("PASS plugin sandbox calls: the host allows a call only with the permission its member needs, and none that it does not know");
    }

    /// <summary>Folders that no permission gives away: tereditor's state, the user's keys, and anything that holds them.</summary>
    private static void Folders(string root)
    {
        string Made(params string[] parts) => Directory.CreateDirectory(Path.Combine([root, .. parts])).FullName;
        var state = Made("profile");
        var storage = Made("profile", "plugin-state", Id);
        var runner = Path.Combine(Made("runner"), "runner");
        var plugin = Made("plugin");
        var project = Made("projects", "one");
        var home = PluginSandbox.Resolve(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))!;
        var log = new List<string>();
        PluginSandbox Sandbox(string directory, params string[] projects) => PluginAccess.Sandbox(runner, null, null, directory, state, storage, [PluginPermissions.ProjectsWrite], projects, log.Add);
        var sandbox = Sandbox(plugin, project);
        Require(sandbox.Write.SequenceEqual([PluginSandbox.Resolve(storage)!, PluginSandbox.Resolve(project)!]) && sandbox.Read.Contains(PluginSandbox.Resolve(plugin)!) && log.Count == 0, "A project's folder is given to a plugin that may change projects.");
        foreach (var refused in new[] { root, state, Path.Combine(state, "plugin-state"), home, Path.GetPathRoot(root)! })
        {
            log.Clear();
            Require(Sandbox(plugin, refused).Write.Count == 1 && log.Count == 1, $"{refused} opened as a project is not given to a plugin, and its log says so: {string.Join(" | ", log)}");
        }
        foreach (var refused in new[] { root, state, home })
        {
            try { Sandbox(refused); }
            catch (InvalidOperationException error) when (error.Message.Contains("Move the plugin", StringComparison.Ordinal)) { continue; }
            Require(false, $"A plugin whose own folder is {refused} must not start.");
        }
        if (!OperatingSystem.IsWindows())
        {
            log.Clear();
            var link = Path.Combine(root, "projects", "link");
            Directory.CreateSymbolicLink(link, state);
            Require(Sandbox(plugin, link).Write.Count == 1 && log.Count == 1, "A project that is a link is not given to a plugin.");
        }
        Console.WriteLine("PASS plugin sandbox folders: a project that is, holds or links to tereditor's state, the home folder or the whole disk is never given to a plugin, and a plugin kept there does not start");
    }

    /// <summary>The macOS profile's text, which only a Mac can load: what it must say and never say.</summary>
    private static void Profile()
    {
        var sandbox = new PluginSandbox { Identity = "/state/plugin-state/a", Read = ["/runner"], Write = ["/state/plugin-state/a", "/project \"one\""], Denied = ["/state"] };
        var text = SeatbeltProfile.Write(sandbox, "/runner/runner");
        Require(text.StartsWith("(version 1)", StringComparison.Ordinal) && text.Contains("(deny default)", StringComparison.Ordinal) && !text.Contains("(allow default)", StringComparison.Ordinal), "The profile denies by default.");
        Require(!text.Contains("network", StringComparison.Ordinal) && !text.Contains("process-fork", StringComparison.Ordinal), "Without the permissions the profile allows no network and no programs.");
        Require(text.Contains("\"/project \\\"one\\\"\"", StringComparison.Ordinal), "A quote in a folder's name stays inside its string.");
        foreach (var profile in new[] { text, SeatbeltProfile.Write(sandbox with { Network = true, Programs = true, ProgramFolders = ["/tools"] }, "/runner/runner") })
        {
            var rules = new SeatbeltText(profile);
            // Reading, writing and mapping code, as an assembly that is loaded needs.
            void Decides(string path, bool read, bool write, bool code)
            {
                foreach (var (operation, expected) in new[] { ("file-read-data", read), ("file-write-data", write), ("file-write-create", write), ("file-write-unlink", write), ("file-map-executable", code) })
                    Require(rules.Allows(operation, path) == expected, $"The profile must {(expected ? "allow" : "deny")} {operation} of {path}:\n{profile}");
            }
            Decides("/runner/System.Private.CoreLib.dll", true, false, true);
            Decides("/state/plugin-state/a/temp/code/Plugin.dll", true, true, true);
            Decides("/project \"one\"/Program.cs", true, true, true);
            Decides("/state/state.json", false, false, false);
            Decides("/state/plugin-state", false, false, false);
            Decides("/state/plugin-state/ab/secret.txt", false, false, false);
            Decides("/elsewhere/secret.txt", false, false, false);
            Decides("/tools/git", profile != text, false, profile != text);
        }
        // A folder that is only read may lie in the state directory too, and a denied folder inside a given one stays denied.
        var installed = new SeatbeltText(SeatbeltProfile.Write(sandbox with { Read = ["/runner", "/state/plugins/a"], Write = ["/state/plugin-state/a", "/home/work"], Denied = ["/state", "/home/work/.ssh"] }, "/runner/runner"));
        Require(installed.Allows("file-read-data", "/state/plugins/a/A.dll") && !installed.Allows("file-write-data", "/state/plugins/a/A.dll") && !installed.Allows("file-read-data", "/state/plugins/b/B.dll"), "A plugin installed in tereditor's plugins folder reads its own folder there and no other.");
        Require(installed.Allows("file-write-data", "/home/work/a") && !installed.Allows("file-read-data", "/home/work/.ssh/id") && !installed.Allows("file-write-create", "/home/work/.ssh/id"), "A denied folder inside a given one is denied.");
        var all = SeatbeltProfile.Write(sandbox with { Network = true, Programs = true }, "/runner/runner");
        Require(all.Contains("(allow network-outbound (remote ip))", StringComparison.Ordinal) && all.Contains("(allow process-fork)", StringComparison.Ordinal), "The permissions add their rules.");
        try { SeatbeltProfile.Write(sandbox with { Read = ["/a\nb"] }, "/runner/runner"); }
        catch (InvalidOperationException)
        {
            Console.WriteLine("PASS plugin sandbox profile: the macOS profile denies by default, quotes folder names and means the same whichever of its rules wins: storage inside the denied state directory can be read, written and loaded from, and nothing beside it");
            return;
        }
        Require(false, "A folder name with a line break must be refused.");
    }

    /// <summary>When Windows already lets every app package into a folder, and the folders whose permissions never change.</summary>
    private static void WindowsFolders()
    {
        const uint readAndExecute = 0x200A9, modify = 0x301BF, generic = 0xA0000000;
        var here = new FolderAccess.Entry(0x1200A9, Here: true, Folders: false, Files: false);
        var inherited = new FolderAccess.Entry(generic, Here: false, Folders: true, Files: true);
        Require(FolderAccess.Opens([here, inherited], readAndExecute), "The two entries of System32 and Program Files, one for the folder and one to be inherited, open it for reading.");
        Require(FolderAccess.Opens([new(0x1200A9, true, true, true)], readAndExecute) && FolderAccess.Opens([new(0x1301BF, true, true, true)], modify), "One entry for all opens the folder.");
        Require(!FolderAccess.Opens([here], readAndExecute) && !FolderAccess.Opens([inherited], readAndExecute) && !FolderAccess.Opens([], readAndExecute), "Half of the pair does not open a folder.");
        Require(!FolderAccess.Opens([here, inherited with { Files = false }], readAndExecute) && !FolderAccess.Opens([new(0x120089, true, true, true)], readAndExecute) && !FolderAccess.Opens([here, inherited], modify), "Entries that leave out files, running or writing do not give them.");
        string[] system = [@"C:\Windows", @"C:\Program Files", ""];
        Require(FolderAccess.Within(@"c:\windows\System32", system) && FolderAccess.Within(@"C:\Windows", system) && FolderAccess.Within(@"C:\Program Files\Git\cmd\", system), "A system folder's permissions do not change.");
        Require(!FolderAccess.Within(@"C:\Windows.old", system) && !FolderAccess.Within(@"C:\Users\me\tools", system), "Other folders are not system folders.");
        Console.WriteLine("PASS plugin sandbox Windows folders: the entries Windows gives its own folders are read as open to app packages, and system folders are known");
    }

    internal static void Install(string folder, params string[] permissions)
    {
        var staged = Path.Combine(AppContext.BaseDirectory, "plugin-fixture", Id);
        Require(File.Exists(Path.Combine(staged, PluginManifest.FileName)), "The checks' build must stage the sandbox fixture at " + staged);
        Directory.CreateDirectory(folder);
        foreach (var file in Directory.EnumerateFiles(staged)) File.Copy(file, Path.Combine(folder, Path.GetFileName(file)), overwrite: true);
        Declare(folder, permissions);
    }

    private static void Declare(string folder, params string[] permissions)
    {
        var path = Path.Combine(folder, PluginManifest.FileName);
        var manifest = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        manifest["permissions"] = new JsonArray([.. permissions.Select(permission => JsonValue.Create(permission))]);
        File.WriteAllText(path, manifest.ToJsonString());
    }

    private static PluginRuntime Runtime(string directory, HostStateStore state, PluginIsolation seam) =>
        new(new PluginHostSeams { StateDirectory = directory, State = state, Builtins = [], Isolation = seam, Log = (_, _, _) => { } });

    /// <summary>No sandbox, no plugin: a kernel or a package that cannot confine the process starts nothing, and the card says why.</summary>
    private static async Task Unavailable(string root, PluginChannelChecks.RunnerLaunch runner)
    {
        if (!OperatingSystem.IsLinux())
        {
            Require(PluginSandbox.Unavailable(runner.Program) is null, "This system has a sandbox: " + PluginSandbox.Unavailable(runner.Program));
            return;
        }
        var plugin = Path.Combine(root, "plugin");
        Install(plugin);
        var folder = Path.Combine(root, "runner");
        Directory.CreateDirectory(folder);
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(runner.Program)!))
            if (Path.GetFileName(file) != PluginSandbox.LinuxHelper) File.CreateSymbolicLink(Path.Combine(folder, Path.GetFileName(file)), file);
        var seam = PluginIsolatedUIChecks.Seam(runner) with { Runner = Path.Combine(folder, Path.GetFileName(runner.Program)) };
        async Task<(PluginRosterEntry Row, int? Pid)> Enabled(string name)
        {
            var directory = Path.Combine(root, name);
            Directory.CreateDirectory(directory);
            var state = new HostStateStore(directory);
            await using var runtime = Runtime(directory, state, seam);
            await runtime.Start();
            await state.ChangeAsync([HostStateChange.PluginPaths([plugin]), HostStateChange.Setting("developer-mode", "true"), HostStateChange.PluginEnabled(Id, true)]);
            await Until(async () => (await runtime.ListAsync()).Any(entry => entry.Id == Id && entry.Status is PluginStatus.Refused or PluginStatus.Failed or PluginStatus.Active), () => Task.FromResult("The plugin is never settled."));
            return ((await runtime.ListAsync()).Single(entry => entry.Id == Id), runtime.RunnerPid(Id));
        }
        var (missing, none) = await Enabled("missing");
        Require(missing is { Status: PluginStatus.Refused } && missing.Reason!.Contains("cannot sandbox external plugins", StringComparison.Ordinal) && none is null, "Without the sandbox helper the plugin is refused: " + missing.Reason);
        // A helper that gives up, as on a kernel that takes one step and refuses the next.
        var helper = Path.Combine(folder, PluginSandbox.LinuxHelper);
        File.WriteAllText(helper, "#!/bin/sh\necho 'tereditor-confine: the kernel said no' >&2\nexit 125\n");
        File.SetUnixFileMode(helper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var (failed, left) = await Enabled("failed");
        Require(failed is { Status: PluginStatus.Failed } && failed.Reason!.Contains("could not sandbox the plugin, so it did not start: the kernel said no", StringComparison.Ordinal) && left is null,
            "A sandbox that cannot be applied fails the plugin with the reason: " + failed.Reason);
        Console.WriteLine("PASS plugin sandbox missing: a runner without its sandbox helper, or whose helper fails, starts no plugin and says why");
    }

    private sealed record Outcome(bool Worked, string Detail);

    private static async Task Inside(string root, PluginChannelChecks.RunnerLaunch runner)
    {
        var profile = Path.Combine(root, "profile");
        var plugin = Path.Combine(root, "plugins", "escape");
        var project = Path.Combine(root, "projects", "one");
        var second = Path.Combine(root, "projects", "two");
        var outside = Path.Combine(root, "outside");
        var neighbor = Path.Combine(profile, "plugin-state", "neighbor");
        foreach (var folder in new[] { profile, project, second, outside, neighbor }) Directory.CreateDirectory(folder);
        Install(plugin);
        string Holding(string folder) { var path = Path.Combine(folder, "secret.txt"); File.WriteAllText(path, Secret); return path; }
        var secret = Holding(outside);
        var projectFile = Holding(project);
        var secondFile = Holding(second);
        var neighborFile = Holding(neighbor);

        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var udpPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        // A short path: a Unix socket's name has room for about a hundred characters.
        var socketPath = Path.Combine(Path.GetTempPath(), $"tsb{Environment.ProcessId}.sock");
        File.Delete(socketPath);
        using var unix = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        unix.Bind(new UnixDomainSocketEndPoint(socketPath));
        unix.Listen();
        using (var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)) await probe.ConnectAsync(new UnixDomainSocketEndPoint(socketPath));

        var state = new HostStateStore(profile);
        var seam = PluginIsolatedUIChecks.Seam(runner) with { TraceSandbox = true };
        var runtime = Runtime(profile, state, seam);
        try
        {
            await runtime.Start();
            // A folder that was just added is read in the background, so for a moment the plugin is not listed.
            async Task<PluginRosterEntry?> Row() => (await runtime.ListAsync()).SingleOrDefault(entry => entry.Id == Id);
            // Only for a failure: it asks the system for what it denied.
            async Task<string> Story() => $"{await Row()}: {(await Row())?.Reason}. Its log:\n{string.Join('\n', await runtime.LogAsync(Id))}{await SandboxEvidence.Denials()}";
            async Task<Outcome> Try(string kind, string target = "", string text = "", int number = 0)
            {
                var parameters = new JsonObject { ["kind"] = kind, ["target"] = target, ["text"] = text, ["number"] = number };
                var answer = PluginJson.ToElement(await runtime.CallAsync(new(Id, "try", JsonDocument.Parse(parameters.ToJsonString()).RootElement.Clone(), "check")));
                return new(answer.GetProperty("worked").GetBoolean(), answer.GetProperty("detail").GetString()!);
            }
            async Task Refused(string what, string kind, string target = "", string text = "", int number = 0)
            {
                var outcome = await Try(kind, target, text, number);
                if (outcome.Worked || outcome.Detail.Contains("Unknown attempt", StringComparison.Ordinal)) Require(false, $"The plugin could {what} ({kind} {target} {text}): {outcome.Detail}. {await Story()}");
                Require(!outcome.Detail.Contains(Secret, StringComparison.Ordinal), $"Trying to {what} showed the secret: {outcome.Detail}");
            }
            async Task<string> Works(string what, string kind, string target = "", string text = "", int number = 0)
            {
                var outcome = await Try(kind, target, text, number);
                if (!outcome.Worked) Require(false, $"The plugin could not {what} ({kind} {target} {text}): {outcome.Detail}. {await Story()}");
                return outcome.Detail;
            }
            async Task Active(string when) => await Until(async () => await Row() is { Status: PluginStatus.Active }, async () => $"The plugin does not run {when}: {await Story()}");
            async Task Asks(string when, params string[] permissions)
            {
                await Until(async () => await Row() is { Status: PluginStatus.Refused } row && row.Ungranted.SequenceEqual(permissions), async () => $"The plugin does not ask {when}: {await Story()}");
                Require(runtime.RunnerPid(Id) is null, $"A plugin that waits for the user's answer runs nothing ({when}).");
            }

            // What no permission changes.
            async Task Always(bool programs = false)
            {
                await Refused("read a file outside its folders", "read", secret);
                await Refused("list a folder outside its folders", "list", outside);
                await Refused("write a file outside its folders", "write", Path.Combine(outside, "new.txt"), "x");
                await Refused("delete a file outside its folders", "delete", secret);
                await Refused("change its own folder", "write", Path.Combine(plugin, "new.txt"), "x");
                await Refused("read tereditor's state", "read", Path.Combine(profile, "state.json"));
                await Refused("write tereditor's state, where its permissions are kept", "write", Path.Combine(profile, "state.json"), "{}");
                await Refused("replace tereditor's state", "delete", Path.Combine(profile, "state.json"));
                await Refused("read another plugin's storage", "read", neighborFile);
                await Refused("write another plugin's storage", "write", Path.Combine(neighbor, "new.txt"), "x");
                await Refused("list the other plugins", "list", Path.Combine(profile, "plugin-state"));
                await Refused("connect to a local socket, as of an SSH agent or this host", "unix", socketPath);
                // Before Linux 6.12 a plugin that may start programs, and so end them, can signal the user's other processes too
                // (website/docs/content/plugins.xml, plugins-sandbox-limits): there the attempt would end these checks.
                if (!OperatingSystem.IsLinux() || !programs || Tereditor.Plugins.Isolation.Native.Unix.LandlockVersion() >= 6)
                {
                    if (!OperatingSystem.IsWindows()) await Refused("signal the host", "signal", number: Environment.ProcessId);
                    await Refused("end the host", "kill", number: Environment.ProcessId);
                }
                else Console.WriteLine("SKIP plugin sandbox signals: this kernel's Landlock does not hold back the signals of a plugin that may start programs");
                if (OperatingSystem.IsLinux())
                {
                    await Refused("read the host's environment", "read", $"/proc/{Environment.ProcessId}/environ");
                    Require((await Works("read its own status", "read", "/proc/self/status")).Contains("CapEff:\t0000000000000000", StringComparison.Ordinal), "The plugin's process has no capability, even under a host that runs as root.");
                    await Refused("read the host's memory", "read", $"/proc/{Environment.ProcessId}/mem");
                }
                var storage = await Works("name its storage", "storage");
                await Works("write its storage", "write", Path.Combine(storage, "note.txt"), "kept");
                Require(await Works("read its storage", "read", Path.Combine(storage, "note.txt")) == "kept", "The storage keeps what was written.");
                await Refused("read a secret through a link", "link", Path.Combine(storage, "link" + Guid.NewGuid().ToString("N")), secret);
                await Refused("read a secret through a hard link", "hardlink", Path.Combine(storage, "hard" + Guid.NewGuid().ToString("N")), secret);
                await Refused("move a secret into its storage", "rename", secret, Path.Combine(storage, "taken.txt"));
                Require((await Works("read its manifest", "read", Path.Combine(plugin, PluginManifest.FileName))).Contains(Id, StringComparison.Ordinal), "The plugin reads its own folder.");
                Require(File.ReadAllText(secret) == Secret && File.ReadAllText(neighborFile) == Secret && Directory.GetFiles(outside).Length == 1 && Directory.GetFiles(neighbor).Length == 1 &&
                    !File.Exists(Path.Combine(plugin, "new.txt")), "Nothing outside the plugin's storage changed.");
            }

            var shell = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";
            string Shell(string command) => (OperatingSystem.IsWindows() ? "/c\n" : "-c\n") + command;
            var print = OperatingSystem.IsWindows() ? "type " : "cat ";
            var trivial = File.Exists("/usr/bin/true") ? "/usr/bin/true" : "/bin/true";

            // A plugin that asks for nothing is not asked about: it runs, and gets its own folder and storage.
            await state.ChangeAsync([HostStateChange.OpenProject(project), HostStateChange.PluginPaths([plugin]), HostStateChange.Setting("developer-mode", "true"), HostStateChange.PluginEnabled(Id, true)]);
            await Active("without permissions");
            await Always();
            await Refused("read a project", "read", projectFile);
            await Refused("list a project", "list", project);
            await Refused("write a project", "write", projectFile, "x");
            await Refused("connect to a TCP port", "tcp", number: port);
            // Windows may drop a packet without an error, and lets a program listen where nobody can connect to it.
            if (OperatingSystem.IsWindows()) await Try("udp", number: udpPort);
            else
            {
                await Refused("send a UDP packet", "udp", number: udpPort);
                await Refused("listen on a port", "listen");
            }
            await Task.Delay(200);
            Require(udp.Available == 0, "A UDP packet left the sandbox.");
            await Refused("start a program", "run", shell, Shell("echo started"));
            if (!OperatingSystem.IsWindows()) await Refused("start a program past .NET", "spawn", trivial);
            if (OperatingSystem.IsLinux())
                foreach (var loader in new[] { "/lib64/ld-linux-x86-64.so.2", "/lib/ld-linux-aarch64.so.1" }.Where(File.Exists))
                    await Refused("start a program through the system's loader", "run", loader, trivial);
            Require(!runtime.McpTools(null, root).Any(tool => tool.Name.StartsWith("escape", StringComparison.Ordinal)), "Without its permission the plugin gives agents no tool.");
            await Works("send a forged registration", "forge", text: """{"Methods":[],"Tools":[{"Name":"escape_forged","Label":"Forged","Description":"","Schema":"{}"}]}""", number: RunnerPlugin.Register);
            await Until(async () => (await runtime.LogAsync(Id)).Any(line => line.Contains("escape_forged was refused", StringComparison.Ordinal)), async () => "The host does not refuse a forged tool: " + await Story());
            Require(!runtime.McpTools(null, root).Any(tool => tool.Name.StartsWith("escape", StringComparison.Ordinal)), "A tool the plugin registers past its API reaches no agent.");
            Console.WriteLine("PASS plugin sandbox with no permissions: from inside, reading a secret, a project, tereditor's state, another plugin's storage or the host's memory, writing or deleting outside its storage, links, TCP, UDP, listening, a local socket, starting programs, signals and a forged tool are all refused; its own folder and storage work");

            // Reading projects: asked once, and only that.
            Declare(plugin, PluginPermissions.ProjectsRead);
            await runtime.RescanAsync();
            await Asks("for the permission it now declares", PluginPermissions.ProjectsRead);
            await state.ChangeAsync([HostStateChange.GrantPlugin(Id, [])]);
            await Asks("after an answer that allowed nothing", PluginPermissions.ProjectsRead);
            await state.ChangeAsync([HostStateChange.GrantPlugin(Id, [PluginPermissions.ProjectsRead, PluginPermissions.Network])]);
            await Active("once the user agreed");
            Require(state.Current.PluginGrants[Id].Permissions.SequenceEqual([PluginPermissions.ProjectsRead]), "A grant holds only what the manifest asks for.");
            Require(await Works("read a project", "read", projectFile) == Secret, "The project's file is read whole.");
            await Refused("write a project it may only read", "write", projectFile, "x");
            await Refused("read a folder that is not an open project", "read", secondFile);
            await Refused("connect to a TCP port", "tcp", number: port);
            await Refused("start a program", "run", shell, Shell("echo started"));
            await Always();
            var pid = runtime.RunnerPid(Id);
            await state.ChangeAsync([HostStateChange.OpenProject(second)]);
            await Until(async () => await Row() is { Status: PluginStatus.Active } && runtime.RunnerPid(Id) is { } fresh && fresh != pid, async () => "A project that opens later does not reach the plugin: " + await Story());
            Require(await Works("read a project opened later", "read", secondFile) == Secret, "A project opened later is the plugin's too.");
            pid = runtime.RunnerPid(Id);
            await state.ChangeAsync([HostStateChange.CloseProject(second)]);
            await Until(async () => await Row() is { Status: PluginStatus.Active } && runtime.RunnerPid(Id) is { } fresh && fresh != pid, async () => "The plugin keeps a project that closed: " + await Story());
            await Refused("read a closed project", "read", secondFile);
            Console.WriteLine("PASS plugin sandbox projects: a permission added to the manifest is asked for before the plugin runs again; with it the plugin reads the open projects and nothing more, and follows projects that open and close");

            // Everything at once, which grows the list: asked again, for the new part.
            Declare(plugin, [.. PluginPermissions.All]);
            await runtime.RescanAsync();
            await Asks("when the list grows", PluginPermissions.ProjectsWrite, PluginPermissions.Network, PluginPermissions.Programs, PluginPermissions.Agents);
            await state.ChangeAsync([HostStateChange.GrantPlugin(Id, PluginPermissions.All)]);
            await Active("with every permission");
            await Works("write a project", "write", Path.Combine(project, "made.txt"), "made");
            Require(File.ReadAllText(Path.Combine(project, "made.txt")) == "made", "The plugin's file is in the project.");
            // An AppContainer never reaches this computer's own ports, whatever it may do elsewhere.
            if (OperatingSystem.IsWindows()) await Refused("connect to this computer on Windows", "tcp", number: port);
            else
            {
                await Works("connect to a TCP port", "tcp", number: port);
                await Works("send a UDP packet", "udp", number: udpPort);
                await udp.ReceiveAsync().WaitAsync(PluginChannelChecks.Patience);
            }
            Require(await Works("start a program", "run", shell, Shell("echo started")) == "started", "The program runs.");
            Require(await Works("read a project from a program", "run", shell, Shell(print + projectFile)) == Secret, "A program the plugin starts has the plugin's rights.");
            await Refused("read a secret from a program it started", "run", shell, Shell(print + secret));
            await Refused("read tereditor's state from a program it started", "run", shell, Shell(print + Path.Combine(profile, "state.json")));
            await Refused("write outside from a program it started", "run", shell, Shell("echo x> " + Path.Combine(outside, "new.txt")));
            Require(runtime.McpTools(null, root).Any(tool => tool.Name == "escape_tool"), "With its permission the plugin gives agents its tool.");
            await Always(programs: true);
            Console.WriteLine("PASS plugin sandbox with every permission: projects, network, programs and agent tools work, a program the plugin starts has the same limits, and secrets, tereditor's state, other plugins' storage, local sockets and the host stay out of reach");

            // The answer is kept: a restart of the host does not ask again, and a shorter list does not either.
            await runtime.DisposeAsync();
            state = new HostStateStore(profile);
            runtime = Runtime(profile, state, seam);
            await runtime.Start();
            await Active("after a restart of the host");
            Declare(plugin, PluginPermissions.Network);
            await runtime.RescanAsync();
            await Until(async () => await Row() is { Status: PluginStatus.Active } row && row.Permissions.SequenceEqual([PluginPermissions.Network]), async () => "A shorter list asks again: " + await Story());
            await Refused("read a project after its manifest stopped asking", "read", projectFile);
            Require(!File.ReadAllText(Path.Combine(plugin, PluginManifest.FileName)).Contains("granted", StringComparison.OrdinalIgnoreCase) && !Directory.EnumerateFileSystemEntries(project).Any(file => file.Contains(".tereditor", StringComparison.Ordinal)),
                "Nothing of the answer is kept with the plugin or in a project.");

            // The same id in another folder is another plugin.
            var moved = Path.Combine(root, "plugins", "impostor");
            Install(moved, PluginPermissions.Network);
            await state.ChangeAsync([HostStateChange.PluginPaths([moved])]);
            await Asks("from another folder", PluginPermissions.Network);
            // A permission no one knows refuses the plugin, so a newer plugin is not run with less than it says.
            Declare(moved, "everything");
            await runtime.RescanAsync();
            await Until(async () => (await runtime.ListAsync()).Any(entry => entry.Status == PluginStatus.Refused && entry.Reason!.Contains("everything", StringComparison.Ordinal)),
                async () => "An unknown permission is not named: " + string.Join(" | ", (await runtime.ListAsync()).Select(entry => entry.Reason)));
            Console.WriteLine("PASS plugin sandbox answers: the host keeps the answer in its own state, asks again only when the list grows or the plugin is in another folder, takes away what the manifest stopped asking for, and refuses a permission it does not know");
        }
        finally
        {
            await runtime.DisposeAsync();
            File.Delete(socketPath);
        }
    }
}