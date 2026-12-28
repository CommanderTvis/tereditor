using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Acp.Host;
using Tereditor.Plugins.Antigravity;
using Tereditor.Plugins.Antigravity.Host;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Checks;

/// <summary>
/// Antigravity's Check usage: <c>antigravity usage --json</c> read into quota rows, run by ACP only when the button is pressed. The JSON below is
/// what a signed-in <c>agy usage --json</c> printed, unchanged.
/// </summary>
internal static partial class AcpChildrenChecks
{
    private const string UsageJson = """
        {"conversation_id":"","status":"SUCCESS","response":"Gemini Models\tWeekly Limit Remaining\t90%\t2026-12-28T12:17:01Z\nGemini Models\tFive Hour Limit Remaining\t100%\t2026-12-24T16:42:55Z\nClaude and GPT models\tWeekly Limit Remaining\t100%\t\nClaude and GPT models\tFive Hour Limit Remaining\t100%\t\n","duration_seconds":0,"num_turns":0,"usage":{"input_tokens":0,"output_tokens":0,"thinking_tokens":0,"cache_read_tokens":0,"total_tokens":0},"command":{"name":"usage","data":{"description":"Within each group, models share a weekly limit and a 5-hour limit. Quota is consumed proportionally to the cost of the tokens. ...","groups":[{"name":"Gemini Models","description":"Models within this group: Gemini Neon, Gemini Carbon, Gemini Helium, Gemini Hydrogen, Orchestrator (Neon), Orchestrator (Carbon)","buckets":[{"id":"gemini-weekly","name":"Weekly Limit Remaining","description":"You have used some of your weekly limit, it will fully refresh in 4 days.","window":"weekly","remaining_fraction":0.8996492624282837,"reset_time":"2026-12-28T12:17:01Z"},{"id":"gemini-5h","name":"Five Hour Limit Remaining","window":"5h","remaining_fraction":1,"reset_time":"2026-12-24T16:42:55Z"}]},{"name":"Claude and GPT models","description":"Models within this group: Claude Opus 5.5, Claude Sonnet 5.5","buckets":[{"id":"3p-weekly","name":"Weekly Limit Remaining","window":"weekly","remaining_fraction":1},{"id":"3p-5h","name":"Five Hour Limit Remaining","window":"5h","remaining_fraction":1}]}]}}}
        """;

