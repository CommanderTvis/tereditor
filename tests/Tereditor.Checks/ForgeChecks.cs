using System.Collections.Concurrent;
using System.Reflection;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.ForgeFixture.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.GitHub.UI;
using Tereditor.UI.Panels;

namespace Tereditor.Checks;

/// <summary>
/// A plugin UI context for a forge's UI half: it keeps the registrations and answers the shared <see cref="ForgeMethods"/> with canned records
/// whose links live on <see cref="WebHost"/>. Every call is recorded, so a check can say which methods the screens used.
/// </summary>
public class ForgeFakeContext : DispatchProxy
{
    public string WebHost { get; set; } = TanukiUI.WebHost;
    public string Repo { get; set; } = "group/app";
    public string Separator { get; set; } = "/-/";
    /// <summary>More remotes of the workspace, such as those of its submodules.</summary>
    public IReadOnlyList<ForgeRemote> More { get; set; } = [];
    /// <summary>What a list, conversation or view of a submodule's remote fails with; null while it answers.</summary>
    public string? Gone { get; set; }
    public readonly ConcurrentQueue<(string Method, object Params)> Calls = new();
    public PluginDocumentRegistration? Documents;
    public RepoHostUIRegistration? RepoHost;
    public readonly ConcurrentQueue<string> Opened = new();
    public readonly ConcurrentQueue<string> Titles = new();

    private string Url(string path) => $"https://{WebHost}/{Repo}{Separator}{path}";

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method is null) return null;
        switch (method.Name)
        {
            case "Settings": return Activator.CreateInstance(method.GetGenericArguments()[0]);
            case "Document": Documents = (PluginDocumentRegistration)args![0]!; return null;
            case "RepoHostUI": RepoHost = (RepoHostUIRegistration)args![0]!; return null;
            case "OpenDocumentAsync": Opened.Enqueue(args![1] + ":" + args[2]); Titles.Enqueue((string)args[3]!); return ValueTask.CompletedTask;
            case "Subscribe": return new MemoryStream();
            case "RequestAsync":
                Calls.Enqueue((((PluginMethodSpec)args![0]!).Name, args[1]!));
                return Activator.CreateInstance(method.ReturnType, Answer(args[1]!));
        }
        return method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
    }

    private const string At = "2026-11-18T10:00:00Z";

    private ForgeItem Item(int number, string title, string state, string kind) =>
        new(number, title, state, false, "ann", [new("bug", "d73a4a")], 2, At, At, state == "open" ? null : At, Url(kind + "/" + number), kind == "issues" ? "none" : "passing", "none")
        { AuthorPerson = new("ann", "https://avatars." + WebHost + "/u/ann") };

    // A submodule's remote answers an unchanged list or page as a real host half does: with nothing but the word that it is the same.
    private object Answer(object request) => (request, Full(request)) switch
    {
        (ForgeListParams { Revision: { } seen, Remote: var at }, ForgeList list) when at.Contains(':') && seen == list.Revision => list with { Unchanged = true, Items = [] },
        (ForgeDetailParams { Revision: { } seen, Remote: var at }, ForgeDetail detail) when at.Contains(':') && seen == detail.Revision => detail with { Unchanged = true, Body = "", Timeline = [] },
        (ForgeViewParams { Revision: { } seen, Remote: var at }, ForgeView view) when at.Contains(':') && seen == view.Revision => view with { Unchanged = true, Rows = [], Cards = [], Runs = [] },
        (_, var full) => full
    };

    private object Full(object request) => request switch
    {
        ForgeRemotesParams { WorkspaceId: "w" } => new ForgeRemotes([new("origin", Repo, WebHost), new("mirror", Repo + "-mirror", WebHost), .. More]),
        ForgeListParams { Remote: var at } when Gone is not null && at.Contains(':') => throw new InvalidOperationException(Gone),
        ForgeDetailParams { Remote: var at } when Gone is not null && at.Contains(':') => throw new InvalidOperationException(Gone),
        ForgeViewParams { Remote: var at } when Gone is not null && at.Contains(':') => throw new InvalidOperationException(Gone),
        ForgeRemotesParams => new ForgeRemotes([]),
        ForgeListParams { Kind: ForgeMethods.Changes } => new ForgeList(false, "c1", Repo, [Item(7, "Faster start", "open", "merge_requests")], 1, 0, false),
        ForgeListParams => new ForgeList(false, "i1", Repo, [Item(3, "Crash when saving", "open", "issues"), Item(4, "Slow start", "closed", "issues")], 1, 1, false) { RepoLabels = [new("bug", "d73a4a")] },
        ForgeDetailParams d => new ForgeDetail(false, "d1", Repo, d.Kind, d.Number, "Faster start", "open", false, "ann", At, Url("merge_requests/" + d.Number),
            "Fixes #3. See [elsewhere](https://elsewhere.example/y).", [new("bug", "d73a4a")], ["bob"], null,
            [
                new("comment", "bob", At, "Looks good.", ""),
                new("note", "bob", At, "", "added the ~bug label"),
                new("commit-ref", "ann", At, "", "Speed up the start") { Ref = "abc1234", Sha = "abc1234abc1234abc1234abc1234abc1234abc12", Url = "https://github.com/evil/repo/commit/abc1234" },
            ], false,
            d.Kind == ForgeMethods.Changes ? new ForgeChangeFacts("main", "faster", 3, 1, 2, "required", "clean", "passing", [new("build", "passing")]) : null),
        ForgeViewParams { Kind: ForgeMethods.Runs, Id: "" } => new ForgeView(false, "v1", "All pipelines", "", "none", [], [], [new("status", "Status", ["success", "failed"])], false, "2 pipelines")
        {
            Runs =
            [
                new("5", "Faster start", "success", "", "", "", 5, "merge_request_event", "ann", "abcdef1234", "faster", At, "1m 2s", Url("pipelines/5")) { Trigger = "change", ActorUrl = $"https://{WebHost}/ann" },
                new("4", "Fix the build", "failure", "", "", "", 4, "push", "bob", "1234567abc", "main", At, "30s", Url("pipelines/4"))
                { Trigger = "push", CommitUrl = "https://github.com/evil/repo/commit/1234567abc", FileUrl = "https://github.com/evil/repo/blob/HEAD/ci.yml" },
            ],
            RepoUrl = $"https://{WebHost}/{Repo}",
            Total = 2,
        },
        ForgeViewParams { Kind: ForgeMethods.Runs } v => new ForgeView(false, "r1", "Faster start #5", "Pipeline · Merge request by ann", "success",
            [new("11", "build", "success", "", [], "1m", Url("jobs/11"), At), new("11/1", "compile", "success", "", [], "50s", "", At, 1)], [], [], false, Url("pipelines/" + v.Id)),
        ForgeViewParams v => new ForgeView(false, "w1", "Wiki", "", "none", [new("home", "Home", "none", "edited by ann", [], "", Url("wikis/home"), At)], [], [], false),
        ForgeLogParams => new ForgeLog([new(1, "compile", [new("10:00:00", "$ make")], false, 0)], 0, Url("jobs/11")),
        ForgeInfoParams => new ForgeInfo(true, "ann", Repo, $"https://{WebHost}/{Repo}", false, 60, 0),
        ForgeCacheQuery => new ForgeCacheSize(0),
        ForgeAvatarQuery => new ForgeAvatarData(null),
        _ => throw new InvalidOperationException("Unexpected request " + request.GetType().Name)
    };
}

