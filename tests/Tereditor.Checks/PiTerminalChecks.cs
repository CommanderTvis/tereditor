using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Pi;
using Tereditor.Plugins.Pi.Host;
using Tereditor.Plugins.Pi.UI;

namespace Tereditor.Checks;

/// <summary>
/// Pi in a terminal (Settings › Pi › Presentation: Terminal): the setting and its default, the launch line with and without a model source,
/// the pinned Pi's program, resume and revive, the agent record's session, and the browser tab that has no terminal for Pi.
/// </summary>
internal static class PiTerminalChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("pi terminal: " + message);
    }

    internal static async Task RunHost(string root)
    {
        Directory.CreateDirectory(root);
        Setting();
        Line();
        Resume();
        await Browser(root);
        // The lines are POSIX shell lines run by fixture scripts; a Windows host types its line into the shell and is not covered here.
        if (OperatingSystem.IsWindows()) return;
        await ModelSource(root);
        await Program(root);
    }

    // The presentation is stored with Pi's settings: chat by default, also for settings saved before it existed, and terminal survives a round trip.
    private static void Setting()
    {
        Require(new PiSettings().Presentation == PiPresentations.Chat, "A fresh setup keeps today's presentation: the chat view.");
        var options = new JsonSerializerOptions { TypeInfoResolver = JsonTypeInfoResolver.Combine([.. PiContract.Contract.Json]) };
        var info = (JsonTypeInfo<PiSettings>)options.GetTypeInfo(typeof(PiSettings));
        Require(JsonSerializer.Deserialize("{}", info)!.Presentation == PiPresentations.Chat, "Settings saved before the choice existed read as the chat view.");
        var saved = JsonSerializer.Serialize(new PiSettings { Presentation = PiPresentations.Terminal }, info);
        Require(JsonSerializer.Deserialize(saved, info)!.Presentation == PiPresentations.Terminal, "The terminal choice is saved and read back: " + saved);
        Require(PiPresentations.InTerminal(new() { Presentation = PiPresentations.Terminal }, null) && !PiPresentations.InTerminal(new(), new PiStatus(true, "pi")),
            "Only the terminal choice starts Pi in a terminal.");
    }

    private static PiLaunchOptions Options() => new()
    {
        UiLaunch = true,
        Model = "anthropic/claude-opus-5-5",
        Thinking = "high",
        Codemode = true,
        McpExtension = "/home/u/.tereditor/pi/tereditor-mcp.mjs",
        SessionId = "0123abcd",
        SystemPrompt = "Use tereditor's tools.",
        InitialPrompt = "Fix the build",
        Images = ["/tmp/shot one.png"]
    };

    // The line Pi's terminal interface starts with: the same Pi and choices as a chat, tereditor's extension and a session id of its own.
    private static void Line()
    {
        var line = PiLaunch.Line("pi", Options());
        Require(line == "TEREDITOR_UI_LAUNCH=pi pi --session-id 0123abcd --model anthropic/claude-opus-5-5 --thinking high --tools +codemode -e /home/u/.tereditor/pi/tereditor-mcp.mjs"
            + " --append-system-prompt 'Use tereditor'\\''s tools.' -- '@/tmp/shot one.png' 'Fix the build'", "The terminal line carries the settings, the extension and the opening prompt: " + line);
        var bare = PiLaunch.Line(" ", new() { SessionId = "s1" });
        Require(bare == "pi --session-id s1", "Blank settings add no flag, and a blank command runs pi: " + bare);
        Require(PiLaunch.Line("pi", Options() with { Windows = true }).StartsWith("pi --session-id", StringComparison.Ordinal), "A Windows line has no UI marker.");
        // The pinned Pi starts through the program the host wrote; a model source that starts its own Pi blocks it, as it blocks a chat.
        var pinned = PiLaunch.Line(PiLaunch.ShellQuote("/home/u/.tereditor/pi/shim/bin/pi"), new() { Managed = true, SessionId = "s1" });
        Require(pinned == "/home/u/.tereditor/pi/shim/bin/pi --session-id s1", "The pinned Pi runs through its program: " + pinned);
        var replacer = new AgentLaunchContribution { Wrapper = ["tool", "run", "pi", "--"], ReplacesExecutable = true, Provider = "Some launcher" };
        var blocked = PiLaunch.Line("/home/u/.tereditor/pi/shim/bin/pi", new() { Managed = true, Contributions = [replacer] });
        Require(blocked == AgentLaunchComposition.BlockedCommand(PiLaunch.ManagedBlock([replacer])!) && blocked.Contains("Some launcher starts Pi itself", StringComparison.Ordinal),
            "A model source that starts its own Pi blocks the pinned Pi in a terminal too: " + blocked);
        var refused = PiLaunch.Line("pi", Options() with { Contributions = [new() { BlockedReason = "Central is not signed in." }] });
        Require(refused == AgentLaunchComposition.BlockedCommand("Central is not signed in."), "A blocked contribution runs only the line that says why: " + refused);
    }

    // A model source sets Pi's agent directory (its models file and key helper) through a contribution; the line carries it to the process.
    private static async Task ModelSource(string root)
    {
        var directory = Path.Combine(root, "source");
        Directory.CreateDirectory(directory);
        var agent = Path.Combine(directory, "providers", "pi", "agent");
        var source = new AgentLaunchContribution { Environment = new Dictionary<string, string> { ["PI_CODING_AGENT_DIR"] = agent }, Provider = "Work gateway" };
        var gateway = new AgentLaunchContribution { Arguments = ["-e", "/x/jetbrains-central.run.ts"], Provider = "JetBrains (Air Gateway)" };
        var line = PiLaunch.Line("pi", new() { UiLaunch = true, SessionId = "s1", Contributions = [source, gateway] });
        Require(line == $"TEREDITOR_UI_LAUNCH=pi PI_CODING_AGENT_DIR={agent} pi -e /x/jetbrains-central.run.ts --session-id s1", "A model source's variable and arguments wrap the pi word: " + line);
        var without = PiLaunch.Line("pi", new() { UiLaunch = true, SessionId = "s1" });
        Require(without == "TEREDITOR_UI_LAUNCH=pi pi --session-id s1", "Without a model source Pi starts with its own provider: " + without);
        // The shell hands both to Pi: a fixture pi records what it got.
        var fake = Path.Combine(directory, "pi");
        File.WriteAllText(fake, "#!/bin/sh\nprintf '%s\\n' \"$@\" > \"$(dirname \"$0\")/argv.txt\"\nprintf '%s|%s' \"$PI_CODING_AGENT_DIR\" \"$TEREDITOR_UI_LAUNCH\" > \"$(dirname \"$0\")/env.txt\"\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var run = await Shell(line, directory);
        Require(run.Code == 0 && File.ReadAllText(Path.Combine(directory, "env.txt")) == agent + "|pi"
            && File.ReadAllLines(Path.Combine(directory, "argv.txt")).SequenceEqual(["-e", "/x/jetbrains-central.run.ts", "--session-id", "s1"]),
            "Pi gets the model source's agent directory, the UI marker and the contributed extension: " + run.Output);
        var custom = PiLaunch.Line("node /opt/pi/cli.js", new() { SessionId = "s1", Contributions = [source] });
        Require(custom == "node /opt/pi/cli.js --session-id s1", "A custom command whose program is not pi keeps its own words, as for the other agents: " + custom);
    }

    // A session from the sessions list (a file) resumes with --session; a revived tab opens its own session id again; a fresh start gets a new one.
    private static void Resume()
    {
        var line = PiLaunch.Line("pi", Options() with { ResumeSession = "/home/u/.pi/agent/sessions/--work--/2026_abc.jsonl" });
        Require(line == "TEREDITOR_UI_LAUNCH=pi pi --session /home/u/.pi/agent/sessions/--work--/2026_abc.jsonl --model anthropic/claude-opus-5-5 --thinking high --tools +codemode"
            + " -e /home/u/.tereditor/pi/tereditor-mcp.mjs --append-system-prompt 'Use tereditor'\\''s tools.'", "A resume opens the session file and sends no opening prompt: " + line);
        Require(PiLaunch.SessionOf("node /usr/lib/pi/cli.js --session-id 0123abcd --model m") == "0123abcd"
            && PiLaunch.SessionOf("bun --bun /x/cli.js --session /home/u/s/2026_abc.jsonl -e /x/e.mjs") == "/home/u/s/2026_abc.jsonl"
            && PiLaunch.SessionOf("pi --model m") is null, "The agent record takes the session from the running Pi's command line.");
        var managed = new PiManaged("/home/u/.tereditor/pi/managed", (_, _) => throw new InvalidOperationException("no download"), (_, _) => throw new InvalidOperationException("no lookup"));
        var settings = new PiSettings { Model = "opus", Codemode = false };
        var revived = PiTerminals.ReviveLine(settings, "0123abcd", false, managed, "/ext", [], false);
        Require(revived == "TEREDITOR_UI_LAUNCH=pi pi --session-id 0123abcd --model opus -e /ext/tereditor-mcp.mjs", "A revived tab opens its own session again: " + revived);
        var file = PiTerminals.ReviveLine(settings, "/s/2026_abc.jsonl", false, managed, "/ext", [], false);
        Require(file.Contains("--session /s/2026_abc.jsonl", StringComparison.Ordinal) && !file.Contains("--session-id", StringComparison.Ordinal), "A tab that resumed a file revives it: " + file);
        var fresh = PiTerminals.ReviveLine(settings, "0123abcd", true, managed, "/ext", [], false);
        Require(fresh.Contains("--session-id ", StringComparison.Ordinal) && !fresh.Contains("0123abcd", StringComparison.Ordinal), "Start fresh gets a new session: " + fresh);
        var pinned = PiTerminals.ReviveLine(settings with { Source = PiSources.Managed }, "0123abcd", false, managed, "/ext", [], false);
        Require(pinned.StartsWith("TEREDITOR_UI_LAUNCH=pi " + managed.ShimPath + " --session-id 0123abcd", StringComparison.Ordinal), "A pinned Pi tab revives through the pinned Pi's program: " + pinned);
    }

    // The program the pinned Pi's terminal starts: written for the Bun that is there, it never downloads, and it refuses while the copy is missing.
    private static async Task Program(string root)
    {
        var directory = Path.Combine(root, "program");
        var extensions = Path.Combine(directory, "extensions");
        var install = Path.Combine(directory, "managed");
        var managed = new PiManaged(install, (_, _) => throw new InvalidOperationException("A status read must not download Bun."),
            (_, _) => Task.FromResult(RuntimeResolution.Unavailable(RuntimeKind.Bun, PiManaged.NoBun)));
        var status = await PiTerminals.WithTerminalAsync(new PiStatus(false, "managed") { Source = PiSources.Managed }, new PiSettings { Source = PiSources.Managed },
            managed, (_, _) => Task.FromResult(RuntimeResolution.Unavailable(RuntimeKind.Bun, PiManaged.NoBun)), extensions, message => throw new InvalidOperationException(message));
        Require(status.LaunchCommand == managed.ShimPath && File.Exists(managed.ShimPath) && status.McpExtension == PiTerminals.ExtensionPath(extensions) && File.Exists(status.McpExtension)
            && status.NoTerminal.Length == 0 && !Directory.Exists(install), "The status names the pinned Pi's program and the extension, and downloads nothing.");
        var noBun = await Shell(PiLaunch.ShellQuote(status.LaunchCommand) + " --version", directory);
        Require(noBun.Code == 1 && noBun.Output.Contains(PiManaged.NoBun, StringComparison.Ordinal), "Without Bun the program says so and runs no other Pi: " + noBun.Output);
        var bun = Path.Combine(directory, "bun");
        File.WriteAllText(bun, "#!/bin/sh\necho ran >&2\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(bun, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var program = managed.WriteShim(new RuntimeResolution(RuntimeKind.Bun, true, bun, [], new Dictionary<string, string> { ["BUN_INSTALL"] = directory }, RuntimeSource.System, "", false));
        var text = File.ReadAllText(program);
        Require(text.Contains("export PI_SKIP_VERSION_CHECK='1'", StringComparison.Ordinal) && text.Contains("export PI_SELF_UPDATE_COMMAND=", StringComparison.Ordinal)
            && text.Contains("export BUN_INSTALL=", StringComparison.Ordinal), "The program carries Bun's environment and the switches against updates.");
        var notYet = await Shell(PiLaunch.ShellQuote(program) + " --version", directory);
        Require(notYet.Code == 1 && notYet.Output.Contains(PiManaged.NotDownloaded, StringComparison.Ordinal) && !notYet.Output.Contains("ran", StringComparison.Ordinal),
            "With nothing downloaded the program points to Download and starts no Bun: " + notYet.Output);
        managed.Remove();
        Require(!File.Exists(program), "Remove deletes the program with the download.");
    }

    // A browser tab's Pi has no terminal: the status says why in plain words, and a saved terminal choice starts a chat.
    private static async Task Browser(string root)
    {
        var previous = PiLinks.InTab;
        PiLinks.InTab = (_, _, _, _, _, _) => throw new InvalidOperationException("not started in this check");
        try
        {
            var managed = new PiManaged(Path.Combine(root, "browser"), (_, _) => throw new InvalidOperationException("no download"), (_, _) => throw new InvalidOperationException("no lookup"));
            var status = await PiTerminals.WithTerminalAsync(new PiStatus(true, "in this tab"), new PiSettings { Presentation = PiPresentations.Terminal }, managed,
                (_, _) => throw new InvalidOperationException("no lookup"), Path.Combine(root, "browser-ext"), message => throw new InvalidOperationException(message));
            Require(status.NoTerminal == PiTerminals.NoTerminalInTab && status.NoTerminal.Contains("browser tab", StringComparison.Ordinal) && status.LaunchCommand.Length == 0 && status.McpExtension.Length == 0,
                "In a browser tab the status says there is no terminal for Pi: " + status.NoTerminal);
            Require(!PiPresentations.InTerminal(new() { Presentation = PiPresentations.Terminal }, status), "A saved terminal choice opens a chat in a browser tab.");
            Require(!Directory.Exists(Path.Combine(root, "browser-ext")), "A browser tab writes no extension file.");
        }
        finally { PiLinks.InTab = previous; }
    }

    private static async Task<(int Code, string Output)> Shell(string line, string directory)
    {
        var start = new ProcessStartInfo("/bin/sh", ["-c", line]) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        start.Environment["PATH"] = directory + ":" + Environment.GetEnvironmentVariable("PATH");
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        return (process.ExitCode, await output + await errors);
    }

    // The UI half: the launcher's line and availability read the host's facts, and a terminal start never stands the system pi in for the pinned one.
    internal static void RunUi()
    {
        var settings = new PiSettings { Presentation = PiPresentations.Terminal, Model = "opus", Thinking = "high" };
        var source = new AgentLaunchContribution { Environment = new Dictionary<string, string> { ["PI_CODING_AGENT_DIR"] = "/state/providers/pi/agent" }, Provider = "Work gateway" };
        var context = Context(() => settings, [source]);
        var status = new PiStatus(true, "pi") { McpExtension = "/home/u/.tereditor/pi/tereditor-mcp.mjs" };
        var line = PiUI.LaunchLine(context, new LauncherCommandOptions { InitialPrompt = "Hello" }, status);
        Require(line.StartsWith("TEREDITOR_UI_LAUNCH=pi PI_CODING_AGENT_DIR=/state/providers/pi/agent pi --session-id ", StringComparison.Ordinal)
            && line.EndsWith(" --model opus --thinking high --tools +codemode -e /home/u/.tereditor/pi/tereditor-mcp.mjs -- Hello", StringComparison.Ordinal),
            "The launcher's line has the model source, the settings, the extension and a new session: " + line);
        Require(PiUI.LaunchLine(context, new(), status) != PiUI.LaunchLine(context, new(), status), "Every start gets a session of its own.");
        var resumed = PiUI.LaunchLine(context, new LauncherCommandOptions { ResumeSessionId = "/s/2026_abc.jsonl" }, status);
        Require(resumed.Contains(" pi --session /s/2026_abc.jsonl ", StringComparison.Ordinal) && !resumed.Contains("--session-id", StringComparison.Ordinal), "A resume opens that session: " + resumed);

        settings = settings with { Source = PiSources.Managed };
        Require(PiUI.LaunchLine(context, new(), null) == AgentLaunchComposition.BlockedCommand("Pi is still being checked. Try again in a moment.")
            && PiUI.Availability(context, null) is { Available: false, Reason: "Pi is still being checked." }, "Before the host names the pinned Pi's program, a terminal start runs no Pi.");
        var pinned = status with { Source = PiSources.Managed, LaunchCommand = "/home/u/.tereditor/pi/shim/bin/pi" };
        Require(PiUI.LaunchLine(context, new(), pinned).Contains(" /home/u/.tereditor/pi/shim/bin/pi --session-id ", StringComparison.Ordinal) && PiUI.Availability(context, pinned).Available,
            "The pinned Pi starts through its program.");
        var replacing = Context(() => settings, [new AgentLaunchContribution { Wrapper = ["tool", "run", "pi", "--"], ReplacesExecutable = true, Provider = "Some launcher" }]);
        Require(PiUI.Availability(replacing, pinned) is { Available: false, Reason: { } why } && why.StartsWith("Some launcher starts Pi itself", StringComparison.Ordinal),
            "A model source that starts its own Pi makes the pinned Pi's terminal unavailable, with the reason.");

        var browser = status with { NoTerminal = "Pi runs inside this browser tab, and a browser tab has no terminal for it. Here Pi always opens as a chat." };
        Require(PiUI.Availability(replacing, browser).Available, "In a browser tab a saved terminal choice falls back to the chat, which the launcher offers.");
        settings = new PiSettings();
        Require(PiUI.Availability(context, new PiStatus(false, "pi") { Detail = "not found" }) is { Available: false, Installed: false }, "A missing system Pi still makes the launcher unavailable.");
    }

    private static IPluginUIContext Context(Func<PiSettings> settings, IReadOnlyList<AgentLaunchContribution> contributions)
    {
        var context = DispatchProxy.Create<IPluginUIContext, PiChecks.Stub>();
        var host = new PluginHostProjection([], new Dictionary<string, IReadOnlyList<HostWorkspace>>(), null, null, null, null!, new Dictionary<string, IReadOnlyList<TerminalTabInfo>>(),
            new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<string, int>(), [], HostPlatform.Linux);
        ((PiChecks.Stub)(object)context).Handle = (method, _) => method.Name switch
        {
            nameof(IPluginUIContext.Settings) => settings(),
            nameof(IPluginUIContext.Host) => host,
            nameof(IPluginUIContext.AgentLaunchContributions) => contributions,
            _ => method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null
        };
        return context;
    }
}