    /// <summary>The reader alone: the captured output, missing and reshaped fields, the sign-in error, text that is not JSON, and JSON with no quota in it.</summary>
    private static void UsageParsing()
    {
        var read = AntigravityUsage.Read(new(0, "loading…\n" + UsageJson, ""));
        static string Rows(AcpChildUsage usage) => string.Join("; ", usage.Windows.Select(window => $"{window.Group}/{window.Label}={window.Value}"));
        Require(Rows(read) == "Gemini Models/Weekly=90% left; Gemini Models/Five hours=100% left; Claude and GPT models/Weekly=100% left; Claude and GPT models/Five hours=100% left",
            "Each group's weekly and five-hour quota shows what remains: " + Rows(read));
        Require(read.Windows.Select(window => window.ResetsAt).SequenceEqual(new DateTimeOffset?[]
            { new(2026, 12, 28, 12, 17, 1, TimeSpan.Zero), new(2026, 12, 24, 16, 42, 55, TimeSpan.Zero), null, null }), "A group not in use has no reset time, and none is made up.");
        Require(read.Windows[2].GroupNote == "Models within this group: Claude Opus 5.5, Claude Sonnet 5.5" && read.Windows.All(window => window.PercentUsed is null)
            && read.Text.Length == 0 && read.Problem.Length == 0, "A group says which models it covers, and a reading with quotas has no text and no problem.");

        var reshaped = AntigravityUsage.Read(new(0, """
            {"command":{"data":{"groups":[7,{"buckets":{}},{"name":3,"buckets":[null,"x",{"name":"Daily","window":"1d","remaining_fraction":"half","reset_time":12},{}]}]}}}
            """, ""));
        Require(Rows(reshaped) == "/Daily=No number given; /Quota=No number given" && reshaped.Windows.All(window => window.ResetsAt is null),
            "Missing and reshaped fields are left out without a failure: " + Rows(reshaped));
        foreach (var other in new[] { """{"command":"usage"}""", """{"command":{"data":[]}}""", """{"command":{"data":{"groups":{}}}}""", "{}", "[1]" })
            Require(AntigravityUsage.Read(new(0, other, "")) is { Windows.Count: 0, Problem.Length: 0 } none && none.Text == other, "JSON with no quota shows as text, never as rows: " + other);
        Require(Rows(AntigravityUsage.Read(new(0, """{"response":"Gemini Models\tWeekly\t90%"}""", ""))) == "Gemini Models/Weekly=90% left", "Without groups, the program's own summary is read line by line.");
        Require(AntigravityUsage.Read(new(0, """{"response":"Ask again later"}""", "")).Text == "Ask again later", "A summary with no quota lines shows as text.");
        var plain = AntigravityUsage.Read(new(0, "Gemini Models\tWeekly Limit Remaining\t92%\t2026-12-28T12:17:01Z\r\nGemini Models\tFive Hour Limit Remaining\t100%\t\r\nnoise\n", ""));
        Require(Rows(plain) == "Gemini Models/Weekly=92% left; Gemini Models/Five hours=100% left" && plain.Text.Length == 0
            && plain.Windows[0].ResetsAt == new DateTimeOffset(2026, 12, 28, 12, 17, 1, TimeSpan.Zero) && plain.Windows[1].ResetsAt is null, "Tab-separated lines read into the same rows: " + Rows(plain));

        var signedOut = AntigravityUsage.Read(new(1, "", "Error: Please sign in to view account usage. Launch the CLI without arguments to sign in.\n"));
        Require(signedOut is { Windows.Count: 0, Text.Length: 0 } && signedOut.Problem == "Please sign in to view account usage. Launch the CLI without arguments to sign in.",
            "The real signed-out answer (exit 1, error stream) is one problem line: " + signedOut.Problem);
        Require(AntigravityUsage.Read(new(2, "", "")).Problem == "Antigravity printed no usage (exit code 2).", "A silent failure says so.");
        var text = AntigravityUsage.Read(new(0, "Gemini 3 Pro: 25% left\u001b[0m\r\nresets in 3h\u202e", ""));
        Require(text is { Windows.Count: 0, Problem.Length: 0 } && text.Text == "Gemini 3 Pro: 25% left[0m\nresets in 3h", "Text that is not JSON shows as plain text, control and format characters out: " + text.Text);
        Require(AntigravityUsage.Read(new(0, new string('x', 10_000), "")).Text.Length == AntigravityUsage.TextLimit, "The text is cut.");
        Console.WriteLine("PASS ACP children: Antigravity's captured usage JSON read into each group's remaining quota and reset, with the sign-in error and the text fallback");
    }

