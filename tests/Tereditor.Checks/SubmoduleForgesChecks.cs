using System.Reflection;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Forge;
using Tereditor.Plugins.Forge.UI;
using Tereditor.Plugins.Gitea;
using Tereditor.Plugins.Gitea.Host;
using Tereditor.Plugins.GitHub.UI;
using Tereditor.UI.Panels;

namespace Tereditor.Checks;

/// <summary>
/// The forges of a project's submodules. The host half runs the real plugins over a project on GitHub with one submodule on a Forgejo server, one
/// on GitHub with a submodule of its own, one on a host nobody knows and one that is not checked out. The UI half gives the pane canned ones.
/// </summary>
internal static partial class TwoForgesChecks
{
    private const string Widget = "ssh://git@git.example.org:10022/team/widget.git";
    private const string Odd = "libs/spä ce";
    private const string OddId = "libs/sp%C3%A4%20ce:origin";

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static async Task Submodules(string parent, string shim, string teaHome)
    {
        var work = await PullRequestChecks.MakeRepo(parent, "app", github: true);
        await PullRequestChecks.MakeRepo(parent, "lib", github: false);
        var library = Path.Combine(parent, "lib.git");
        await File.WriteAllTextAsync(Path.Combine(shim, "logins.json"), Login);
        Directory.CreateDirectory(teaHome);
        await File.WriteAllTextAsync(Path.Combine(teaHome, "config.yml"), "logins: []\n");
        var log = Path.Combine(shim, "calls");

        var state = new HostStateStore(Path.Combine(parent, "state"));
        await state.ChangeAsync([HostStateChange.OpenProject(work)]);
        await using var runtime = new PluginRuntime(new()
        {
            StateDirectory = Path.Combine(parent, "state"),
            State = state,
            Builtins = [.. BuiltinPlugins.All.Where(plugin => plugin.Manifest.Id is "github" or "gitea")],
            Log = (_, _, _) => { }
        });
        await runtime.Start();
        await runtime.Schedule();

        async Task<ForgeRemote[]> Ask(string plugin) => [.. PluginJson.Convert<ForgeRemotes>(await runtime.CallAsync(new(plugin, ForgeMethods.Remotes.Name, new ForgeRemotesParams(work), "client"))).Remotes];
        async Task<string> Served(string plugin) => string.Join(' ', (await Ask(plugin)).Select(remote => remote.Id + "=" + remote.Repo));
        // The host's own lookup of the project's workspaces is not a forge's call.
        async Task<string[]> Calls(Func<Task> act)
        {
            await File.WriteAllTextAsync(log, "");
            await act();
            return [.. (await File.ReadAllLinesAsync(log)).Where(line => line.Length > 0 && !line.Contains(" worktree list ", StringComparison.Ordinal))];
        }
        async Task<string> Refused(string plugin, string method, object request)
        {
            try { await runtime.CallAsync(new(plugin, method, request, "client")); return ""; }
            catch (Exception error) { return error.Message; }
        }
        async Task<ForgeInfo> InfoAsync(string plugin, string remote) => PluginJson.Convert<ForgeInfo>(await runtime.CallAsync(new(plugin, ForgeMethods.Info.Name, new ForgeInfoParams(work) { Remote = remote }, "client")));

        // Without submodules the question costs what it did: Git lists the project's remotes, once.
        await Served("github");
        var calls = await Calls(() => Served("github"));
        Require(calls.SequenceEqual([work + "|git remote -v"]), "A project without submodules asks Git for its remotes once, as before: " + string.Join(" ; ", calls));

        var (gitDirectory, common) = GitMetadata.Find(work);
        object? Print() => GitMetadata.Fingerprint(gitDirectory!, common!);
        var before = Print();
        foreach (var path in new[] { "libs/widget", "libs/hub", "libs/odd host", "libs/off", Odd }) await Git(work, "submodule", "--quiet", "add", library, path);
        string In(string path) => Path.Combine(work, path);
        await Git(In("libs/widget"), "remote", "set-url", "origin", Widget);
        await Git(In("libs/hub"), "remote", "set-url", "origin", "https://owner:hunter2@github.com/Team/Hub.git");
        await Git(In("libs/hub"), "remote", "add", "upstream", "https://github.com/up/hub.git");
        await Git(In("libs/odd host"), "remote", "set-url", "origin", "https://me:hunter2@code.nowhere.example/a/b.git");
        await Git(In(Odd), "remote", "set-url", "origin", "git@github.com:team/space.git");
        await Git(In("libs/hub"), "submodule", "--quiet", "add", library, "vendor/inner");
        await Git(In("libs/hub/vendor/inner"), "remote", "set-url", "origin", "https://github.com/team/inner.git");
        await Git(work, "submodule", "--quiet", "deinit", "-f", "libs/off");
        Require(!Equals(Print(), before), "Adding submodules is a change of the repository, so the window hears of it.");

        const string Hubs = "origin=o/r libs/hub:origin=Team/Hub libs/hub:upstream=up/hub libs/hub/vendor/inner:origin=team/inner " + OddId + "=team/space";
        Require(await Served("github") == Hubs, "GitHub serves the project first, then its submodules and theirs by path: " + await Served("github"));
        Require(await Served("gitea") == "libs/widget:origin=team/widget", "The other forge serves the submodule on its server: " + await Served("gitea"));
        var offers = PluginJson.Convert<ForgeSignInOffers>(await runtime.CallAsync(new("gitea", ForgeSignInMethods.Offers.Name, new ForgeRemotesParams(work), "client"))).Addresses;
        Require(offers.SequenceEqual(["https://code.nowhere.example"]), "A submodule on an unknown server is offered as a sign-in, without the password in its address: " + string.Join(", ", offers));
        Console.WriteLine("PASS submodule forges: each forge serves the submodules on its hosts after the project, nested ones too; one that is not checked out or on an unknown host is nobody's");

        // Every request runs in the submodule's folder and names its repository.
        foreach (var (plugin, remote, folder, repo) in new[] { ("github", "", "", "o/r"), ("github", "libs/hub:origin", "libs/hub", "team/hub"), ("github", "libs/hub:upstream", "libs/hub", "up/hub"), ("github", OddId, Odd, "team/space"), ("github", "libs/hub/vendor/inner:origin", "libs/hub/vendor/inner", "team/inner") })
        {
            ForgeInfo? info = null;
            var made = await Calls(async () => info = await InfoAsync(plugin, remote));
            Require(info!.Repo == repo, $"{remote} answers for {repo}: {info.Repo} {info.Problem}");
            Require(made.Length > 0 && made.All(line => line.StartsWith(In(folder).TrimEnd('/') + "|", StringComparison.Ordinal)), $"{remote} runs only in its own folder: " + string.Join(" ; ", made));
        }
        foreach (var (what, method, request) in new (string, string, object)[]
        {
            ("The list", ForgeMethods.List.Name, new ForgeListParams(work, ForgeMethods.Issues, "is:open") { Remote = "libs/widget:origin" }),
            ("The change requests", ForgeMethods.List.Name, new ForgeListParams(work, ForgeMethods.Changes, "is:open") { Remote = "libs/widget:origin" }),
            ("An issue", ForgeMethods.Detail.Name, new ForgeDetailParams(work, ForgeMethods.Issues, 3) { Remote = "libs/widget:origin" }),
            ("The runs", ForgeMethods.View.Name, new ForgeViewParams(work, ForgeMethods.Runs, "", []) { Remote = "libs/widget:origin" }),
            ("The releases", ForgeMethods.View.Name, new ForgeViewParams(work, "releases", "", []) { Remote = "libs/widget:origin" }),
            ("A new issue", ForgeMethods.CreateIssue.Name, new ForgeCreateIssueParams(work, "Title", "Body") { Remote = "libs/widget:origin" }),
            ("The branches of a new pull request", GiteaContract.Branches.Name, new GiteaBranchesParams(work) { Remote = "libs/widget:origin" }),
        })
        {
            var made = await Calls(async () => await Refused("gitea", method, request));
            var asked = made.Where(line => line.Contains("|tea api", StringComparison.Ordinal)).ToArray();
            Require(asked.Length > 0 && asked.All(line => line.StartsWith(In("libs/widget") + "|", StringComparison.Ordinal) && (line.Contains("/repos/team/widget", StringComparison.Ordinal) || !line.Contains("/repos/", StringComparison.Ordinal))) && asked.Any(line => line.Contains("/repos/team/widget", StringComparison.Ordinal)),
                what + " goes to the submodule's repository: " + string.Join(" ; ", made));
        }
        var listed = await Calls(async () => await Refused("github", ForgeMethods.List.Name, new ForgeListParams(work, ForgeMethods.Issues, "is:open") { Remote = "libs/hub:origin" }));
        Require(listed.Any(line => line.Contains("repo:team/hub", StringComparison.OrdinalIgnoreCase)) && !listed.Any(line => line.Contains("repo:o/r", StringComparison.OrdinalIgnoreCase)), "GitHub's list searches the submodule's repository: " + string.Join(" ; ", listed));
        Console.WriteLine("PASS submodule forges: lists, items, runs, releases, new issues and pull requests run in the submodule's folder against its own repository");

        // An id picks among the submodules that are there. Everything else is refused before a program runs in any folder.
        var outside = Path.Combine(parent, "lib");
        foreach (var hostile in new[] { "../lib:origin", outside + ":origin", "libs/hub/../widget:origin", "libs/hub/:origin", "./libs/hub:origin", "libs//hub:origin", "libs%2Fhub:origin", "libs/spä ce:origin", "libs\\hub:origin", ":origin",
            "libs:origin", "libs/hub/vendor:origin", "libs/hub/.git:origin", "a.txt:origin", "libs/hub:--upload-pack=touch", "libs/hub:-c", "libs/hub:" })
        {
            var why = "";
            var made = await Calls(async () => why = await Refused("github", ForgeMethods.Info.Name, new ForgeInfoParams(work) { Remote = hostile }));
            Require(why.Length > 0, "The id is refused: " + hostile);
            Require(!made.Any(line => line.Contains("|gh", StringComparison.Ordinal) || line.StartsWith(outside + "|", StringComparison.Ordinal)), $"{hostile} starts nothing: " + string.Join(" ; ", made));
        }
        var off = await Refused("gitea", ForgeMethods.Info.Name, new ForgeInfoParams(work) { Remote = "libs/off:origin" });
        Require(off.Contains("The submodule libs/off is not checked out.", StringComparison.Ordinal), "A submodule that is not checked out says so: " + off);
        // A link in the submodule's place would lead the forge's program to another folder.
        Directory.Move(In("libs/widget"), Path.Combine(parent, "moved"));
        Directory.CreateSymbolicLink(In("libs/widget"), outside);
        Require((await Refused("gitea", ForgeMethods.Info.Name, new ForgeInfoParams(work) { Remote = "libs/widget:origin" })).Contains("cannot be used", StringComparison.Ordinal), "A symbolic link in a submodule's place is not followed.");
        Require(await Served("gitea") == "", "Nor is it listed: " + await Served("gitea"));
        Directory.Delete(In("libs/widget"));
        Directory.Move(Path.Combine(parent, "moved"), In("libs/widget"));
        Console.WriteLine("PASS submodule forges: ids that leave the project, name another folder or read as options are refused before anything runs");

        // Checked out, pointed elsewhere and removed while everything runs.
        before = Print();
        await Git(work, "submodule", "--quiet", "update", "--init", "libs/off");
        await Git(In("libs/off"), "remote", "set-url", "origin", "https://github.com/team/late.git");
        Require(!Equals(Print(), before), "Checking a submodule out is noticed.");
        Require((await Served("github")).Contains("libs/off:origin=team/late", StringComparison.Ordinal), "A submodule checked out later is served: " + await Served("github"));
        before = Print();
        await Git(In("libs/hub"), "remote", "set-url", "origin", "https://github.com/team/renamed.git");
        Require(!Equals(Print(), before), "A new address of a submodule's remote is noticed.");
        Require((await Served("github")).Contains("libs/hub:origin=team/renamed", StringComparison.Ordinal) && (await InfoAsync("github", "libs/hub:origin")).Repo == "team/renamed", "The new address counts at once.");
        before = Print();
        await Git(work, "rm", "-qf", "libs/off");
        Require(!Equals(Print(), before) && !(await Served("github")).Contains("libs/off", StringComparison.Ordinal), "A removed submodule is noticed and no longer served.");
        var gone = await Refused("github", ForgeMethods.List.Name, new ForgeListParams(work, ForgeMethods.Issues, "is:open") { Remote = "libs/off:origin" });
        Require(gone.Contains("The submodule libs/off is gone.", StringComparison.Ordinal), "A tab of a removed submodule learns why: " + gone);

        // What Git said about an unchanged submodule is not asked again; a changed one is.
        foreach (var config in Directory.EnumerateFiles(Path.Combine(work, ".git", "modules"), "config", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(config, DateTime.UtcNow.AddMinutes(-5));
        await Served("github");
        calls = await Calls(() => Served("github"));
        Require(calls.Count(line => line.EndsWith("remote -v", StringComparison.Ordinal)) == 1, "Asking again lists only the project's remotes: " + string.Join(" ; ", calls));
        await Git(In(Odd), "remote", "add", "extra", "https://github.com/team/extra.git");
        calls = await Calls(() => Served("github"));
        Require(calls.Where(line => line.EndsWith("remote -v", StringComparison.Ordinal)).Select(line => line.Split('|')[0]).Order(StringComparer.Ordinal).SequenceEqual([work, In(Odd)]), "Only the changed submodule is read again: " + string.Join(" ; ", calls));
        Console.WriteLine("PASS submodule forges: submodules checked out, removed or pointed elsewhere are noticed without a restart, and unchanged ones are not read again");
    }

    // The UI half.

    private static RepoHostForgeRemote Of(string path, RepoHostForgeRemote remote) => remote with { Submodule = path };
    private static Control Section(ForgePane pane) => ForgeChecks.Named(pane, "ForgeSubmodules")!;
    private static ToggleButton[] ChipsIn(Control part) => [.. part.GetLogicalDescendants().OfType<ToggleButton>().Where(chip => chip.Name?.StartsWith("ForgeChoice_", StringComparison.Ordinal) == true)];
    private static string[] Labels(Control part) => [.. ChipsIn(part).Select(Label)];
    private static Rect At(Visual control, Visual inside) => new(control.TranslatePoint(default, inside)!.Value, control.Bounds.Size);

    private static void PaneSubmodules()
    {
        var stage = new Stage("gitea", "github");
        stage.Say("github", Hub("origin")); stage.Say("gitea");
        var pane = stage.Open();
        var window = ForgeChecks.Show(pane, 300, 420);
        ForgeChecks.Pump(() => Line(pane) == "GitHub · Owner/app", "the project alone");
        Require(!Section(pane).IsVisible && Chips(pane).Length == 0, "A project without submodules shows no part for them.");

        // The branch's remote has the same name in a submodule; it still means the project's.
        stage.Branch = "origin";
        stage.Say("github", Of("libs/hub", Hub("origin", "team/hub")), Hub("origin")); stage.Say("gitea", Of("a/very/long/path/to/a/submodule/that/does/not/fit/widget", Lab("origin", "team/widget")));
        pane.Sync(force: true);
        ForgeChecks.Pump(() => ChipsIn(Section(pane)).Length == 2, "the submodules");
        ForgeChecks.Frame(window);
        var own = (Control)ForgeChecks.Named(pane, "ForgeChoices")!;
        Require(Labels(own).SequenceEqual(["GitHub"]) && Line(pane) == "GitHub · Owner/app" && ChipsIn(own)[0].IsChecked == true, "The project's repository is first and the default: " + Line(pane));
        Require(Labels(Section(pane)).SequenceEqual(["a/very/long/path/to/a/submodule/that/does/not/fit/widget", "libs/hub"]), "Submodules are named by their paths: " + string.Join(", ", Labels(Section(pane))));
        Require(At(own, pane).Bottom <= At(Section(pane), pane).Top && ForgeChecks.Words(Section(pane)).Contains("Submodules"), "They stand in a part of their own under the project's.");
        Require(ChipsIn(pane).All(chip => At(chip, pane) is { Left: >= 0, Right: <= 300, Height: < 30 }), "No choice leaves the pane at 300 px: " + string.Join(" ; ", ChipsIn(pane).Select(chip => At(chip, pane))));

        Click(ChipsIn(Section(pane))[1]);
        Require(stage.Saved == "github|libs/hub:origin" && Line(pane) == "GitHub · team/hub · libs/hub" && ForgeChecks.Named(pane, "Body_github_libs/hub:origin") is not null && ChipsIn(own)[0].IsChecked == false, "A click shows the submodule's repository and is remembered: " + stage.Saved + ", " + Line(pane));
        // As after a restart, with the submodule's forge first to answer.
        window.Close();
        pane = stage.Open();
        window = ForgeChecks.Show(pane, 300, 420);
        ForgeChecks.Pump(() => Line(pane) == "GitHub · team/hub · libs/hub", "the remembered submodule");
        // It is removed: back to the project's, and forward again when it returns.
        stage.Say("github", Hub("origin"));
        pane.Nudge();
        ForgeChecks.Pump(() => Line(pane) == "GitHub · Owner/app", "the fallback to the project's repository");
        stage.Say("github", Hub("origin"), Of("libs/hub", Hub("origin", "team/hub")), Of("libs/hub", Hub("upstream", "up/hub")), Of("libs/both", Hub("origin", "team/both")));
        stage.Say("gitea", Of("libs/both", Lab("origin", "team/both")));
        pane.Nudge();
        ForgeChecks.Pump(() => ChipsIn(Section(pane)).Length == 4, "four repositories of submodules");
        Require(Labels(Section(pane)).SequenceEqual(["libs/both · Gitea", "libs/both · GitHub", "libs/hub · GitHub · origin", "libs/hub · GitHub · upstream"]) && Line(pane) == "GitHub · team/hub · libs/hub",
            "A submodule with several repositories names the forge, and the remote where that repeats: " + string.Join(", ", Labels(Section(pane))));

        // A file change matters only at a listed submodule's folder.
        var asked = 0;
        stage.Answers["gitea"] = _ => { Interlocked.Increment(ref asked); return ValueTask.FromResult<IReadOnlyList<RepoHostForgeRemote>>([]); };
        pane.FilesChanged(["src/a.txt", "libs/hub/a.txt", "lib"]);
        Thread.Sleep(200); ForgeChecks.Frame(window);
        Require(asked == 0, "Edits ask no forge.");
        pane.FilesChanged(["libs"]);
        ForgeChecks.Pump(() => Volatile.Read(ref asked) == 1, "the question after a submodule's folder changed");
        window.Close();

        // A submodule's forge that answers first does not take the project's place.
        stage = new Stage("gitea", "github");
        var late = new TaskCompletionSource<IReadOnlyList<RepoHostForgeRemote>>(TaskCreationOptions.RunContinuationsAsynchronously);
        stage.Say("gitea", Of("libs/widget", Lab("origin", "team/widget"))); stage.Answers["github"] = _ => new(late.Task);
        pane = stage.Open();
        window = ForgeChecks.Show(pane, 300, 420);
        Thread.Sleep(600); ForgeChecks.Frame(window); ForgeChecks.Frame(window);
        Require(Line(pane) == "", "The pane waits for the project's own forge: " + Line(pane));
        late.SetResult([Hub("origin")]);
        ForgeChecks.Pump(() => Line(pane) == "GitHub · Owner/app" && ChipsIn(Section(pane)).Length == 1, "the project's repository");
        // Without one of its own, the project shows its submodule's.
        stage.Say("github");
        pane.Nudge();
        ForgeChecks.Pump(() => Line(pane) == "Gitea · team/widget · libs/widget" && ChipsIn(pane).Length == 0, "the only repository");
        window.Close();
        Console.WriteLine("PASS submodule forges, pane: the project first and by default, submodules apart and by path, a remembered one and its fallback, all inside 300 px");
    }

    private static RepoHostForgeRemote[] Many(int count) => [.. Enumerable.Range(1, count).Select(i => Of($"third_party/library-{i:00}", Hub("origin", $"team/library-{i:00}")))];

    private static void PaneManySubmodules()
    {
        var stage = new Stage("gitea", "github");
        stage.Say("github", [Hub("origin"), .. Many(120)]); stage.Say("gitea", Of("deep/" + new string('x', 200), Lab("origin", "team/widget")));
        var pane = stage.Open();
        var window = ForgeChecks.Show(pane, 300, 420);
        ForgeChecks.Pump(() => ForgeChecks.Named(pane, "ForgeSubmoduleMenu") is not null, "the menu of many submodules");
        ForgeChecks.Frame(window);
        Button Menu() => (Button)ForgeChecks.Named(pane, "ForgeSubmoduleMenu")!;
        Require(ChipsIn(Section(pane)).Length == 0 && Section(pane).Bounds.Height < 60 && At(Menu(), pane) is { Left: >= 0, Right: <= 300 }, "Many submodules are one line: " + Section(pane).Bounds);
        Require(ForgeChecks.Words(Menu()).Contains("Choose from 121…") && Line(pane) == "GitHub · Owner/app", "It says how many there are, and the project stays the default.");

        Control Open()
        {
            Menu().Flyout!.ShowAt(Menu());
            var content = (Control)((Flyout)Menu().Flyout!).Content!;
            ForgeChecks.Pump(() => content.IsAttachedToVisualTree(), "the menu to open");
            ForgeChecks.Frame(window);
            return content;
        }
        Button[] Options(Control menu) => [.. menu.GetLogicalDescendants().OfType<Button>().Where(option => option.Name == "ForgeSubmoduleOption")];
        var menu = Open();
        var search = (TextBox)ForgeChecks.Named(menu, "ForgeSubmoduleSearch")!;
        Require(Options(menu).Length == 100 && ForgeChecks.Words(menu).Any(word => word.StartsWith("21 more.", StringComparison.Ordinal)), "The list is bounded and says what it leaves out: " + Options(menu).Length);
        Require(menu.Bounds.Width <= 280 && Options(menu).All(option => option.Bounds.Width <= 264), "The list is as narrow as the pane: " + menu.Bounds);
        search.Text = "team/library-07"; ForgeChecks.Frame(window);
        Require(Options(menu) is [{ Tag: ForgeChoice { Submodule: "third_party/library-07" } }], "The search finds a repository by name.");
        search.Text = "nothing like it"; ForgeChecks.Frame(window);
        Require(Options(menu).Length == 0 && ForgeChecks.Words(menu).Contains("No submodule matches."), "A search without a match says so.");
        search.Text = "LIB 42"; ForgeChecks.Frame(window);
        search.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, Source = search });
        ForgeChecks.Pump(() => stage.Saved == "github|third_party/library-42:origin", "Enter to take the first match");
        ForgeChecks.Frame(window);
        Require(Line(pane) == "GitHub · team/library-42 · third_party/library-42" && ForgeChecks.Words(Menu()).Contains("third_party/library-42"), "The button names the chosen submodule: " + Line(pane));
        // The long path, chosen, still fits.
        menu = Open();
        Require(((TextBox)ForgeChecks.Named(menu, "ForgeSubmoduleSearch")!).Text is null or "", "The menu opens with an empty search.");
        Click(Options(menu)[0]);
        ForgeChecks.Frame(window);
        Require(stage.Saved.StartsWith("gitea|deep/xxx", StringComparison.Ordinal) && At(Menu(), pane).Right <= 300 && ForgeChecks.Named(pane, "ForgeRepository")!.Bounds.Right <= 300, "A long path is cut inside the pane.");
        window.Close();
        Console.WriteLine("PASS submodule forges, pane: many submodules are one menu with a search, by mouse and keyboard, inside 300 px");
    }

