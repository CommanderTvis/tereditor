using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;

using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Acp.Host;
using Tereditor.Plugins.Antigravity.Host;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Checks;

/// <summary>
/// Antigravity's Check usage: <c>antigravity usage --json</c> read into quota rows, run by ACP only when the button is pressed. The JSON below is
/// inferred from Antigravity CLI 1.5.32 (its changelog and the field names in its program), not captured from a signed-in account.
/// </summary>
internal static partial class AcpChildrenChecks
{
    private const string UsageJson = """
        {"groups":[
          {"display_name":"Gemini models","buckets":[
            {"bucket_id":"gemini-pro","display_name":"Gemini 3 Pro","remaining_fraction":0.25,"reset_time":"2026-12-22T00:00:00Z"},
            {"display_name":"Flash","remaining_amount":"12","reset_in_seconds":3600},
            {"display_name":"Shared pool"},
            {"display_name":"Old","remaining_fraction":0.5,"disabled":true}]},
          {"display_name":"Claude models","buckets":[
            {"display_name":"Gemini 3 Pro","remaining_fraction":1,"reset_time":{"seconds":"1798000000"}}]}]}
        """;

    private static readonly DateTimeOffset UsageNow = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    /// <summary>The reader alone: quotas by field name, labels, resets, the sign-in error, text that is not JSON, and JSON with no quota in it.</summary>
    private static void UsageParsing()
    {
        var read = AntigravityUsage.Read(new(0, "loading…\n" + UsageJson, ""), UsageNow);
        static string Rows(AcpChildUsage usage) => string.Join("; ", usage.Windows.Select(window => $"{window.Label}={window.PercentUsed?.ToString("0", System.Globalization.CultureInfo.InvariantCulture) ?? window.Value}"));
        Require(Rows(read) == "Gemini models: Gemini 3 Pro=75; Flash=12 left; Shared pool=No number given; Claude models: Gemini 3 Pro=0",
            "Buckets read by field name, a shared name gets its group, a count shows as left, no number says so, a disabled bucket is left out: " + Rows(read));
        Require(read.Windows[0].ResetsAt == new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero) && read.Windows[1].ResetsAt == UsageNow.AddHours(1)
            && read.Windows[2].ResetsAt is null && read.Windows[3].ResetsAt == DateTimeOffset.FromUnixTimeSeconds(1_798_000_000), "Resets from a time, seconds from now, and a protobuf timestamp.");
        Require(read.Text.Length == 0 && read.Problem.Length == 0, "A reading with quotas has no text and no problem.");
        Require(Rows(AntigravityUsage.Read(new(0, """{"quotaBuckets":[{"remainingPercentage":40,"displayName":"Pro"}]}""", ""), UsageNow)) == "Pro=60"
            && Rows(AntigravityUsage.Read(new(0, """{"buckets":[{"name":"Pro","used_percentage":130}]}""", ""), UsageNow)) == "Pro=100", "Camel case and percentages inside a bucket work, clamped to 100.");
        Require(AntigravityUsage.Read(new(0, """{"context_window":{"used_percentage":40,"remaining_percentage":60}}""", ""), UsageNow) is { Windows.Count: 0 } context && context.Text.Contains("context_window", StringComparison.Ordinal),
            "A percent field outside a bucket (the status line's context window) is not a quota: it shows as text.");