    /// <summary>
    /// ACP and the child in the real runtime over a fake <c>antigravity</c>: reading the tab runs nothing, a press runs <c>usage --json</c> once and
    /// later reads reuse it, a failure keeps the numbers with the reason and a slow program is stopped.
    /// </summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static async Task Usage(string directory)
    {
        var (home, _, folder) = Tree(directory);
        var bin = Path.Combine(directory, "antigravity");
        var log = bin + ".log";
        var output = bin + ".out";
        void Fake(string stdout, string stderr = "", int exit = 0, int sleep = 0)
        {
            File.WriteAllText(output, stdout);
            File.WriteAllText(bin + ".err", stderr);
            File.WriteAllText(bin, $"#!/bin/sh\necho \"$* update=$AGY_CLI_DISABLE_AUTO_UPDATE\" >> '{log}'\n{(sleep > 0 ? $"sleep {sleep}\n" : "")}cat '{output}'\ncat '{bin}.err' >&2\nexit {exit}\n");
            File.SetUnixFileMode(bin, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        int Runs() => File.Exists(log) ? File.ReadAllLines(log).Length : 0;
        Fake(UsageJson);
        await using var fixture = await StartAsync(Path.Combine(directory, "runtime"), userHome: home);
        var entry = new AcpAgentEntry(AntigravityProfile.AgentId, "Google Antigravity", bin) { Origin = "registry", Cwd = folder, Args = ["acp", "--process-per-session"] };
        await fixture.Call(AcpContract.AddAgent, entry);
        var key = new AcpChildParams(fixture.Workspace, entry.Id);

        var before = await fixture.Call(AcpContract.Child, key);
        Require(before is { CanCheckUsage: true, Usage: null } && Runs() == 0, "Reading the tab offers Check usage and runs nothing.");
        var checkedOnce = await fixture.Call(AcpContract.ChildUsage, key);
        Require(checkedOnce.Usage is { Windows.Count: 4, Problem.Length: 0 } && checkedOnce.Answer is not null && File.ReadAllText(log).Trim() == "usage --json update=true",
            "A press runs `usage --json` once, with the CLI's self-update off, and answers the quotas with the tab's facts: " + checkedOnce.Usage?.Problem + checkedOnce.Error);
        var fetched = checkedOnce.Usage!.FetchedAt;
        Require((await fixture.Call(AcpContract.Child, key)).Usage?.FetchedAt == fetched && Runs() == 1, "A later read shows the same reading and runs nothing.");
        Require(fixture.Runtime.AllowsExternalFile(fixture.Workspace, Path.Combine(home, ".gemini", "GEMINI.md")), "A usage answer leaves the listed files open-able.");

        Fake("SENTINEL-USAGE-77", "Error: Please sign in to view account usage. Launch the CLI without arguments to sign in. SENTINEL-USAGE-77\n", 1);
        var failed = await fixture.Call(AcpContract.ChildUsage, key);
        Require(failed.Usage is { Windows.Count: 4 } kept && kept.FetchedAt == fetched && kept.Problem.StartsWith("Please sign in", StringComparison.Ordinal) && Runs() == 2,
            "A failed check keeps the last numbers and their time, with the agent's reason: " + failed.Usage?.Problem);
        Require(!fixture.Log.Any(line => line.Contains("SENTINEL", StringComparison.Ordinal)), "The program's words never reach the host log.");

        var wait = AcpChatHost.UsageTimeout;
        AcpChatHost.UsageTimeout = TimeSpan.FromMilliseconds(500);
        try
        {
            Fake(UsageJson, sleep: 30);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var slow = await fixture.Call(AcpContract.ChildUsage, key);
            Require(slow.Usage!.Problem.Contains("did not answer", StringComparison.Ordinal) && clock.Elapsed < TimeSpan.FromSeconds(10), "A program that does not answer is stopped and says so: " + slow.Usage.Problem);
        }
        finally { AcpChatHost.UsageTimeout = wait; }

        // Two presses at once run the program once.
        Fake(UsageJson, sleep: 1);
        var runs = Runs();
        var both = await Task.WhenAll(fixture.Call(AcpContract.ChildUsage, key), fixture.Call(AcpContract.ChildUsage, key));
        Require(Runs() == runs + 1 && both.All(info => info.Usage is { Windows.Count: 4, Problem.Length: 0 }), $"Two presses at once share one run: {Runs() - runs} runs.");

        Console.WriteLine("PASS ACP children: Antigravity's Check usage runs `antigravity usage --json` only on a press, once at a time, keeps the last numbers on failure and stops a slow program");
    }

    /// <summary>A program that prints <paramref name="stdout"/> and adds its name and arguments to <paramref name="log"/>.</summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static string FakeProgram(string file, string log, string stdout, string stderr = "", int exit = 0)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file + ".out", stdout);
        File.WriteAllText(file + ".err", stderr);
        File.WriteAllText(file, $"#!/bin/sh\necho \"$0 $* token=$TOKEN\" >> '{log}'\ncat '{file}.out'\ncat '{file}.err' >&2\nexit {exit}\n");
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return file;
    }

    private const string PlainUsage = "Gemini Models\tWeekly Limit Remaining\t92%\t2026-12-28T12:17:01Z\n";

    /// <summary>
    /// Which program answers: a wrapper entry is never run with the usage arguments, an installed <c>agy</c> in <c>~/.local/bin</c> or on the PATH
    /// answers for it, an editor's own launcher is left alone, a wrapped entry counts before its first chat, and terminal sessions need no ACP agent.
    /// </summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static async Task UsagePrograms(string directory)
    {
        var (home, _, folder) = Tree(directory);
        var log = Path.Combine(directory, "runs.log");
        string[] Runs() => File.Exists(log) ? File.ReadAllLines(log) : [];
        var tools = Path.Combine(directory, "path");
        Directory.CreateDirectory(tools);
        await using var fixture = await StartAsync(Path.Combine(directory, "runtime"), userHome: home, path: tools);
        var wrapper = FakeProgram(Path.Combine(directory, "wrapper", "bunx"), log, PlainUsage);
        var entry = new AcpAgentEntry("my-agy", "My Antigravity", wrapper) { Origin = "custom", Cwd = folder, Args = ["--bun", "@google/antigravity-acp@1.5.2"], Env = new Dictionary<string, string> { ["TOKEN"] = "entry" } };
        await fixture.Call(AcpContract.AddAgent, entry);
        var key = new AcpChildParams(fixture.Workspace, entry.Id);
        Require(await fixture.Call(AcpContract.Child, key) is { Label: AntigravityManifest.Name, CanCheckUsage: true }, "A wrapped entry that never chatted is Antigravity's by its command line, and offers Check usage.");

        var none = await fixture.Call(AcpContract.ChildUsage, key);
        Require(none.Usage is { Windows.Count: 0 } && none.Usage.Problem.StartsWith("No Antigravity program was found", StringComparison.Ordinal)
            && none.Usage.Problem.Contains(AntigravityLaunch.InstallUrl, StringComparison.Ordinal) && Runs().Length == 0, "With no program the check says how to install one and never runs the wrapper: " + none.Usage?.Problem);

        // An editor's command opens a window: found by name, but never run.
        var editor = FakeProgram(Path.Combine(directory, "editor", "resources", "app", "bin", "antigravity"), log, PlainUsage);
        File.CreateSymbolicLink(Path.Combine(tools, "antigravity"), editor);
        Require((await fixture.Call(AcpContract.ChildUsage, key)).Usage!.Problem.StartsWith("No Antigravity program was found", StringComparison.Ordinal) && Runs().Length == 0, "An editor's launcher is not the CLI.");

        var installed = FakeProgram(Path.Combine(home, ".local", "bin", "agy"), log, PlainUsage);
        var found = await fixture.Call(AcpContract.ChildUsage, key);
        Require(found.Usage is { Windows.Count: 1, Problem.Length: 0, Program: "~/.local/bin/agy" } && Runs().SequenceEqual([installed + " usage --json token="]),
            "An agy in ~/.local/bin answers, without the entry's variables: " + found.Usage?.Problem + found.Usage?.Program + string.Join('|', Runs()));

        var onPath = FakeProgram(Path.Combine(tools, "agy"), log, PlainUsage);
        Require((await fixture.Call(AcpContract.ChildUsage, key)).Usage?.Program == onPath && Runs()[^1].StartsWith(onPath + " ", StringComparison.Ordinal), "The PATH comes before the install folders.");

        // The entry's own program is asked first; when it cannot answer, the installed one is, and its reason wins when both fail.
        var server = FakeProgram(Path.Combine(directory, "server", "antigravity-acp"), log, "", "unknown command usage\n", 2);
        await fixture.Call(AcpContract.AddAgent, entry with { Command = server, Args = ["acp"] });
        var before = Runs().Length;
        var second = await fixture.Call(AcpContract.ChildUsage, key);
        Require(second.Usage is { Windows.Count: 1, Problem.Length: 0 } && second.Usage.Program == onPath && Runs()[before..] is [var first, var next]
            && first == server + " usage --json token=entry" && next.StartsWith(onPath + " ", StringComparison.Ordinal), "The entry's program first, then the installed one: " + string.Join('|', Runs()[before..]));
        FakeProgram(onPath, log, "", "Error: Please sign in.\n", 1);
        var both = await fixture.Call(AcpContract.ChildUsage, key);
        Require(both.Usage is { Windows.Count: 1, Problem: "Please sign in." }, "The installed program's reason shows over the last numbers: " + both.Usage?.Problem);

        // Served by its command line, it stays while the plugin is on, as every agent of a child does.
        var kept = false;
        try { await fixture.Call(AcpContract.RemoveAgent, new AcpChooseParams("", "", entry.Id)); }
        catch (PluginCallException) { kept = true; }
        Require(kept, "A recognized entry is not removed while the plugin is on.");

        await TerminalUsage(Path.Combine(directory, "terminal"), home, log);
        Console.WriteLine("PASS ACP children: Check usage finds the program by itself for wrapped entries and terminal sessions, and says how to install one");
    }

    // No ACP agent at all: the terminal's entry asks the program the plugin's settings name.
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static async Task TerminalUsage(string directory, string home, string log)
    {
        await using var fixture = await StartAsync(Path.Combine(directory, "runtime"), userHome: home);
        var configured = FakeProgram(Path.Combine(directory, "own", "agy"), log, "");
        File.WriteAllText(configured, $"#!/bin/sh\nif [ \"$1\" = --version ]; then echo 1.6.4; exit 0; fi\necho \"$0 $*\" >> '{log}'\nprintf 'Gemini Models\\tWeekly Limit Remaining\\t92%%\\t\\n'\n");
        await fixture.State.ChangeAsync([HostStateChange.PluginSettings(AntigravityManifest.Id, System.Text.Json.JsonSerializer.Serialize(new { command = configured }))]);
        await fixture.Runtime.Schedule();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while ((await fixture.Call(AcpContract.Agents, new AcpNoParams())).Terminals.GetValueOrDefault(AntigravityManifest.Id)?.Origin != "terminal")
        {
            Require(clock.Elapsed < TimeSpan.FromSeconds(10), "An installed agy gets the terminal entry.");
            await Task.Delay(20);
        }
        var terminal = await fixture.Call(AcpContract.ChildUsage, new AcpChildParams(fixture.Workspace, AntigravityManifest.Id + "-terminal"));
        Require(terminal.Usage is { Windows.Count: 1, Problem.Length: 0 } && terminal.Usage.Program == configured, "Terminal sessions check usage with the set program: " + terminal.Usage?.Problem);
    }

    /// <summary>The Account tab's usage section over a host stub: a hint and the button before a press, the quotas after it, the text fallback and a failed press.</summary>
    private static void UsageUi(Window window, AcpChildAnswer answer)
    {
        var requests = new List<string>();
        AcpChildInfo next = new("Google Antigravity", answer) { CanCheckUsage = true };
        var reading = AntigravityUsage.Read(new(0, UsageJson, "")) with { FetchedAt = DateTimeOffset.Now };
        // A child may also give a percent used, drawn as a bar.
        reading = reading with { Windows = [.. reading.Windows, new("Bar") { PercentUsed = 75 }], Program = "~/.local/bin/agy" };
        Func<object> usage = () => next with { Usage = reading };
        var answers = new Dictionary<string, Func<object>>
        {
            [AcpContract.Child.Name] = () => next,
            [AcpContract.ChildUsage.Name] = () => usage(),
            [AcpContract.SignIn.Name] = () => new AcpSignInInfo(Agy.Id, [], "", [new("google", "Log in with Google", null) { Authenticate = true }, new("enterprise", "Log in with Gemini Enterprise", null) { Authenticate = true }])
        };
        List<Control> Named(Control root, string name) => [.. root.GetLogicalDescendants().OfType<Control>().Where(control => control.Name == name)];
        void Press(Control root)
        {
            var button = (Button)Named(root, "AcpChildUsageCheck").Single();
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(!button.IsEnabled && ((TextBlock)button.Content!).Text == "Checking…", "The button says it is checking and cannot be pressed twice.");
        }

        var account = Pane(UiContext(requests, answers), Listed(), Agy.Id, AgentPaneTab.Account);
        window.Content = account;
        Dispatcher.UIThread.RunJobs();
        E2E.E2eWorkspace.Until(() => Named(account, "AcpChildUsageCheck").Count == 1);
        Require(Texts(account, "AcpChildUsageHint").Single().Contains("Nothing runs until you press it", StringComparison.Ordinal), "Before a press the tab says nothing runs by itself.");
        lock (requests) Require(!requests.Contains(AcpContract.ChildUsage.Name), "Opening the tab checks no usage.");

        Press(account);
        E2E.E2eWorkspace.Until(() => Named(account, "AcpChildUsageWindow").Count > 0);
        Require(Named(account, "AcpChildUsageCount").Select(control => (string)control.Tag!).SequenceEqual(["Weekly", "Five hours", "Weekly", "Five hours"])
            && Named(account, "AcpChildUsageWindow").Count == 1 && Texts(account, "AcpChildUsagePercent").SequenceEqual(["75%"]), "Quotas are rows, a percent used is a bar.");
        Require(Texts(account, "AcpChildUsageGroup").SequenceEqual(["Gemini Models", "Claude and GPT models"]) && Texts(account, "AcpChildUsageGroupNote").Count == 2,
            "Each group has one heading with its models.");
        // The sample's reset times are fixed dates, so their words depend on today; the unused group has none.
        Require(Texts(account, "AcpChildUsageReset").Count(text => text.Length > 0) == 2, "Only a quota with a reset time says when it resets.");
        Require(Texts(account, "AcpChildUsageRead").Single().StartsWith("~/.local/bin/agy read this", StringComparison.Ordinal), "The reading says which program read it, and when.");
        Require(Named(account, "AcpChildUsageCheck").Single().IsEnabled, "The button works again after the answer.");
        lock (requests) Require(requests.Count(name => name == AcpContract.ChildUsage.Name) == 1, "One press, one check.");

        reading = new() { Text = "Gemini 3 Pro: 25% left", FetchedAt = DateTimeOffset.Now };
        Press(account);
        E2E.E2eWorkspace.Until(() => Texts(account, "AcpChildUsageText").Count == 1);
        Require(Texts(account, "AcpChildUsageText").Single() == "Gemini 3 Pro: 25% left" && Named(account, "AcpChildUsageWindow").Count == 0, "Output without numbers shows as its text.");

        usage = () => throw new InvalidOperationException("ACP stopped.");
        Press(account);
        E2E.E2eWorkspace.Until(() => Texts(account, "AcpChildUsageProblem").Count == 1);
        Require(Texts(account, "AcpChildUsageProblem").Single().StartsWith("Couldn't check usage", StringComparison.Ordinal) && Texts(account, "AcpChildUsageText").Count == 1
            && Named(account, "AcpChildValue").Count > 0, "A failed press keeps the tab and the last reading, and says why.");

        // A narrow side pane: the sign-in buttons wrap instead of running off the right edge.
        var width = window.Width;
        window.Width = 260;
        Dispatcher.UIThread.RunJobs();
        var buttons = account.GetVisualDescendants().OfType<Button>().Where(button => button.Name?.StartsWith("AcpSignInAuthenticate_", StringComparison.Ordinal) == true).ToList();
        Require(buttons.Count == 2 && buttons.All(button => button.TranslatePoint(new(button.Bounds.Width, 0), account) is { } right && right.X <= account.Bounds.Width + 0.5)
            && buttons[0].TranslatePoint(default, account)!.Value.Y < buttons[1].TranslatePoint(default, account)!.Value.Y,
            "The sign-in buttons stay inside a narrow pane: " + string.Join(", ", buttons.Select(button => button.TranslatePoint(default, account) + " " + button.Bounds.Width)) + " in " + account.Bounds.Width);
        window.Width = width;
    }
}