    /// <summary>Titles, document ids, links and the tab of a submodule that is gone, in the shared screens.</summary>
    private static void SubmoduleTabs()
    {
        // The text form: one spelling per submodule, and only plain relative paths.
        foreach (var path in new[] { "libs/foo", Odd, "a:b/c@d", "100%/x", "-x", "libs/\u202Eevil" })
            Require(RepoHostRemoteId.Parse(RepoHostRemoteId.Format(path, "up")) == new RepoHostRemoteId(path, "up") && ForgeSite.Parse("issue:3@" + RepoHostRemoteId.Format(path, "up")) == ("issue:3", RepoHostRemoteId.Format(path, "up")), "A path survives a document id: " + path);
        Require(RepoHostRemoteId.Parse("origin") == new RepoHostRemoteId("", "origin") && !new RepoHostRemoteId("libs/\u202Eevil", "x").ShownSubmodule.Contains('\u202E'), "A plain remote is the project's, and a path cannot turn the text around.");

        var context = DispatchProxy.Create<IPluginUIContext, ForgeFakeContext>();
        var fake = (ForgeFakeContext)(object)context;
        fake.WebHost = "github.com"; fake.Repo = "Owner/app"; fake.Separator = "/";
        fake.More = [new("origin", "team/hub", "github.com") { Submodule = "libs/hub" }, new("up", "up/hub", "github.com") { Submodule = "libs/hub" }];
        new GitHubUI().Activate(context);
        var forge = fake.RepoHost!.Forge!;
        IReadOnlyList<RepoHostForgeRemote>? remotes = null;
        var asking = Task.Run(async () => remotes = await forge.Remotes("w", default));
        ForgeChecks.Pump(() => asking.IsCompleted, "the remotes");
        Require(remotes!.Select(remote => remote.Id).SequenceEqual(["origin", "mirror", "libs/hub:origin", "libs/hub:up"]), "The forge's part tells the pane which submodule a remote is of.");

        var content = forge.Create("w", "libs/hub:origin");
        var window = ForgeChecks.Show(content, 300, 500);
        Click(content.GetLogicalDescendants().OfType<Button>().First(button => ForgeChecks.Words(button).Contains("Issues")));
        Require(fake.Opened.SequenceEqual(["github:issues@libs/hub:origin"]) && fake.Titles.SequenceEqual(["Issues (libs/hub)"]), "A tab opened for a submodule names it in its id and title: " + string.Join(", ", fake.Opened) + "; " + string.Join(", ", fake.Titles));
        Require(ForgeUI.Title(ForgeUI.Site(GitHubUI.Definition, "w", "libs/hub:up"), "Issues") == "Issues (libs/hub, up)" && ForgeUI.Title(ForgeUI.Site(GitHubUI.Definition, "w", ""), "Issues") == "Issues", "Another remote is named after the submodule; the project's tabs keep their titles.");
        Require(ForgeUI.Site(GitHubUI.Definition, "w", "").Key("w") != ForgeUI.Site(GitHubUI.Definition, "w", "libs/hub:origin").Key("w"), "Drafts of the two are kept apart.");
        window.Close();

        bool Open(string url)
        {
            var opening = Task.Run(async () => await fake.RepoHost!.OpenLink!("w", url));
            ForgeChecks.Pump(() => opening.IsCompleted, "the link " + url);
            return opening.GetAwaiter().GetResult();
        }
        Require(Open("https://github.com/team/hub/issues/3") && fake.Opened.Last() == "github:issue:3@libs/hub:origin", "A link into a submodule's repository opens in that repository's tab: " + fake.Opened.Last());
        Require(Open("https://github.com/Owner/app/issues/3") && fake.Opened.Last() == "github:issue:3", "The same number of the project stays the project's: " + fake.Opened.Last());

        // Restored after a restart from the id alone, every kind of tab asks for the submodule's remote.
        foreach (var id in new[] { "issues", "changes", "issue:3", "runs", "run:5", "releases" })
        {
            fake.Calls.Clear();
            var tab = fake.Documents!.Create(new PluginDocumentProps("w", id + "@libs/hub:origin", id));
            window = ForgeChecks.Show(tab, 900, 600);
            ForgeChecks.Pump(() => !fake.Calls.IsEmpty, "the request of " + id);
            var asked = fake.Calls.Select(call => call.Params.GetType().GetProperty("Remote")?.GetValue(call.Params) as string).Where(remote => remote is not null).ToArray();
            Require(asked.Length > 0 && asked.All(remote => remote == "libs/hub:origin"), id + " asks for the submodule only: " + string.Join(", ", asked));
            window.Close();
        }

        // The submodule goes away and comes back while a tab is open.
        const string Why = "The submodule libs/hub is gone. This workspace has no submodule there now.";
        foreach (var (id, shows) in new[] { ("issues", "Crash when saving"), ("issue:3", "Faster start"), ("runs", "Fix the build"), ("run:5", "Faster start"), ("releases", "Home") })
        {
            var tab = fake.Documents!.Create(new PluginDocumentProps("w", id + "@libs/hub:origin", id));
            bool Says(string words) => ForgeChecks.Words(tab).Any(word => word.Contains(words, StringComparison.Ordinal));
            // Leaving and entering the window is what a tab switch does; the tab then asks again.
            void Reopen() { window.Content = null; ForgeChecks.Frame(window); window.Content = tab; ForgeChecks.Frame(window); }
            window = ForgeChecks.Show(tab, 900, 600);
            ForgeChecks.Pump(() => Says(shows), id + " of the submodule");
            fake.Gone = Why;
            Reopen();
            ForgeChecks.Pump(() => Says(Why), "the reason in " + id);
            fake.Gone = null;
            Reopen();
            ForgeChecks.Pump(() => Says(shows) && !Says(Why), id + " after the submodule came back, although nothing in it changed");
            window.Close();
        }
        Console.WriteLine("PASS submodule forges, tabs: titles, ids, links and restored tabs name the submodule, never mix with the project's, and say when it is gone");
    }