        var signedOut = AntigravityUsage.Read(new(1, "", "Error: Please sign in to view account usage. Launch the CLI without arguments to sign in.\n"), UsageNow);
        Require(signedOut is { Windows.Count: 0, Text.Length: 0 } && signedOut.Problem == "Please sign in to view account usage. Launch the CLI without arguments to sign in.",
            "The real signed-out answer (exit 1, error stream) is one problem line: " + signedOut.Problem);
        Require(AntigravityUsage.Read(new(2, "", ""), UsageNow).Problem == "Antigravity printed no usage (exit code 2).", "A silent failure says so.");
        var text = AntigravityUsage.Read(new(0, "Gemini 3 Pro: 25% left\u001b[0m\r\nresets in 3h\u202e", ""), UsageNow);
        Require(text is { Windows.Count: 0, Problem.Length: 0 } && text.Text == "Gemini 3 Pro: 25% left[0m\nresets in 3h", "Text that is not JSON shows as plain text, control and format characters out: " + text.Text);
        Require(AntigravityUsage.Read(new(0, "{}", ""), UsageNow).Text == "{}", "JSON with no quota shows as text, never as rows.");
        Require(AntigravityUsage.Read(new(0, new string('x', 10_000), ""), UsageNow).Text.Length == AntigravityUsage.TextLimit, "The text is cut.");
        Console.WriteLine("PASS ACP children: Antigravity's usage JSON read into quotas by field name, with resets, the sign-in error and the text fallback");
    }

    /// <summary>
    /// ACP and the child in the real runtime over a fake <c>antigravity</c>: reading the tab runs nothing, a press runs <c>usage --json</c> once and
    /// later reads reuse it, a failure keeps the numbers with the reason, a slow program is stopped, and a program without <c>acp</c> is not run.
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
        Require(before is { CanCheckUsage: true, Usage: null, UsageUnavailable.Length: 0 } && Runs() == 0, "Reading the tab offers Check usage and runs nothing.");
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

        // A program that does not serve ACP as `acp` (a wrapper, an older install) is never run with the usage arguments.
        await fixture.Call(AcpContract.AddAgent, entry with { Args = ["--stdio"] });
        var wrapper = await fixture.Call(AcpContract.Child, key);
        Require(wrapper is { CanCheckUsage: false } && wrapper.UsageUnavailable.Contains("/usage", StringComparison.Ordinal)
            && wrapper.UsageUnavailable.Contains("Settings › ACP", StringComparison.Ordinal), "A program without `acp` offers no Check usage, says how to get it and to type /usage: " + wrapper.UsageUnavailable);
        var refused = false;
        try { await fixture.Call(AcpContract.ChildUsage, key); }
        catch (Exception error) when (error is not OperationCanceledException) { refused = true; }
        Require(refused && Runs() == runs + 1, "Check usage refuses it and runs nothing.");
        Console.WriteLine("PASS ACP children: Antigravity's Check usage runs `antigravity usage --json` only on a press, once at a time, keeps the last numbers on failure and stops a slow program");
    }

    /// <summary>The Account tab's usage section over a host stub: a hint and the button before a press, the quotas after it, the text fallback and a failed press.</summary>
    private static void UsageUi(Window window, AcpChildAnswer answer)
    {
        var requests = new List<string>();
        AcpChildInfo next = new("Google Antigravity", answer) { CanCheckUsage = true };
        var reading = AntigravityUsage.Read(new(0, UsageJson, ""), DateTimeOffset.Now) with { FetchedAt = DateTimeOffset.Now };
        Func<object> usage = () => next with { Usage = reading };
        var answers = new Dictionary<string, Func<object>>
        {
            [AcpContract.Child.Name] = () => next,
            [AcpContract.ChildUsage.Name] = () => usage(),
            [AcpContract.SignIn.Name] = () => new AcpSignInInfo(Agy.Id, [], "", [])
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
        Require(Named(account, "AcpChildUsageWindow").Count == 2 && Named(account, "AcpChildUsageCount").Select(control => (string)control.Tag!).SequenceEqual(["Flash", "Shared pool"]),
            "The quotas with numbers are bars, the others rows.");
        Require(Texts(account, "AcpChildUsagePercent").SequenceEqual(["75% used", "0% used"]), "Each bar shows its percent used: " + string.Join(", ", Texts(account, "AcpChildUsagePercent")));
        Require(Texts(account, "AcpChildUsageRead").Single().StartsWith("Google Antigravity read this", StringComparison.Ordinal), "The reading says when it was read.");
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

        next = new("Google Antigravity", answer) { UsageUnavailable = "Check usage needs Google Antigravity started with \"acp\". Update or reinstall it in Settings › ACP and keep its default arguments. In a chat, type /usage to see the quota." };
        var wrapper = Pane(UiContext(requests, answers), Listed(), Agy.Id, AgentPaneTab.Account);
        window.Content = wrapper;
        Dispatcher.UIThread.RunJobs();
        E2E.E2eWorkspace.Until(() => Texts(wrapper, "AcpChildUsageUnavailable").Count == 1);
        Require(Named(wrapper, "AcpChildUsageCheck").Count == 0, "A program without a usage command shows why and no button.");
    }
}