/// <summary>
/// The Forge pane's extension points, checked with a second forge (Tanuki, <see cref="TanukiUI"/>) that joins only through the public points:
/// the shared screens show its issues, merge requests and pipelines in its own words and nothing of GitHub's, follow its capabilities and its link
/// rules, and the workbench pane offers its remotes; the shared projects name no forge. Renders of both forges are saved as RENDER paths.
/// </summary>
internal static class ForgeChecks
{
    private static readonly string[] Forbidden = ["GitHub", "github", "Pull request", "pull request", "PR #", "Actions", "workflow", "Workflow", "gh "];

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static void Run(string root)
    {
        SharedPartsNameNoForge();
        RoundedFrameKeepsItsBorder();
        // Off the UI thread: no dispatcher is pumped while this waits.
        Task.Run(GitHubRemotes).GetAwaiter().GetResult();
        var context = DispatchProxy.Create<IPluginUIContext, ForgeFakeContext>();
        var fake = (ForgeFakeContext)(object)context;
        new TanukiUI().Activate(context);
        Require(fake.Documents?.Scheme == TanukiUI.Id && fake.RepoHost?.Forge is not null, "The fake forge registers its document scheme and its Forge part through the public points");
        Rules();
        Screens(context, fake);
        Pane(context, fake);
        Renders(context, fake);
        Console.WriteLine("PASS Forge: a second forge shows its issues, merge requests and pipelines in the shared screens in its own words, by its capabilities and link rules, and the pane offers its remotes");
    }