    /// <summary>The pane with submodules, narrow and wide, light and dark, with the menu closed and open (RENDER paths).</summary>
    private static void SubmoduleRenders()
    {
        var application = Application.Current!;
        var (original, variant) = (Tereditor.Plugins.UI.Kit.Ui.Theme, application.RequestedThemeVariant);
        try
        {
            foreach (var theme in new[] { "light", "dark" })
            {
                Tereditor.Plugins.UI.Kit.Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                application.RequestedThemeVariant = theme == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
                foreach (var width in new[] { 300, 640 })
                    foreach (var scene in new[] { "submodules", "submodule-chosen", "submodules-many", "submodules-menu" })
                    {
                        var hub = DispatchProxy.Create<IPluginUIContext, ForgeFakeContext>();
                        var fake = (ForgeFakeContext)(object)hub;
                        fake.WebHost = "github.com"; fake.Repo = "Owner/app"; fake.Separator = "/";
                        new GitHubUI().Activate(hub);
                        var stage = new Stage("gitea");
                        stage.Registry.SetActive("github", true);
                        stage.Registry.AddRepoHostUi("github", fake.RepoHost! with { Forge = new((_, token) => stage.Answers["github"](token), fake.RepoHost.Forge!.Create) });
                        stage.Say("gitea", Lab("backup"), Of("libs/widget", Lab("origin", "team/widget")));
                        stage.Say("github", scene.StartsWith("submodules-", StringComparison.Ordinal) ? [Hub("origin"), .. Many(30)] : [Hub("origin"), Of("libs/hub", Hub("origin", "team/hub")), Of("third_party/a/rather/long/way/down/to/the/library", Hub("origin", "team/library"))]);
                        if (scene == "submodule-chosen") stage.Saved = "github|third_party/a/rather/long/way/down/to/the/library:origin";
                        if (scene == "submodules-menu") stage.Saved = "github|third_party/library-03:origin";
                        var pane = stage.Open();
                        var window = ForgeChecks.Show(pane, width, 480);
                        window.Background = Tereditor.Plugins.UI.Kit.Ui.Sidebar;
                        ForgeChecks.Pump(() => Line(pane).Length > 0 && ForgeChecks.Named(pane, "ForgePaneContent") is not null, "the pane to render");
                        TopLevel shown = window;
                        if (scene == "submodules-menu")
                        {
                            var button = (Button)ForgeChecks.Named(pane, "ForgeSubmoduleMenu")!;
                            button.Flyout!.ShowAt(button);
                            var content = (Control)((Flyout)button.Flyout!).Content!;
                            ForgeChecks.Pump(() => content.IsAttachedToVisualTree(), "the menu to open");
                            shown = TopLevel.GetTopLevel(content)!;
                        }
                        ForgeChecks.Frame(window);
                        using var frame = shown.CaptureRenderedFrame() ?? throw new InvalidOperationException("The window did not render.");
                        var path = CheckRoot.Artifact("two-forges", $"{scene}-{width}-{theme}.png");
                        frame.Save(path, PngBitmapEncoderOptions.Default);
                        Console.WriteLine("RENDER " + path);
                        window.Close();
                    }
            }
        }
        finally { Tereditor.Plugins.UI.Kit.Ui.Apply(original); application.RequestedThemeVariant = variant; }
    }
}