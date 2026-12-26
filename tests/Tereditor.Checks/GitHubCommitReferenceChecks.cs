using System.Reflection;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;

using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.GitHub;
using Tereditor.Plugins.GitHub.Host;
using Tereditor.Plugins.GitHub.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

/// <summary>Commit references in a conversation: GitHub's signature states, grouping, the rows, the message button, opening a commit and a narrow tab.</summary>
internal static partial class GitHubBrowserChecks
{
    private const string LongSubject = "GitHub: titles and chips underline on hover, tabs pin headers, loading text sits in the middle of the tab";

    private static string CommitSha(int number) => new((char)('0' + number), 40);

    private static ForgeEvent Referenced(int number, string author, string subject, string body, string signature) =>
        new("commit-ref", author, "2026-11-01T11:00:00Z", body, subject)
        {
            Sha = CommitSha(number),
            Ref = CommitSha(number)[..7],
            Url = "https://github.com/o/r/commit/" + CommitSha(number),
            Signature = signature
        };

    private static ForgeDetail ReferencingDetail(string kind) => new(false, "r", "o/r", kind, 7, "Add b", "open", false, "ann", "2026-11-01T10:00:00Z", "https://github.com/o/r/issues/7", "Body", [], [], null,
    [
        Referenced(1, "ann", "GitHub: browse issues and pull requests in tabs", "Tabs for both lists.", "verified"),
        Referenced(2, "ann", LongSubject, "Headers stay.\n\nCo-Authored-By: Someone <someone@example.com>", "verified"),
        Referenced(3, "ann", "GitHub: fix browser build and its check", "", ""),
        Referenced(4, "ann", "GitHub: comments and job logs", "Logs too.", "unverified"),
        Referenced(5, "bob", "Git Graph: commits show their checks", "", "verified"),
        new("comment", "bob", "2026-11-01T12:00:00Z", "Nice", "NONE"),
        Referenced(6, "bob", "Contributors: charts and cards", "", "verified"),
        Referenced(7, "bob", "Contributors: fix check fixture", "", "")
    ], false, null);

    /// <summary>The host's reading of a commit's signature, and the one question it asks Git when a commit is clicked.</summary>
    private static async Task CommitReferenceHost()
    {
        Require(GitHubBrowser.SignatureState("VALID") == "verified", "A valid signature is verified");
        foreach (var state in new[] { "BAD_CERT", "BAD_EMAIL", "EXPIRED_KEY", "INVALID", "MALFORMED_SIG", "NOT_SIGNING_KEY", "NO_USER", "OCSP_REVOKED", "UNKNOWN_KEY", "UNKNOWN_SIG_TYPE", "UNVERIFIED_EMAIL" })
            Require(GitHubBrowser.SignatureState(state) == "unverified", state + " is unverified");
        foreach (var state in new[] { "", "UNSIGNED", "GPGVERIFY_ERROR", "GPGVERIFY_UNAVAILABLE", "OCSP_ERROR", "OCSP_PENDING", "SOMETHING_NEW" })
            Require(GitHubBrowser.SignatureState(state).Length == 0, "Nothing is said for '" + state + "'");
        Require(GitHubBrowser.SharedEvents.Contains("signature { state }", StringComparison.Ordinal), "The signature comes with the timeline query, not from a request per commit");

        var calls = new List<string>();
        var browser = new GitHubBrowser((tool, _, args, _, _, _) =>
        {
            calls.Add(tool + " " + string.Join(' ', args));
            return ValueTask.FromResult(new RepoHostToolResult(args[^1].StartsWith(CommitSha(1), StringComparison.Ordinal) ? 0 : 1, "", ""));
        });
        Require((await browser.HasCommitAsync("/w", CommitSha(1), default)).Found && !(await browser.HasCommitAsync("/w", CommitSha(2), default)).Found, "Git says whether the clone holds a commit");
        Require(calls[0] == "git cat-file -e " + CommitSha(1) + "^{commit}", "One cat-file asks it: " + calls[0]);
        Require(!(await browser.HasCommitAsync("/w", "--help", default)).Found && !(await browser.HasCommitAsync("/w", "abc1234", default)).Found && calls.Count == 2, "Only a full commit id reaches Git");
        Console.WriteLine("PASS GitHub commit signatures read only as GitHub states them; a clicked commit asks Git once");
    }

