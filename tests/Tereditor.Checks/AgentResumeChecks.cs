using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.Host;
using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;
using Tereditor.Plugins.Omp;
using Tereditor.Plugins.Omp.Host;
using Tereditor.Plugins.Pi;
using Tereditor.Plugins.Pi.Host;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

/// <summary>
/// "Resume a session…" on the Pi and omp start buttons: the shared bounded session reader, Pi's list over a fixture store, omp's list over both of its
/// stores (omp's own folders and tereditor's per-launch folders), the launch lines that open a picked session, the already-open match, the picker's
/// load (canceled by a newer request) and its list rendered light and dark under <c>artifacts/agent-resume/</c>.
/// </summary>
internal static class AgentResumeChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("agent resume: " + message);
    }

    private const string Cwd = "/work/app";
    private const string Folder = "0123456789abcdef0123456789abcdef";

    private static string Message(string text) => "{\"type\":\"message\",\"message\":{\"role\":\"user\",\"content\":" + System.Text.Json.JsonSerializer.Serialize(text) + "}}\n";

    private static string Header(string cwd, string? title = null, string? origin = null) =>
        "{\"type\":\"session\",\"version\":3,\"id\":\"s\"," + (title is null ? "" : "\"title\":\"" + title + "\",") + (origin is null ? "" : "\"origin\":\"" + origin + "\",") + "\"cwd\":\"" + cwd + "\"}\n";

    private static void Write(string path, string text, int minutesAgo)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-minutesAgo));
    }

    internal static void RunHost(string root)
    {
        Reader(Path.Combine(root, "reader"));
        PiList(Path.Combine(root, "pi"));
        OmpList(Path.Combine(root, "omp"));
        Lines();
        Console.WriteLine("PASS agent resume host: bounded reader, Pi's list, omp's two stores, the lines that open a picked session");
    }

    // The reader is bounded and cancellable: an image-sized line is skipped, a store of hundreds of files lists at most the limit, and a canceled token stops it.
    private static void Reader(string root)
    {
        var big = Path.Combine(root, "big.jsonl");
        Write(big, "{\"a\":1}\n" + new string('x', AgentSessionScan.LineLimit + 10) + "\n{\"b\":2}\n", 0);
        var lines = AgentSessionScan.Lines(big, 10, CancellationToken.None).ToArray();
        Require(lines.SequenceEqual(["{\"a\":1}", "{\"b\":2}"]), "a line over the limit is skipped, the lines around it are read: " + string.Join("|", lines.Select(line => line.Length)));
        Require(AgentSessionScan.Lines(Path.Combine(root, "missing.jsonl"), 10, CancellationToken.None).Count() == 0, "a missing file reads as empty");
        Require(AgentSessionScan.Lines(big, 1, CancellationToken.None).Count() == 1, "the line count is bounded");
        var endless = Path.Combine(root, "endless.jsonl");
        Write(endless, new string('z', AgentSessionScan.FileBudget * 2), 0);
        Require(AgentSessionScan.Lines(endless, 10, CancellationToken.None).Count() == 0, "a file with no line end is read only up to the budget");
        var many = Path.Combine(root, "many");
        for (var index = 0; index < AgentSessionScan.ScanLimit + 50; index++) Write(Path.Combine(many, $"{index}.jsonl"), Header(Cwd), index);
        Directory.CreateDirectory(Path.Combine(many, "sub"));
        Write(Path.Combine(many, "sub", "agent.jsonl"), Header(Cwd), 0);
        var newest = AgentSessionScan.Newest([many], AgentSessionScan.ScanLimit, CancellationToken.None);
        Require(newest.Count == AgentSessionScan.ScanLimit && newest[0].Name == "0.jsonl" && newest.All(file => file.Name != "agent.jsonl"), "newest first, bounded, and sub-folders (subagent files) are not read");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var threw = false;
        try { AgentSessionScan.Newest([many], 10, canceled.Token); }
        catch (OperationCanceledException) { threw = true; }
        Require(threw, "a canceled token stops the listing");
        threw = false;
        try { _ = AgentSessionScan.Lines(big, 10, canceled.Token).ToArray(); }
        catch (OperationCanceledException) { threw = true; }
        Require(threw, "a canceled token stops the line reader");
    }

    private static void PiList(string root)
    {
        var directory = Path.Combine(root, "--work-app--");
        Write(Path.Combine(directory, "2026-01-01T00-00-00-000Z_aaa.jsonl"), "{\"type\":\"session\",\"id\":\"aaa\"}\n" + Message("fix the build"), 30);
        Write(Path.Combine(directory, "2026-01-02T00-00-00-000Z_bbb.jsonl"), "{\"type\":\"session\",\"id\":\"bbb\"}\n{\"type\":\"session_info\",\"name\":\"Named\"}\n", 5);
        Write(Path.Combine(directory, "2026-01-03T00-00-00-000Z_ccc.jsonl"), "{\"type\":\"session\",\"id\":\"ccc\"}\n{\"type\":\"message\",\"message\":{\"role\":\"user\",\"content\":\"" + new string('y', AgentSessionScan.LineLimit) + "\"}}\n", 10);
        // A file as Pi 1.7.0 writes it (SessionManager.create, then a user and an assistant message).
        Write(Path.Combine(directory, "2026-12-07T23-14-04-395Z_01a252c9-27ea-76c4-93fe-f50d60a9f636.jsonl"),
            "{\"type\":\"session\",\"version\":3,\"id\":\"01a252c9-27ea-76c4-93fe-f50d60a9f636\",\"timestamp\":\"2026-12-07T23:14:04.395Z\",\"cwd\":\"" + Cwd + "\"}\n" +
            "{\"type\":\"message\",\"id\":\"8ecc5d24\",\"parentId\":null,\"timestamp\":\"2026-12-07T23:14:04.395Z\",\"message\":{\"role\":\"user\",\"content\":\"real pi session prompt\",\"timestamp\":1}}\n", 60);
        var host = new PiChatHost(null!, () => root);
        var list = host.ListSessions(Cwd, CancellationToken.None).Sessions;
        Require(list.Select(session => session.Title).SequenceEqual(["Named", "2026-01-03T00-00-00-000Z_ccc", "fix the build", "real pi session prompt"]),
            "Pi lists newest first, by name or first prompt; a prompt too large to read falls back to the file name: " + string.Join("|", list.Select(session => session.Title)));
        Require(list.All(session => Path.IsPathRooted(session.SessionId) && session.SessionId.EndsWith(".jsonl", StringComparison.Ordinal)), "a session is named by its file path, which pi --session opens");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var threw = false;
        try { host.ListSessions(Cwd, canceled.Token); }
        catch (OperationCanceledException) { threw = true; }
        Require(threw, "Pi's list stops on a canceled token");
    }

    private static void OmpList(string root)
    {
        var home = Path.Combine(root, "home");
        var launch = Path.Combine(root, "launch");
        var roots = OmpSessions.Roots(home, launch);
        Require(roots[0].EndsWith(Path.Combine(".omp", "agent", "sessions"), StringComparison.Ordinal) && roots[1].Contains(Path.Combine("profiles", "tereditor"), StringComparison.Ordinal) && roots[2] == launch,
            "omp's default store, tereditor's profile store and the per-launch folders are read");
        // omp's own store: one folder per project, named by omp.
        Write(Path.Combine(roots[0], "-work-app", "a.jsonl"), Header(Cwd, "Own store, named") + Message("ignored"), 60);
        Write(Path.Combine(roots[0], "-work-app", "other.jsonl"), Header("/work/other") + Message("another project"), 1);
        Write(Path.Combine(roots[0], "-work-app", "foreign.jsonl"), Header(Cwd, origin: "web") + Message("another client"), 2);
        Write(Path.Combine(roots[0], "-work-app", "broken.jsonl"), "not json\n", 2);
        Write(Path.Combine(roots[0], "-work-app", "a", "subagent.jsonl"), Header(Cwd) + Message("a subagent"), 0);
        // A file as omp 19.2.1 writes it (SessionManager.create, then a user name): the title slot comes before the session header.
        Write(Path.Combine(roots[0], "-work-app", "real.jsonl"),
            "{\"type\":\"title\",\"v\":1,\"title\":\"Named by omp\",\"source\":\"user\",\"updatedAt\":\"2026-12-07T23:13:39.886Z\",\"pad\":\"" + new string(' ', 120) + "\"}\n" +
            "{\"type\":\"session\",\"version\":3,\"id\":\"01a252c8\",\"timestamp\":\"2026-12-07T23:13:39.852Z\",\"cwd\":\"" + Cwd + "\"}\n" +
            "{\"type\":\"message\",\"id\":\"dfc06fa6\",\"parentId\":null,\"timestamp\":\"2026-12-07T23:13:39.856Z\",\"runtime\":{\"version\":\"19.2.1\"},\"message\":{\"role\":\"user\",\"content\":\"real omp session prompt\",\"timestamp\":1}}\n", 45);
        // An empty slot (no title yet) leaves the first prompt to name the session.
        Write(Path.Combine(roots[0], "-work-app", "untitled.jsonl"),
            "{\"type\":\"title\",\"v\":1,\"title\":\"\",\"updatedAt\":\"2026\",\"pad\":\"\"}\n" + Header(Cwd) + Message("untitled prompt"), 50);
        Write(Path.Combine(roots[1], "-work-app", "p.jsonl"), Header(Cwd) + "{\"type\":\"message\",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"from the\"},{\"type\":\"text\",\"text\":\" profile\"}]}}\n", 30);
        // tereditor's own starts: one folder per launch, named by 32 hex digits.
        Write(Path.Combine(launch, Folder, "2026_l.jsonl"), Header(Cwd + "/") + Message("  from   a launch\nfolder "), 10);
        var list = OmpSessions.List(Cwd, roots, CancellationToken.None).Sessions;
        Require(list.Select(session => session.Title).SequenceEqual(["from a launch folder", "from the profile", "Named by omp", "untitled prompt", "Own store, named"]),
            "omp lists both stores newest first, only this folder's sessions, no other client's and no subagent files: " + string.Join("|", list.Select(session => session.Title)));
        Require(list.Select(session => OmpLaunch.LaunchFolderOf(session.SessionId)).SequenceEqual([Folder, null, null, null, null]), "a per-launch session is told from one in omp's own store");
        Require(OmpSessions.List("/never", roots, CancellationToken.None).Sessions.Count == 0 && OmpSessions.List(Cwd, [Path.Combine(root, "nothing")], CancellationToken.None).Sessions.Count == 0, "no sessions, or no store, lists none");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var threw = false;
        try { OmpSessions.List(Cwd, roots, canceled.Token); }
        catch (OperationCanceledException) { threw = true; }
        Require(threw, "omp's list stops on a canceled token");
    }

    // The lines a picked session starts, and how a running tab is told to hold one.
    private static void Lines()
    {
        var file = $"/s/{Folder}/2026_l.jsonl";
        var own = OmpLaunch.Line("omp", new() { Mcp = false, ResumePath = file, SessionDirectory = $"/s/{Folder}", InitialPrompt = "ignored" });
        Require(own == $"omp --session-dir /s/{Folder} -r {file} --no-lsp" && OmpLaunch.SessionIdOf(own) == Folder, "a per-launch session runs in its folder, so the tab records it: " + own);
        var spaced = OmpLaunch.Line("omp", new() { Mcp = false, ResumePath = "/h/Application Support/s/" + Folder + "/x.jsonl", SessionDirectory = "/h/Application Support/s/" + Folder });
        Require(OmpLaunch.SessionIdOf(spaced) == Folder, "the folder is found in a quoted path too: " + spaced);
        Require(OmpLaunch.FolderOfFile(file) == $"/s/{Folder}" && OmpLaunch.FolderOfFile("C:\\s\\" + Folder + "\\a.jsonl") == "C:\\s\\" + Folder, "a session file's folder is cut at either kind of separator");
        Require(OmpLaunch.LaunchFolderOf("/h/.omp/agent/sessions/-work-app/a.jsonl") is null && OmpLaunch.LaunchFolderOf(file) == Folder && OmpLaunch.LaunchFolderOf("C:\\s\\" + Folder + "\\a.jsonl") == Folder,
            "only a 32-digit folder is a per-launch one");
        var pi = PiLaunch.Line("pi", new() { ResumeSession = "/p/--work-app--/2026_aaa.jsonl", SessionId = "ignored", InitialPrompt = "ignored" });
        Require(pi == "pi --session /p/--work-app--/2026_aaa.jsonl", "a picked Pi session opens by file, with no --session-id and no opening prompt: " + pi);
        Require(PiLaunch.SessionMatches("/p/--work-app--/2026_aaa.jsonl", "/p/--work-app--/2026_aaa.jsonl") && PiLaunch.SessionMatches("aaa", "/p/--work-app--/2026_aaa.jsonl") &&
            !PiLaunch.SessionMatches("aa", "/p/--work-app--/2026_aaa.jsonl") && !PiLaunch.SessionMatches("", "/p/x.jsonl") && !PiLaunch.SessionMatches("/other/2026_aaa.jsonl", "/p/--work-app--/2026_aaa.jsonl"),
            "a Pi tab holds a session when it names the file or the id in the file's name");
    }

    internal static void RunUi(string root)
    {
        UiChecks.EnsureHeadlessApp();
        Menu();
        // The picker's awaits come back on the dispatcher, so the check pumps it instead of blocking on the task.
        var picker = Picker();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!picker.IsCompleted)
        {
            Require(DateTime.UtcNow < deadline, "the picker's load never finished");
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        picker.GetAwaiter().GetResult();
        Render(root);
        Console.WriteLine("PASS agent resume UI: the shared menu item, the picker's load and cancel, light and dark renders");
    }

    // Pi and omp share one menu: Continue, then "Resume a session…"; the item opens a list, so its label ends in an ellipsis.
    private static void Menu()
    {
        Require(AgentLaunchMenu.Resume.Label == "Resume a session\u2026" && AgentLaunchMenu.Resume.Id == "resume", "the shared resume item opens a list: " + AgentLaunchMenu.Resume.Label);
        foreach (var (name, presets) in new (string, IReadOnlyList<AgentLaunchPreset>)[] { ("Pi", Tereditor.Plugins.Pi.UI.PiUI.LaunchPresets), ("omp", Tereditor.Plugins.Omp.UI.OmpUI.LaunchPresets) })
        {
            var menu = AgentLaunchMenu.Attach(AgentConfigPane.StartButton("New" + name, "Start " + name, "Start " + name, new Border()), name + "Menu", "Start " + name, () => presets, _ => { }, touch: false);
            Require(menu.Items.OfType<MenuItem>().Select(item => (string?)item.Header).SequenceEqual(["Continue the last session", "Resume a session\u2026"]), name + "'s menu words");
        }
    }

    private static List<ChatSessionInfo> Sessions(DateTime now) =>
    [
        new("/s/a.jsonl", "Fix the failing build", now.AddMinutes(-3).ToUniversalTime().ToString("o")),
        new("/s/b.jsonl", "Review the session list", now.AddHours(-5).ToUniversalTime().ToString("o")) { ChatId = "chat-1" },
        new("/s/c.jsonl", "Name for the launcher", now.AddDays(-2).ToUniversalTime().ToString("o")),
        new("/s/d.jsonl", "Older work", now.AddDays(-40).ToUniversalTime().ToString("o"))
    ];

    // The load runs off the UI thread; a newer request cancels the one before it, and an empty store only says so.
    private static async Task Picker()
    {
        var fixture = new AgentContextChecks.Fixture();
        var picker = new ChatSessionPicker(fixture.Context());
        var uiThread = Environment.CurrentManagedThreadId;
        var first = new TaskCompletionSource<CancellationToken>();
        var firstRun = picker.ShowAsync(new Border(), async token =>
        {
            Require(Environment.CurrentManagedThreadId != uiThread, "the sessions are read off the UI thread");
            first.SetResult(token);
            await Task.Delay(Timeout.Infinite, token);
            return [];
        }, _ => { }, "none");
        var token = await first.Task;
        await picker.ShowAsync(new Border(), _ => Task.FromResult<IReadOnlyList<ChatSessionInfo>>([]), _ => { }, "none");
        await firstRun;
        Require(token.IsCancellationRequested, "a newer request cancels the load before it");
    }

    private static void Pump()
    {
        for (var pass = 0; pass < 20; pass++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Thread.Sleep(5); }
    }

    private static void Render(string root)
    {
        var original = Ui.Theme;
        var application = Application.Current!;
        var variant = application.RequestedThemeVariant;
        try
        {
            foreach (var theme in new[] { "light", "dark" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                application.RequestedThemeVariant = theme == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
                var picked = new List<string>();
                var panel = ChatSessionPicker.Build(Sessions(DateTime.Now), session => picked.Add(session.SessionId), 420);
                var window = new Window { Width = 460, Height = 420, Content = new Border { Padding = new Thickness(12), Child = panel }, Background = Ui.Surface };
                window.Show();
                try
                {
                    Pump();
                    var titles = panel.GetLogicalDescendants().OfType<TextBlock>().Select(text => text.Text).ToArray();
                    Require(new[] { "Fix the failing build", "Review the session list", "Name for the launcher", "Older work" }.All(title => titles.Contains(title)), $"{theme}: every session is listed with its title");
                    Require(panel.GetLogicalDescendants().OfType<TextBox>().Any(box => box.Name == "ChatSessionSearch"), $"{theme}: the list has its search box");
                    using var frame = window.CaptureRenderedFrame();
                    Require(frame is not null, $"{theme}: the list rendered");
                    var path = CheckRoot.Artifact("agent-resume", $"resume-list-{theme}.png");
                    frame!.Save(path, PngBitmapEncoderOptions.Default);
                    Console.WriteLine("RENDER " + path);
                }
                finally { window.Close(); }
            }
        }
        finally { Ui.Apply(original); application.RequestedThemeVariant = variant; }
    }
}