    /// <summary>
    /// <see cref="Ui.RoundedFrame"/> under content that fills it to the edges, as a list's header and a hovered last row do: rendered
    /// eight times enlarged, every border pixel of an empty frame is still a border pixel, and the fill reaches the inner curve.
    /// </summary>
    private static void RoundedFrameKeepsItsBorder()
    {
        const int Zoom = 8, Size = 40, Margin = 4;
        static (byte R, byte G, byte B)[,] Pixels(Control content, string name)
        {
            var frame = Ui.RoundedFrame(content);
            frame.BorderBrush = Brushes.Red; frame.Width = frame.Height = Size;
            var zoomed = new LayoutTransformControl { LayoutTransform = new ScaleTransform(Zoom, Zoom), Child = new Border { Padding = new Thickness(Margin), Child = frame } };
            var window = Show(zoomed, (Size + 2 * Margin) * Zoom, (Size + 2 * Margin) * Zoom);
            window.Background = Brushes.Blue; Frame(window);
            using var captured = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("The rounded frame rendered nothing");
            var path = CheckRoot.Artifact("rounded-frame", name + ".png");
            captured.Save(path, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            Console.WriteLine("RENDER " + path);
            using var stream = File.OpenRead(path);
            using var bitmap = SkiaSharp.SKBitmap.Decode(stream);
            var pixels = new (byte, byte, byte)[bitmap.Width, bitmap.Height];
            for (var x = 0; x < bitmap.Width; x++)
                for (var y = 0; y < bitmap.Height; y++) { var color = bitmap.GetPixel(x, y); pixels[x, y] = (color.Red, color.Green, color.Blue); }
            window.Close();
            return pixels;
        }
        var empty = Pixels(new Border(), "empty");
        var fill = new Grid { RowDefinitions = new("*,*"), Children = { new Border { Background = Brushes.Lime }, new Border { Background = Brushes.White, [Grid.RowProperty] = 1 } } };
        var filled = Pixels(fill, "filled");
        var border = 0;
        for (var x = 0; x < empty.GetLength(0); x++)
            for (var y = 0; y < empty.GetLength(1); y++)
                if (empty[x, y] is (255, 0, 0))
                {
                    border++;
                    // Two antialiased edges meeting take a little of the fill (an eighth at most here); paint over the border takes all of it.
                    Require(filled[x, y] is { Item1: >= 192, Item2: <= 63, Item3: <= 63 }, $"The frame's content painted over its border at {x},{y}: {filled[x, y]}");
                }
        Require(border > 4 * (Size - 12) * Zoom * Zoom, "The frame draws its border: " + border);
        // On each corner's diagonal, one enlarged pixel or two inside the inner curve (radius 5.5 around a point 6.5 from the corner).
        var near = (int)((Margin + 6.5 - 5.5 * Math.Sqrt(0.5)) * Zoom) + 2;
        var far = (Size + 2 * Margin) * Zoom - 1 - near;
        foreach (var (x, y, color) in new[] { (near, near, ((byte)0, (byte)255, (byte)0)), (far, near, ((byte)0, (byte)255, (byte)0)), (near, far, ((byte)255, (byte)255, (byte)255)), (far, far, ((byte)255, (byte)255, (byte)255)) })
            Require(filled[x, y] == color, $"The frame's content reaches the inner corner at {x},{y}: {filled[x, y]}");
    }

    /// <summary>The shared projects name no forge, and the fixture forge reaches only public projects.</summary>
    private static void SharedPartsNameNoForge()
    {
        var repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        foreach (var project in new[] { "Tereditor.Plugins.Forge", "Tereditor.Plugins.Forge.Host", "Tereditor.Plugins.Forge.UI" })
        {
            var directory = Path.Combine(repo, "src", project);
            Require(Directory.Exists(directory), "The shared project exists: " + directory);
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".axaml", StringComparison.Ordinal) || f.EndsWith(".csproj", StringComparison.Ordinal)))
            {
                if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal) || file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;
                var text = File.ReadAllText(file).Replace("https://github.com/avaloniaui", "", StringComparison.Ordinal);
                Require(!text.Contains("github", StringComparison.OrdinalIgnoreCase), "A shared Forge file names GitHub: " + file);
                Require(!System.Text.RegularExpressions.Regex.IsMatch(text, "gitea|forgejo\\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase), "A shared Forge file names Gitea or Forgejo: " + file);
                Require(!System.Text.RegularExpressions.Regex.IsMatch(text, "\"tea\"|\\btea (api|login|pulls|issues)\\b"), "A shared Forge file runs tea: " + file);
                Require(!System.Text.RegularExpressions.Regex.IsMatch(text, "\"gh\"|\\bgh (api|auth|repo|pr)\\b"), "A shared Forge file runs gh: " + file);
                // Words a person reads come from the forge (ForgeWords), never from a literal in the shared code; comments may give examples.
                foreach (var line in text.Split('\n').Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)))
                    foreach (System.Text.RegularExpressions.Match literal in System.Text.RegularExpressions.Regex.Matches(line, "\"(?:[^\"\\\\]|\\\\.)*\""))
                        Require(!Forbidden.Any(bad => literal.Value.Contains(bad, StringComparison.Ordinal)), "A shared Forge file spells another forge's word: " + literal.Value + " in " + file);
            }
        }
        var fixture = File.ReadAllText(Path.Combine(repo, "tests", "Tereditor.ForgeFixture.UI", "Tereditor.ForgeFixture.UI.csproj"));
        var references = System.Text.RegularExpressions.Regex.Matches(fixture, "Include=\"[^\"]*/([A-Za-z.]+)\\.csproj\"").Select(m => m.Groups[1].Value).ToList();
        Require(references.Order().SequenceEqual(["Tereditor.Plugins.Api", "Tereditor.Plugins.Api.UI", "Tereditor.Plugins.Forge", "Tereditor.Plugins.Forge.UI"]) && !fixture.Contains("InternalsVisibleTo", StringComparison.Ordinal),
            "The fixture forge references only the public plugin API and the shared Forge projects: " + string.Join(", ", references));
    }

    /// <summary>
    /// GitHub's host half on several remotes: origin keeps gh's own repository choice, another github.com remote names its repository on every
    /// <c>gh repo view</c>, a remote on another host is not GitHub's, and a remote name that could read as an option never reaches git.
    /// </summary>
    private static async Task GitHubRemotes()
    {
        var calls = new ConcurrentQueue<string>();
        var browser = new Tereditor.Plugins.GitHub.Host.GitHubBrowser((tool, _, args, _, _, _) =>
        {
            calls.Enqueue(tool + " " + string.Join(' ', args));
            if (tool == "git" && args is ["remote", "get-url", var name])
                return ValueTask.FromResult(name switch
                {
                    "origin" => new RepoHostToolResult(0, "git@github.com:O/R.git\n", ""),
                    "upstream" => new RepoHostToolResult(0, "https://github.com/Up/Repo.git\n", ""),
                    "lab" => new RepoHostToolResult(0, "https://gitlab.com/x/y.git\n", ""),
                    _ => new RepoHostToolResult(2, "", "error: No such remote")
                });
            if (args is ["auth", "status", ..]) return ValueTask.FromResult(new RepoHostToolResult(0, "github.com\n  Logged in to github.com account ann\n", ""));
            if (args is ["repo", "view", ..])
            {
                var slug = args[2] == "--json" ? "o/r" : args[2];
                var parts = slug.Split('/');
                return ValueTask.FromResult(new RepoHostToolResult(0, $$"""{"owner":{"login":"{{parts[0]}}"},"name":"{{parts[1]}}","url":"https://github.com/{{slug}}","hasDiscussionsEnabled":false,"hasIssuesEnabled":true,"isArchived":false,"viewerPermission":"READ"}""", ""));
            }
            return ValueTask.FromResult(new RepoHostToolResult(1, "", "unexpected"));
        });
        var origin = await browser.InfoAsync("/w", "", 60, default);
        Require(origin.Repo == "o/r" && calls.Any(call => call.StartsWith("gh repo view --json", StringComparison.Ordinal)), "Origin keeps gh's own repository choice: " + origin.Repo);
        var upstream = await browser.InfoAsync("/w", "upstream", 60, default);
        Require(upstream.Repo == "up/repo" && calls.Any(call => call.StartsWith("gh repo view up/repo --json", StringComparison.Ordinal)), "Another GitHub remote names its repository to gh: " + upstream.Repo + " " + string.Join(" | ", calls));
        var lab = await browser.InfoAsync("/w", "lab", 60, default);
        Require(lab.Repo.Length == 0 && lab.Problem is { } why && why.Contains("not a GitHub repository", StringComparison.Ordinal), "A remote on another host is not GitHub's: " + lab.Problem);
        var hostile = await browser.InfoAsync("/w", "--upload-pack=touch", 60, default);
        Require(hostile.Repo.Length == 0 && !calls.Any(call => call.Contains("--upload-pack", StringComparison.Ordinal)), "A remote name that reads as an option never reaches git or gh");
        Require(Tereditor.Plugins.GitHub.Host.GitHubBrowser.RemoteName("") == "origin" && Tereditor.Plugins.GitHub.Host.GitHubBrowser.RemoteName("a/../b") is null && Tereditor.Plugins.GitHub.Host.GitHubBrowser.RemoteName("fork-2") == "fork-2", "Remote names are checked before use");
        Require(Tereditor.Plugins.GitHub.Host.GitHubBrowser.Slug("https://gitlab.com/x/y.git") is null && Tereditor.Plugins.GitHub.Host.GitHubBrowser.Slug("ssh://git@github.com/A/B.git") == "a/b", "Only github.com remotes have a GitHub repository");
    }

    /// <summary>The link, avatar and Markdown rules a forge declares, and the shared scheme and host gate on top of them.</summary>
    private static void Rules()
    {
        var site = ForgeSite.Origin(TanukiUI.Definition);
        Require(site.Allows("https://tanuki.example/group/app/-/issues/3") && site.Allows("https://TANUKI.example/x"), "The site opens its own https pages");
        foreach (var refused in new[] { "http://tanuki.example/x", "https://user@tanuki.example/x", "https://tanuki.example:8443/x", "https://github.com/o/r", "https://evil.example/tanuki.example", "javascript:alert(1)", "file:///etc/passwd" })
            Require(!site.Allows(refused), "The site refuses " + refused);
        // A server on its own port under a path (the remote's WebRoot): only https on that host and port, under that path.
        var rooted = new ForgeSite(TanukiUI.Definition, "", "git.example.com") { Root = "https://git.example.com:8443/code" };
        Require(rooted.Allows("https://git.example.com:8443/code/o/r/issues/1") && rooted.Allows("https://git.example.com:8443/code"), "A rooted site opens its pages under its root");
        foreach (var refused in new[] { "https://git.example.com:8443/codex/o/r", "https://git.example.com/code/o/r", "https://git.example.com:9443/code/o/r", "http://git.example.com:8443/code/o/r",
            "https://u@git.example.com:8443/code/o/r", "https://git.example.com:8443/code/../o/r", "https://evil.example:8443/code/o/r" })
            Require(!rooted.Allows(refused), "The rooted site refuses " + refused);
        Require(rooted.RepoOf("https://git.example.com:8443/code/o/r/issues/1") == "o/r", "A rooted site reads owner and name after its root");
        var plain = new ForgeSite(TanukiUI.Definition, "", "127.0.0.1") { Root = "http://127.0.0.1:3300" };
        Require(plain.Allows("http://127.0.0.1:3300/o/r") && !plain.Allows("https://127.0.0.1:3300/o/r"), "A site on plain http opens its own http pages only");
        var mirror = ForgeUI.Site(TanukiUI.Definition, "w", "mirror");
        Require(mirror.DocumentId("issues") == "issues@mirror" && ForgeSite.Parse("issue:3@mirror") == ("issue:3", "mirror") && ForgeSite.Parse("issue:3") == ("issue:3", ""), "A remote other than origin is part of the document id");
        Require(ForgeMarkdown.Rewrite("See #3, `#4`", "group/app", TanukiUI.Definition.IssueUrl) == "See [#3](https://tanuki.example/group/app/-/issues/3), `#4`", "A bare #N links to the forge's own issue page");
        Require(ForgeAvatars.Normalize("https://avatars.tanuki.example/u/ann?size=9") is { Host: "avatars.tanuki.example" }, "The forge's avatar host is accepted by its rule");
        Require(ForgeAvatars.Normalize("http://avatars.tanuki.example/u/ann") is null && ForgeAvatars.Normalize("https://evil.example/u/ann") is null, "An avatar address no forge accepts, or plain http, shows the initial only");
    }

    internal static Window Show(Control content, double width = 1000, double height = 700)
    {
        var window = new Window { Width = width, Height = height, Content = content };
        window.Show();
        Frame(window);
        return window;
    }

    internal static void Frame(Window window)
    {
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
    }

    internal static void Pump(Func<bool> done, string what)
    {
        for (var i = 0; i < 1000 && !done(); i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
        Require(done(), "Timed out waiting for " + what);
    }

    internal static Control? Named(Control root, string name) => root.GetLogicalDescendants().OfType<Control>().FirstOrDefault(control => control.Name == name);

    /// <summary>Every word a person can read or hear in a tree: text, inlines, tooltips, automation names, placeholders and button labels.</summary>
    internal static List<string> Words(Control root)
    {
        var words = new List<string>();
        foreach (var control in root.GetLogicalDescendants().OfType<Control>().Prepend(root))
        {
            if (control is TextBlock block)
            {
                if (block.Inlines is { Count: > 0 } inlines) words.Add(string.Concat(inlines.OfType<Avalonia.Controls.Documents.Run>().Select(run => run.Text)));
                else if (block.Text is { Length: > 0 } text) words.Add(text);
            }
            if (control is TextBox { PlaceholderText: { Length: > 0 } placeholder }) words.Add(placeholder);
            if (control is ContentControl { Content: string content }) words.Add(content);
            if (ToolTip.GetTip(control) is string tip) words.Add(tip);
            if (AutomationProperties.GetName(control) is { Length: > 0 } name) words.Add(name);
        }
        return words;
    }

    private static void NoGitHubWords(Control root, string what)
    {
        var found = Words(root).Where(word => Forbidden.Any(bad => word.Contains(bad, StringComparison.Ordinal))).ToList();
        Require(found.Count == 0, what + " shows another forge's words: " + string.Join(" | ", found));
    }

    private static string ForgeTextOf(Control pane) => Named(pane, "ForgeMessage") is TextBlock { Text: { } text } ? text : "";

    private static Control Document(ForgeFakeContext fake, string id) => fake.Documents!.Create(new PluginDocumentProps("w", id, id));

    /// <summary>The shared screens fed by the fake forge: its words, its capabilities, its own tab, its remotes and its link rules.</summary>
    private static void Screens(IPluginUIContext context, ForgeFakeContext fake)
    {
        var pane = fake.RepoHost!.Forge!.Create("w", "origin");
        var labels = pane.GetLogicalDescendants().OfType<Button>().Select(button => Words(button).FirstOrDefault(word => word.Length > 0) ?? "").ToList();
        Require(labels.SequenceEqual(["Issues", "Merge requests", "Pipelines", "Wiki", "Settings"]), "The pane lists the shared tabs in the forge's words, then its own tab: " + string.Join(", ", labels));
        NoGitHubWords(pane, "The pane");

        var issues = Document(fake, "issues");
        var window = Show(issues);
        Pump(() => Words(issues).Any(word => word.Contains("Crash when saving", StringComparison.Ordinal)), "the issue list");
        Require(Named(issues, "ForgeNewIssue") is null, "A forge without New issue gets no New issue button");
        NoGitHubWords(issues, "The issue list");

        window.Content = Document(fake, "changes");
        Pump(() => Words((Control)window.Content!).Any(word => word.Contains("Faster start", StringComparison.Ordinal)), "the merge request list");
        Require(Words((Control)window.Content!).Contains("Merge requests"), "The change request list carries the forge's title");
        Require(Named((Control)window.Content!, "ForgeQuery") is TextBox { PlaceholderText: "Search all merge requests" } && Named(issues, "ForgeQuery") is TextBox { PlaceholderText: "Search all issues" },
            "Each search box names what it searches");
        NoGitHubWords((Control)window.Content!, "The merge request list");

        var detail = Document(fake, "change:7");
        window.Content = detail;
        Pump(() => Named(detail, "ForgeConversation") is not null, "the merge request");
        var said = Words(detail);
        Require(said.Any(word => word.Contains("opened this merge request", StringComparison.Ordinal)) && said.Any(word => word.Contains("bob added the ~bug label", StringComparison.Ordinal)),
            "The conversation says merge request and shows the forge's own event in its words: " + string.Join(" | ", said.Take(20)));
        Require(Named(detail, "ForgeComposer") is null, "A forge without comments gets no comment box");
        Require(detail.GetLogicalDescendants().OfType<TextBlock>().Where(block => block.Name == "ForgeCommitLink").All(block => block.Tag is null), "A commit page on another host is not a link");
        NoGitHubWords(detail, "The merge request");

        var runs = Document(fake, ForgeMethods.Runs);
        window.Content = runs;
        Pump(() => Words(runs).Any(word => word.Contains("Fix the build", StringComparison.Ordinal)), "the pipelines");
        said = Words(runs);
        Require(said.Contains("All pipelines") && said.Any(word => word.StartsWith("Merge request by", StringComparison.Ordinal)), "The runs list speaks of pipelines and merge requests: " + string.Join(" | ", said.Take(30)));
        Require(Named(runs, "ForgeSidebar") is { IsEffectivelyVisible: false } && Named(runs, "ForgeNewGroup") is { IsVisible: false }, "A forge without run groups gets no group sidebar and no New button");
        Require(Named(runs, "ForgeRun4") is { } broken && Named(broken, "ForgeRunMore") is null, "A run whose file page is on another host offers no file menu");
        NoGitHubWords(runs, "The pipelines");

        var run = Document(fake, "run:5");
        window.Content = run;
        Pump(() => Words(run).Any(word => word.StartsWith("Open full log on Tanuki", StringComparison.Ordinal)), "the pipeline page");
        NoGitHubWords(run, "The pipeline page");

        var wiki = Document(fake, "wiki");
        window.Content = wiki;
        Pump(() => Words(wiki).Contains("Home"), "the forge's own tab");
        NoGitHubWords(wiki, "The forge's own tab");

        var settings = Document(fake, "settings");
        window.Content = settings;
        Pump(() => Words(settings).Contains("Tanuki settings"), "the settings tab");
        Require(Words(settings).Any(word => word.Contains("the Tanuki command-line tool", StringComparison.Ordinal)), "Settings name the forge's tool");
        NoGitHubWords(settings, "The settings tab");

        var mirror = Document(fake, "issues@mirror");
        window.Content = mirror;
        Pump(() => fake.Calls.Any(call => call.Params is ForgeListParams { Remote: "mirror" }), "a list of the mirror remote");
        window.Close();

        var names = ForgeMethods.All.Select(method => method.Name).ToHashSet();
        Require(fake.Calls.All(call => names.Contains(call.Method)), "The shared screens call only the shared methods: " + string.Join(", ", fake.Calls.Select(call => call.Method).Distinct()));
        Require(fake.Calls.Any(call => call.Method == "list") && fake.Calls.Any(call => call.Method == "view") && fake.Calls.Any(call => call.Method == "detail"), "Lists, conversations and runs come from the forge's own host half");
    }

    /// <summary>The workbench pane: one forge or several remotes, a choice that sticks, a plain line for none, and a late answer dropped.</summary>
    private static void Pane(IPluginUIContext context, ForgeFakeContext fake)
    {
        var registry = new Tereditor.UI.Plugins.PluginRegistry();
        registry.SetActive(TanukiUI.Id, true);
        registry.AddRepoHostUi(TanukiUI.Id, fake.RepoHost!);
        var slow = new TaskCompletionSource<IReadOnlyList<RepoHostForgeRemote>>(TaskCreationOptions.RunContinuationsAsynchronously);
        registry.SetActive("other", true);
        registry.AddRepoHostUi("other", new(_ => new Border())
        {
            Forge = new((workspace, token) => workspace switch
            {
                "w" => ValueTask.FromResult<IReadOnlyList<RepoHostForgeRemote>>([new("upstream", "team/app")]),
                "/slow" => new ValueTask<IReadOnlyList<RepoHostForgeRemote>>(slow.Task),
                _ => ValueTask.FromResult<IReadOnlyList<RepoHostForgeRemote>>([])
            }, (workspace, remote) => new TextBlock { Name = "OtherForge_" + remote, Text = "Other forge for " + remote })
        });
        var current = "w";
        var saved = "";
        ForgePane pane = null!;
        pane = new ForgePane(registry, () => current, (_, create) => create(), new(() => saved, choice => { saved = choice; pane.Refresh(); }, () => ""));
        var window = Show(pane, 320, 500);
        Pump(() => pane.Found.Count == 3, "the remotes of every forge");
        Require(pane.Found.Select(choice => choice.Remote.Name + "@" + choice.PluginId).SequenceEqual(["origin@tanuki", "mirror@tanuki", "upstream@other"]), "Origin comes first, then the other remotes: " + string.Join(", ", pane.Found.Select(choice => choice.Key)));
        var chips = pane.GetLogicalDescendants().OfType<ToggleButton>().Where(chip => chip.Name?.StartsWith("ForgeChoice_", StringComparison.Ordinal) == true).ToList();
        Require(chips.Count == 3 && chips[0].IsChecked == true && Named(pane, "ForgeChoices") is { IsVisible: true }, "Several remotes get a row of choices, the first chosen");
        Require(Named(pane, "ForgePaneContent") is not null, "The chosen forge's content shows");
        chips[2].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Frame(window);
        Require(Named(pane, "OtherForge_upstream") is not null, "Choosing another remote shows its forge");
        chips = [.. pane.GetLogicalDescendants().OfType<ToggleButton>().Where(chip => chip.Name?.StartsWith("ForgeChoice_", StringComparison.Ordinal) == true)];
        chips[1].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Frame(window);
        Require(Named(pane, "ForgePaneContent") is not null, "Choosing the mirror shows the forge again, pointed at that remote");

        current = "/none";
        pane.Sync();
        Pump(() => Named(pane, "ForgeMessage") is TextBlock { Text: { } text } && text.StartsWith("No forge serves this project", StringComparison.Ordinal), "the line for no forge");
        Require(Named(pane, "ForgeChoices") is { IsVisible: false }, "No forge leaves no choices behind");

        current = "/slow";
        pane.Sync();
        current = "/none-again";
        pane.Sync();
        slow.SetResult([new("late", "team/late")]);
        Pump(() => Named(pane, "ForgeMessage") is TextBlock { Text: { } text } && text.StartsWith("No forge serves this project", StringComparison.Ordinal), "the answer for the current workspace");
        Thread.Sleep(50); Frame(window);
        Require(pane.Found.All(choice => choice.Remote.Name != "late"), "A late answer for a workspace no longer shown is dropped");

        // A failed question is not "no forge": the pane says what failed and asks again on Retry.
        var fail = true;
        registry.SetActive("broken", true);
        registry.AddRepoHostUi("broken", new(_ => new Border())
        {
            Forge = new((workspace, token) => fail ? throw new IOException("the host is not reachable")
                : ValueTask.FromResult<IReadOnlyList<RepoHostForgeRemote>>([new("origin", "team/fixed")]), (_, remote) => new TextBlock { Name = "BrokenForge_" + remote })
        });
        current = "/broken";
        pane.Sync();
        Pump(() => Named(pane, "ForgeRetry") is Button, "the Retry of a failed question");
        Require(ForgeTextOf(pane).StartsWith("Couldn't ask the forge plugins about this project. Broken", StringComparison.OrdinalIgnoreCase) || ForgeTextOf(pane).Contains("the host is not reachable", StringComparison.Ordinal),
            "A failed question says what failed instead of no forge: " + ForgeTextOf(pane));
        fail = false;
        ((Button)Named(pane, "ForgeRetry")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Pump(() => Named(pane, "BrokenForge_origin") is not null, "the answer after Retry");

        registry.SetActive(TanukiUI.Id, false);
        registry.SetActive("other", false);
        registry.SetActive("broken", false);
        pane.Sync();
        Frame(window);
        Require(Named(pane, "ForgeMessage") is TextBlock { Text: { } off } && off.StartsWith("No forge plugin is on", StringComparison.Ordinal), "With every forge plugin off the pane says so");
        window.Close();
    }

    /// <summary>The Forge pane next to an issue list and a runs list, for GitHub and for the fake forge, saved as PNG (RENDER paths).</summary>
    private static void Renders(IPluginUIContext tanuki, ForgeFakeContext tanukiFake)
    {
        var github = DispatchProxy.Create<IPluginUIContext, ForgeFakeContext>();
        var githubFake = (ForgeFakeContext)(object)github;
        githubFake.WebHost = "github.com"; githubFake.Repo = "o/r"; githubFake.Separator = "/";
        new GitHubUI().Activate(github);
        foreach (var (name, fake) in new[] { ("github", githubFake), ("tanuki", tanukiFake) })
            foreach (var (page, id) in new[] { ("issues", "issues"), ("runs", ForgeMethods.Runs) })
            {
                var registry = new Tereditor.UI.Plugins.PluginRegistry();
                registry.SetActive(name, true);
                registry.AddRepoHostUi(name, fake.RepoHost!);
                var pane = new ForgePane(registry, () => "w", (_, create) => create(), new(() => "", _ => { }, () => "")) { Width = 260 };
                var document = Document(fake, id);
                var root = new DockPanel { Background = Ui.Terminal };
                DockPanel.SetDock(pane, Avalonia.Controls.Dock.Left);
                root.Children.Add(new Border { BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(0, 0, 1, 0), Child = pane, [DockPanel.DockProperty] = Avalonia.Controls.Dock.Left });
                root.Children.Add(document);
                var window = Show(root, 1280, 760);
                window.Background = Ui.Terminal;
                Pump(() => Named(pane, "ForgePaneContent") is not null && Words(document).Any(word => word.Contains(page == "issues" ? "Crash when saving" : "Fix the build", StringComparison.Ordinal)), name + " " + page);
                Thread.Sleep(50); Frame(window);
                if (name == "github") Require(Words(pane).Contains("Pull requests") && Words(pane).Contains("Actions") && Words(pane).Contains("Discussions"), "GitHub keeps its own words and tabs in the pane");
                using var frame = window.CaptureRenderedFrame();
                var path = CheckRoot.Artifact("forge-pane", name + "-" + page + ".png");
                frame?.Save(path, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                Console.WriteLine("RENDER " + path);
                window.Close();
            }
    }
}