    public class CommitContext : DispatchProxy
    {
        internal readonly List<string> Opened = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (args is [_, ForgeCommitQuery query, _]) return new ValueTask<ForgeCommitFound>(new ForgeCommitFound(query.Sha == CommitSha(1)));
            if (method!.Name == nameof(IPluginUIContext.OpenCommitChanges)) lock (Opened) Opened.Add(args![0] + " " + args[1]);
            return null;
        }
    }

    private static void CommitReferenceRows()
    {
        var context = DispatchProxy.Create<IPluginUIContext, CommitContext>();
        var inApp = ((CommitContext)(object)context).Opened;
        var web = new List<string>();
        var tab = new ForgeListTab(context, GitHubUI.Site, "w", ForgeListTab.Issues) { AvatarSource = _ => Task.FromResult<byte[]?>(null), OpenWeb = url => { lock (web) web.Add(url); } };
        var detail = ReferencingDetail(ForgeListTab.Issues);
        tab.RenderDetail(detail);
        var window = Show(Scroller(tab), 900, 700);

        List<Control> Groups() => [.. window.GetLogicalDescendants().OfType<Control>().Where(c => c.Name == "ForgeCommitGroup")];
        static List<Control> All(Control root, string name) => [.. root.GetLogicalDescendants().OfType<Control>().Where(c => c.Name == name)];
        static string Header(Control group) => string.Concat(((TextBlock)All(group, "ForgeCommitPhrase")[0]).Inlines!.OfType<Run>().Select(r => r.Text));
        Rect In(Control control) => new(control.TranslatePoint(new Point(0, 0), window)!.Value, control.Bounds.Size);

        var groups = Groups();
        Require(groups.Count == 3, "One entry per run of one person's references, split by another person and by a comment: " + groups.Count);
        var ago = ForgeListTab.Ago("2026-11-01T11:00:00Z");
        Require(ago.Length > 0 && Header(groups[0]) == "ann added 4 commits that reference this issue " + ago, "Several commits share one header with a time: " + Header(groups[0]));
        Require(Header(groups[1]) == "bob added a commit that references this issue " + ago, "One commit has the singular header: " + Header(groups[1]));
        Require(Header(groups[2]).StartsWith("bob added 2 commits", StringComparison.Ordinal), "The comment between ends the entry before it");
        Require(All(groups[0], "ForgeAvatarann").Count == 1, "The header shows the actor's avatar");

        var first = groups[0];
        var subjects = All(first, "ForgeCommitLink").Cast<TextBlock>().ToList();
        var hashes = All(first, "ForgeCommitHash").Cast<TextBlock>().ToList();
        var pills = All(first, "ForgeCommitSignature").Cast<Border>().ToList();
        var buttons = All(first, "ForgeCommitMore").Cast<Button>().ToList();
        Require(subjects.Count == 4 && hashes.Count == 4 && subjects.All(s => s.FontFamily == Ui.CodeFont) && (string?)subjects[0].Tag == "https://github.com/o/r/commit/" + CommitSha(1), "Each commit has a monospace subject and id that link to it");
        Require(pills.Select(p => ((TextBlock)p.Child!).Text).SequenceEqual(["Verified", "Verified", "Unverified"]), "A pill shows only where GitHub gave a verdict");
        Require(ReferenceEquals(pills[0].BorderBrush, Ui.Success) && ReferenceEquals(((TextBlock)pills[0].Child!).Foreground, Ui.Success) && ReferenceEquals(pills[2].BorderBrush, Ui.Warning), "Verified is outlined in the success color, Unverified in the warning color");
        Require(buttons.Count == 3, "Only a commit with a message body has the button");
        Require(buttons.All(b => GlyphInk(b.Content) is { Width: > 0 } ink && ink.Width > ink.Height * 2), "The button shows GitHub's horizontal dots, not a vertical menu glyph: " + GlyphInk(buttons[0].Content));
        Require(hashes.Select(h => In(h).X).Distinct().Count() == 1 && pills.Select(p => In(p).Right).Distinct().Count() == 1, "The pills and the ids line up in columns");
        Require(Math.Abs(In(buttons[0]).X - In(subjects[0]).Right - 8) <= 1, "The button follows a short subject at once");
        Require(In(subjects[1]).Y > In(subjects[0]).Y && In(subjects[1]).Y - In(subjects[0]).Y <= 30, "Rows are compact");

        var bodies = All(first, "ForgeCommitBody");
        Require(bodies.Count == 3 && bodies.All(b => !b.IsVisible), "Bodies start hidden");
        buttons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Frame(window);
        Require(bodies[0].IsVisible && !bodies[1].IsVisible, "The button shows the body of its own commit");
        tab.RenderDetail(detail);
        Frame(window);
        first = Groups()[0];
        Require(All(first, "ForgeCommitBody")[0].IsVisible, "An open body stays open when the conversation redraws");
        ((Button)All(first, "ForgeCommitMore")[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(!All(first, "ForgeCommitBody")[0].IsVisible, "The button hides it again");

        var pointer = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Mouse, true);
        void Click(Control target, RawInputModifiers button, PointerUpdateKind update) => target.RaiseEvent(new PointerPressedEventArgs(target, pointer, window, new Point(1, 1), 1,
            new PointerPointProperties(button, update), KeyModifiers.None));
        void Until(Func<bool> done, string message) => Require(SpinWait.SpinUntil(() => { Dispatcher.UIThread.RunJobs(); return done(); }, TimeSpan.FromSeconds(10)), message);
        int Seen(List<string> list) { lock (list) return list.Count; }
        Click(All(first, "ForgeCommitLink")[0], RawInputModifiers.RightMouseButton, PointerUpdateKind.RightButtonPressed);
        Click(All(first, "ForgeCommitLink")[0], RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
        Until(() => Seen(inApp) == 1, "The subject of a commit the clone holds opens its changes in the app");
        Click(All(first, "ForgeCommitHash")[1], RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
        Until(() => Seen(web) == 1, "The id of a commit the clone lacks opens its github.com page");
        Require(inApp.SequenceEqual(["w " + CommitSha(1)]) && web.SequenceEqual(["https://github.com/o/r/commit/" + CommitSha(2)]), "Each left click opens its own commit once: " + string.Join('|', inApp) + " " + string.Join('|', web));
        window.Close();

        // The clone that holds a commit is the project's; a submodule's commit has its page on the forge only.
        var submodule = new ForgeListTab(context, GitHubUI.Site with { Remote = "libs/foo:origin" }, "w", ForgeListTab.Issues) { AvatarSource = _ => Task.FromResult<byte[]?>(null), OpenWeb = url => { lock (web) web.Add(url); } };
        submodule.RenderDetail(detail);
        window = Show(Scroller(submodule), 900, 700);
        Click(All(Groups()[0], "ForgeCommitLink")[0], RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
        Until(() => Seen(web) == 2 || Seen(inApp) == 2, "A commit of a submodule opens");
        Require(Seen(inApp) == 1 && web[^1] == "https://github.com/o/r/commit/" + CommitSha(1), "A commit of a submodule's repository opens on its forge, never in the project's history");
        window.Close();

        var pull = new ForgeListTab(context, GitHubUI.Site, "w", ForgeListTab.Pulls) { AvatarSource = _ => Task.FromResult<byte[]?>(null) };
        pull.RenderDetail(ReferencingDetail(ForgeListTab.Pulls));
        window = Show(Scroller(pull), 900, 700);
        Require(Header(Groups()[1]).Contains("references this pull request", StringComparison.Ordinal), "A pull request names itself");
        window.Close();

        var narrow = new ForgeListTab(context, GitHubUI.Site, "w", ForgeListTab.Issues) { AvatarSource = _ => Task.FromResult<byte[]?>(null) };
        narrow.RenderDetail(detail);
        window = Show(Scroller(narrow), 360, 700);
        first = Groups()[0];
        var subject = (TextBlock)All(first, "ForgeCommitLink")[1];
        var hash = (TextBlock)All(first, "ForgeCommitHash")[1];
        var pill = (Border)All(first, "ForgeCommitSignature")[1];
        var more = All(first, "ForgeCommitMore")[1];
        static double Natural(TextBlock text)
        {
            var copy = new TextBlock { Text = text.Text, FontFamily = text.FontFamily, FontSize = text.FontSize, FontWeight = text.FontWeight };
            copy.Measure(Size.Infinity);
            return copy.DesiredSize.Width;
        }
        Require(subject.Bounds.Width > 20 && subject.Bounds.Width < Natural(subject) / 2, $"A narrow tab cuts the subject first: {subject.Bounds.Width} of {Natural(subject)}");
        Require(hash.Bounds.Width >= Natural(hash) - 0.5 && pill.Bounds.Width >= Natural((TextBlock)pill.Child!) + 16, $"The id and the pill keep their size: {hash.Bounds.Width}, {pill.Bounds.Width}");
        Require(more.Bounds.Width == 22 && In(more).X >= In(subject).Right && In(pill).X >= In(more).Right && In(hash).X >= In(pill).Right && In(hash).Right <= 360,
            $"Subject, button, pill and id follow each other inside the tab: {In(subject)} {In(more)} {In(pill)} {In(hash)}");
        window.Close();
        CommitReferenceRenders(context, detail);
        Console.WriteLine("PASS GitHub commit references group by person, show verdicts and messages, open commits and survive a narrow tab");
    }

    /// <summary>The bounds of the ink of a kit icon: its mask's paths, without the transparent 24 px frame.</summary>
    private static Rect GlyphInk(object? icon) =>
        icon is Border { OpacityMask: DrawingBrush { Drawing: DrawingGroup group } }
            ? group.Children.OfType<GeometryDrawing>().Where(d => !ReferenceEquals(d.Brush, Brushes.Transparent)).Select(d => d.Geometry!.Bounds).Aggregate(default(Rect), (all, r) => all == default ? r : all.Union(r))
            : default;

    /// <summary>Pictures of the entries in both themes, wide and narrow, to compare with github.com (kept with TEREDITOR_CHECKS_KEEP=1).</summary>
    private static void CommitReferenceRenders(IPluginUIContext context, ForgeDetail detail)
    {
        var original = Ui.Theme;
        try
        {
            foreach (var theme in new[] { "dark", "light" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                foreach (var width in new[] { 900, 360 })
                {
                    var tab = new ForgeListTab(context, GitHubUI.Site, "w", ForgeListTab.Issues) { AvatarSource = _ => Task.FromResult<byte[]?>(null) };
                    tab.RenderDetail(detail with { Body = "", Timeline = [.. detail.Timeline.Take(5)] });
                    var window = Show(Scroller(tab), width, 620);
                    window.RequestedThemeVariant = theme == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
                    window.Background = Ui.Terminal;
                    ((Button)window.GetLogicalDescendants().OfType<Control>().First(c => c.Name == "ForgeCommitMore")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Frame(window);
                    using var frame = window.CaptureRenderedFrame();
                    var path = CheckRoot.Artifact("github-commit-references", $"{theme}-{width}.png");
                    frame?.Save(path, PngBitmapEncoderOptions.Default);
                    Console.WriteLine("RENDER " + path);
                    window.Close();
                }
            }
        }
        finally { Ui.Apply(original); }
    }
}