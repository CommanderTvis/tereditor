using System.Reflection;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Styling;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Forge;
using Tereditor.Plugins.Gitea;
using Tereditor.Plugins.Gitea.Host;
using Tereditor.Plugins.GitHub;
using Tereditor.Plugins.GitHub.UI;
using Tereditor.UI.Panels;

namespace Tereditor.Checks;

/// <summary>
/// One repository on two forges. The host half runs the real GitHub and Gitea plugins over real git repositories with fake <c>gh</c> and
/// <c>tea</c> programs: two remotes, one remote with two URLs, a pushurl on the other forge, a branch that tracks the second, a forge that
/// fails, a sign-in and a remote that arrive later. The UI half drives the Forge pane with canned forges. Nothing reaches a network.
/// </summary>
internal static partial class TwoForgesChecks
{
    private const string Backup = "ssh://git@git.example.org:10022/owner/app-old-name.git";
    private const string Login = """[{"name":"mine","url":"https://git.example.org","ssh_host":"git.example.org","user":"owner","default":"true"}]""";

    private const string GhShim = """
        #!/bin/bash
        echo "$@" >> "$SHIM_DIR/gh.log"
        echo "$PWD|gh $*" | tr '\n' ' ' >> "$SHIM_DIR/calls"; echo >> "$SHIM_DIR/calls"
        case "$1 $2" in
          "repo view")
            slug=o/r; [ "$3" = --json ] || slug=$3
            echo '{"owner":{"login":"'"${slug%%/*}"'"},"name":"'"${slug#*/}"'","url":"https://github.com/'"$slug"'","hasDiscussionsEnabled":false,"hasIssuesEnabled":true,"isArchived":false,"viewerPermission":"WRITE"}' ;;
          "pr list") echo '[]' ;;
          "auth status") exit 0 ;;
          *) exit 1 ;;
        esac
        """;

    // tea's logins come from a file; "fail" makes it fail with an address that holds a password, and api calls answer 404.
    private const string TeaShim = """
        #!/bin/bash
        echo "$@" >> "$SHIM_DIR/tea.log"
        echo "$PWD|tea $*" >> "$SHIM_DIR/calls"
        case "$1 $2" in
          "login list")
            [ -f "$SHIM_DIR/tea.fail" ] && { echo "could not reach https://owner:hunter2@git.example.org" >&2; exit 1; }
            cat "$SHIM_DIR/logins.json" ;;
          *) echo '{"message":"not found"}'; printf 'HTTP/1.1 404 Not Found\nContent-Type: application/json\n' >&2 ;;
        esac
        """;

    // Real git, with the folder and arguments of every call written down first.
    private const string GitShim = """
        #!/bin/bash
        echo "$PWD|git $*" >> "$SHIM_DIR/calls"
        PATH="${PATH#"$SHIM_DIR:"}" exec git "$@"
        """;

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task<string> Git(string cwd, params string[] args)
    {
        var result = await ChildProcess.RunAsync("git", cwd, args, TimeSpan.FromSeconds(30), CancellationToken.None);
        if (result.ExitCode != 0) throw new IOException("git " + string.Join(' ', args) + ": " + result.Error);
        return result.Output.Trim();
    }

    /// <summary>The host half; it changes PATH and git's configuration for its own run.</summary>
    internal static async Task RunHost(string root)
    {
        await Choices(Path.Combine(root, "two-forges-state"));
        if (OperatingSystem.IsWindows()) return;
        await Shimmed(Path.Combine(root, "two-forges"), Plugins);
        await Shimmed(Path.Combine(root, "submodule-forges"), Submodules);
    }

    /// <summary>The choice of a project is host state: stored, kept across a restart, cleared, and never taken from a hostile value.</summary>
    private static async Task Choices(string directory)
    {
        var project = Path.Combine(directory, "project");
        Directory.CreateDirectory(project);
        var store = new HostStateStore(Path.Combine(directory, "state"));
        await store.ChangeAsync([HostStateChange.OpenProject(project), HostStateChange.ForgeChoice(project, "gitea|backup")]);
        var again = new HostStateStore(Path.Combine(directory, "state"));
        Require(again.Current.ForgeChoices.GetValueOrDefault(project) == "gitea|backup", "The chosen repository survives a restart of the host.");
        foreach (var bad in new[] { "gitea|--upload-pack=x", "gitea|a b", "|origin", "gitea", "gitea|", "gitea|../other:origin", "gitea|/etc:origin", "gitea|libs//foo:origin", "gitea|libs/./foo:origin", "gitea|libs%2Ffoo:origin",
            "gitea|libs/foo:", "gitea|libs/foo:--upload-pack=x", "gitea|:origin", "gitea|libs/a b:origin", "gitea|libs/%00:origin", "gitea|" + new string('a', 1000) + ":origin" })
        {
            var refused = false;
            try { await again.ChangeAsync([HostStateChange.ForgeChoice(project, bad)]); } catch (ArgumentException) { refused = true; }
            Require(refused, "A choice that names no plugin and remote is refused: " + bad);
        }
        await again.ChangeAsync([HostStateChange.ForgeChoice(project, "github|libs/sp%C3%A4%20ce:origin")]);
        Require(new HostStateStore(Path.Combine(directory, "state")).Current.ForgeChoices.GetValueOrDefault(project) == "github|libs/sp%C3%A4%20ce:origin", "The repository of a submodule is remembered the same way.");
        await again.ChangeAsync([HostStateChange.ForgeChoice(project, "")]);
        Require(!again.Current.ForgeChoices.ContainsKey(project), "An empty choice forgets the project's.");
        Console.WriteLine("PASS two forges: the chosen repository is kept per project in the host state across a restart");
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static async Task Shimmed(string parent, Func<string, string, string, Task> run)
    {
        var shim = Path.Combine(parent, "shim");
        Directory.CreateDirectory(shim);
        foreach (var (name, text) in new[] { ("gh", GhShim), ("tea", TeaShim), ("git", GitShim) })
        {
            var path = Path.Combine(shim, name);
            await File.WriteAllTextAsync(path, text.Replace("\n        ", "\n").TrimStart());
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var config = Path.Combine(parent, "gitconfig");
        await File.WriteAllTextAsync(config, "[user]\n\tname = T\n\temail = t@example.com\n[commit]\n\tgpgsign = false\n[protocol \"file\"]\n\tallow = always\n[http]\n\tproxy = http://127.0.0.1:1\n");
        var saved = new[] { "PATH", "GIT_CONFIG_GLOBAL", "GIT_CONFIG_NOSYSTEM", "SHIM_DIR", "TEREDITOR_GH_OFFLINE", "GIT_SSH_COMMAND" }.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        var teaHome = Path.Combine(parent, "tea-config");
        try
        {
            Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", config);
            Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
            Environment.SetEnvironmentVariable("SHIM_DIR", shim);
            Environment.SetEnvironmentVariable("TEREDITOR_GH_OFFLINE", null);
            Environment.SetEnvironmentVariable("GIT_SSH_COMMAND", "false");
            Environment.SetEnvironmentVariable("PATH", shim + ":" + saved["PATH"]);
            Tea.OfflineOverride = false;
            TeaConfig.FoldersOverride = [teaHome];
            await run(parent, shim, teaHome);
        }
        finally
        {
            Tea.OfflineOverride = null;
            TeaConfig.FoldersOverride = null;
            foreach (var (name, value) in saved) Environment.SetEnvironmentVariable(name, value);
        }
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static async Task Plugins(string parent, string shim, string teaHome)
    {
        // origin is GitHub's; backup is the same project under another name on a Forgejo server. Pushes land in local bare repositories.
        var work = await PullRequestChecks.MakeRepo(parent, "app", github: true);
        var hub = Path.Combine(parent, "app.git");
        var forgejo = Path.Combine(parent, "backup.git");
        await Git(parent, "init", "--bare", "-b", "main", forgejo);
        await Git(work, "push", forgejo, "main");
        await Git(work, "config", "url." + forgejo + ".pushInsteadOf", Backup);
        await File.WriteAllTextAsync(Path.Combine(shim, "logins.json"), "[]");

        var state = new HostStateStore(Path.Combine(parent, "state"));
        await state.ChangeAsync([HostStateChange.OpenProject(work)]);
        await using var runtime = new PluginRuntime(new()
        {
            StateDirectory = Path.Combine(parent, "state"),
            State = state,
            Builtins = [.. BuiltinPlugins.All.Where(plugin => plugin.Manifest.Id is "github" or "gitea")],
            Log = (_, _, _) => { }
        });
        var changed = 0;
        using var listening = runtime.SubscribeLocal(GiteaContract.Id, ForgeMethods.RemotesChanged.Name, _ => Interlocked.Increment(ref changed));
        await runtime.Start();
        await runtime.Schedule();

        async Task<string> Served(string plugin)
        {
            var answer = PluginJson.Convert<ForgeRemotes>(await runtime.CallAsync(new(plugin, ForgeMethods.Remotes.Name, new ForgeRemotesParams(work), "client")));
            return string.Join(' ', answer.Remotes.Select(remote => remote.Name + "=" + remote.Repo + (remote.PushOnly ? "!" : "")));
        }
        async Task Expect(string hubs, string teas, string what)
        {
            var (atHub, atTea) = (await Served("github"), await Served("gitea"));
            Require(atHub == hubs && atTea == teas, $"{what}: github [{atHub}], gitea [{atTea}]; expected [{hubs}], [{teas}].");
        }

        await Expect("origin=o/r", "", "One GitHub remote");

        // The remote and the sign-in arrive while everything runs: git's own notification covers the first, tea's file the second.
        var (gitDirectory, common) = GitMetadata.Find(work);
        var before = GitMetadata.Fingerprint(gitDirectory!, common!);
        await Git(work, "remote", "add", "backup", Backup);
        Require(GitMetadata.Fingerprint(gitDirectory!, common!) != before && GitMetadata.Targets(gitDirectory!, common!).Any(target => target.Relevant(Path.Combine(common!, "config"))),
            "Adding a remote is a change of the repository, so the window hears of it.");
        await Expect("origin=o/r", "", "A remote on a server without a sign-in is nobody's, and that is no error");
        await File.WriteAllTextAsync(Path.Combine(shim, "logins.json"), Login);
        Directory.CreateDirectory(teaHome);
        await Served("gitea");
        await File.WriteAllTextAsync(Path.Combine(teaHome, "config.yml"), "logins: []\n");
        for (var i = 0; i < 400 && Volatile.Read(ref changed) == 0; i++) await Task.Delay(25);
        Require(Volatile.Read(ref changed) > 0, "A new tea login is noticed without a restart and told to the window.");
        await Expect("origin=o/r", "backup=owner/app-old-name", "Two remotes on two forges");
        Console.WriteLine("PASS two forges: a remote and a tea login added later are noticed; each forge serves its own remote, ssh with a port included");

        await Status(work, hub, forgejo, runtime);

        // One remote, two addresses: a second URL, then a pushurl on the other forge. The local stand-ins go first: git pushes only to rewritten
        // addresses when one of a remote's URLs has a pushInsteadOf.
        await Git(work, "config", "--unset", "url." + hub + ".pushInsteadOf");
        await Git(work, "config", "--unset", "url." + forgejo + ".pushInsteadOf");
        await Git(work, "remote", "remove", "backup");
        await Git(work, "remote", "set-url", "--add", "origin", Backup);
        await Expect("origin=o/r", "origin=owner/app-old-name!", "One remote with a URL on each forge");
        await Git(work, "remote", "set-url", "--delete", "origin", "^" + System.Text.RegularExpressions.Regex.Escape(Backup) + "$");
        await Git(work, "remote", "set-url", "--push", "origin", Backup);
        await Expect("origin=o/r", "origin=owner/app-old-name!", "A push address on the other forge");
        await Git(work, "config", "--unset", "remote.origin.pushurl");
        // insteadOf decides what git really uses.
        await Git(work, "config", "url." + "ssh://git@git.example.org:10022/.insteadOf", "mine:");
        await Git(work, "remote", "add", "short", "mine:owner/app-old-name.git");
        await Expect("origin=o/r", "short=owner/app-old-name", "An address rewritten by insteadOf");
        await Git(work, "remote", "remove", "short");
        Console.WriteLine("PASS two forges: a remote with two URLs or a push address elsewhere belongs to both forges, and insteadOf is followed");

        // A forge that cannot answer says so; the other is not touched, and no password reaches the text.
        await Git(work, "remote", "add", "backup", "https://owner:hunter2@git.example.org/owner/app-old-name.git");
        await File.WriteAllTextAsync(Path.Combine(shim, "logins.json"), "[]");
        await File.WriteAllTextAsync(Path.Combine(teaHome, "config.yml"), "logins: []\n\n");
        for (var i = 0; i < 400 && (await Served("gitea")).Length > 0; i++) await Task.Delay(25);
        await File.WriteAllTextAsync(Path.Combine(shim, "tea.fail"), "");
        await File.WriteAllTextAsync(Path.Combine(teaHome, "config.yml"), "logins: []\n\n\n");
        var problem = "";
        for (var i = 0; i < 400 && problem.Length == 0; i++)
        {
            try { await Served("gitea"); await Task.Delay(25); }
            catch (Exception error) when (error is not InvalidOperationException { Message: "" }) { problem = error.Message; }
        }
        Require(problem.Contains("could not reach", StringComparison.Ordinal) && !problem.Contains("hunter2", StringComparison.Ordinal), "tea's failure is told, without the password in the address: " + problem);
        Require(await Served("github") == "origin=o/r", "GitHub still answers while tea fails.");
        // Retry works at once after the cause is gone: a failure is not kept as an answer for a minute.
        File.Delete(Path.Combine(shim, "tea.fail"));
        await File.WriteAllTextAsync(Path.Combine(shim, "logins.json"), Login);
        await Task.Delay(TimeSpan.FromSeconds(2.2));
        Require(await Served("gitea") == "backup=owner/app-old-name", "Asking again after a failure reads tea's logins again.");
        Console.WriteLine("PASS two forges: a failing tea is named with its reason and no password, GitHub is untouched, and asking again recovers");
    }

    /// <summary>The branch belongs to the remote it tracks: facts, pushes and pull requests use that one and never the other.</summary>
    private static async Task Status(string work, string hub, string forgejo, PluginRuntime runtime)
    {
        IProjectServices host = new Tereditor.Host.Client.LocalProjectAdapter(new ProjectServices(work, repoHosts: runtime.RepoHostFor));
        await host.OpenProjectAsync(work);
        var status = await host.GetBranchStatusAsync(false);
        Require(status is { HasOrigin: true, Remote: "origin", Provider: "github", Published: false }, "A branch that tracks nothing belongs to origin: " + status);
        await Git(work, "config", "branch.feature.remote", "backup");
        await Git(work, "config", "branch.feature.merge", "refs/heads/feature");
        status = await host.GetBranchStatusAsync(false);
        Require(status is { Remote: "backup", Provider: "gitea", Published: false }, "A branch that tracks backup belongs to backup and its forge: " + status);
        var refused = "";
        try { await host.ApplyBranchActionAsync(new("push", "feature", status!.Head) { Remote = "origin" }); } catch (InvalidOperationException error) { refused = error.Message; }
        Require(refused.Contains("backup", StringComparison.Ordinal), "A push shown for origin does not go to backup: " + refused);
        var pushed = await host.ApplyBranchActionAsync(new("push", "feature", status!.Head) { Remote = "backup" });
        Require(pushed is { Outcome: "done" } && pushed.Message.Contains("backup", StringComparison.Ordinal), "Publish goes to backup and says so: " + pushed);
        Require(await Git(forgejo, "rev-parse", "refs/heads/feature") == status.Head && (await Git(hub, "branch", "--list", "feature")).Length == 0, "Only the branch's own forge receives the push.");
        status = await host.GetBranchStatusAsync(false);
        Require(status is { Remote: "backup", Published: true, Ahead: 0, Behind: 0 }, "The branch is in sync with backup: " + status);
        await Git(work, "commit", "--allow-empty", "-m", "More");
        Require(await host.GetBranchStatusAsync(false) is { Remote: "backup", Ahead: 1 }, "Ahead counts against backup.");
        // The remote leaves: the branch falls back to origin instead of to nothing.
        await Git(work, "config", "branch.feature.remote", "gone");
        Require(await host.GetBranchStatusAsync(false) is { Remote: "origin", Provider: "github" }, "A branch whose remote is gone belongs to origin again.");
        await Git(work, "config", "--unset", "branch.feature.remote");
        await Git(work, "config", "--unset", "branch.feature.merge");
        Console.WriteLine("PASS two forges: status, Publish and Push follow the remote the branch tracks and never reach the other forge");
    }

    // The UI half.

    private sealed class Stage
    {
        public readonly Tereditor.UI.Plugins.PluginRegistry Registry = new();
        public readonly Dictionary<string, Func<CancellationToken, ValueTask<IReadOnlyList<RepoHostForgeRemote>>>> Answers = [];
        public string Workspace = "/one", Saved = "", Branch = "";
        public ForgePane? Pane;

        public Stage(params string[] plugins)
        {
            foreach (var plugin in plugins)
            {
                Registry.SetActive(plugin, true);
                Registry.AddRepoHostUi(plugin, new(_ => new Border()) { Forge = new((_, token) => Answers[plugin](token), (_, remote) => new TextBlock { Name = "Body_" + plugin + "_" + remote, Text = plugin + " " + remote }) });
            }
        }

        public void Say(string plugin, params RepoHostForgeRemote[] remotes) => Answers[plugin] = _ => ValueTask.FromResult<IReadOnlyList<RepoHostForgeRemote>>(remotes);
        public void Fail(string plugin, string why) => Answers[plugin] = _ => throw new IOException(why);
        public ForgePane Open() => Pane = new(Registry, () => Workspace, (_, create) => create(), new(() => Saved, choice => { Saved = choice; Pane!.Refresh(); }, () => Branch));
    }

    private static RepoHostForgeRemote Hub(string name, string repo = "Owner/app") => new(name, repo) { Forge = "GitHub", Host = "https://github.com" };
    private static RepoHostForgeRemote Lab(string name, string repo = "owner/app-old-name") => new(name, repo) { Forge = "Gitea", Host = "https://git.example.org" };

    private static string Line(ForgePane pane) => ForgeChecks.Named(pane, "ForgeRepository") is TextBlock { IsVisible: true, Text: { } text } ? text : "";
    private static ToggleButton[] Chips(ForgePane pane) => [.. pane.GetLogicalDescendants().OfType<ToggleButton>().Where(chip => chip.Name?.StartsWith("ForgeChoice_", StringComparison.Ordinal) == true)];
    private static string Label(ToggleButton chip) => ((TextBlock)chip.Content!).Text ?? "";
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    /// <summary>The pane with two forges; needs the headless application and runs on its thread.</summary>
    internal static void RunUi()
    {
        var quiet = ForgePane.Quiet;
        ForgePane.Quiet = TimeSpan.Zero;
        try
        {
            PaneChoices();
            PaneTroubles();
            PaneChanges();
            PaneSubmodules();
            PaneManySubmodules();
            SubmoduleTabs();
            Review();
            Links();
            Renders();
            SubmoduleRenders();
        }
        finally { ForgePane.Quiet = quiet; }
    }

    private static void PaneChoices()
    {
        var stage = new Stage("gitea", "github");
        stage.Say("github", Hub("origin")); stage.Say("gitea");
        var pane = stage.Open();
        var window = ForgeChecks.Show(pane, 300, 420);
        ForgeChecks.Pump(() => Line(pane) == "GitHub · Owner/app", "the repository line with one remote");
        Require(Chips(pane).Length == 0 && ForgeChecks.Named(pane, "ForgeNotes") is { IsVisible: false }, "One repository needs no choices and no notes.");

        // Two forges, and two more remotes for repositories already listed.
        stage.Say("github", Hub("origin"), Hub("fork-of-origin", "owner/APP")); stage.Say("gitea", Lab("backup"));
        pane.Sync(force: true);
        ForgeChecks.Pump(() => Chips(pane).Length == 2, "the choices of both forges");
        Require(Chips(pane).Select(Label).SequenceEqual(["GitHub", "Gitea"]), "Two forges are told apart by name, origin's first, and remotes of one repository are one choice: " + string.Join(", ", Chips(pane).Select(Label)));
        Require(Chips(pane)[0].IsChecked == true && Line(pane) == "GitHub · Owner/app", "Without a choice origin's repository shows.");
        Require(ToolTip.GetTip(Chips(pane)[0]) is string tip && tip.Contains("origin, fork-of-origin", StringComparison.Ordinal) && tip.Contains("on github.com", StringComparison.Ordinal), "The tooltip names the remotes and the server.");

        // The branch's remote decides while nobody chose.
        stage.Branch = "backup"; pane.Refresh();
        Require(Line(pane) == "Gitea · owner/app-old-name" && Chips(pane)[1].IsChecked == true && ForgeChecks.Named(pane, "Body_gitea_backup") is not null, "The remote the branch tracks is the default: " + Line(pane));

        // A choice wins over the branch and is handed to the host.
        Click(Chips(pane)[0]);
        Require(stage.Saved == "github|origin" && Line(pane) == "GitHub · Owner/app" && ForgeChecks.Named(pane, "Body_github_origin") is not null, "A click is remembered through the host and shows its repository: " + stage.Saved);
        // A new pane, as after a restart, shows the remembered repository, also under another remote's name of it.
        window.Close();
        stage.Saved = "github|fork-of-origin";
        pane = stage.Open();
        window = ForgeChecks.Show(pane, 300, 420);
        ForgeChecks.Pump(() => Line(pane) == "GitHub · Owner/app", "the remembered repository");
        // Its remote goes away: back to the default, without an error.
        stage.Saved = "gitea|renamed"; pane.Refresh();
        Require(Line(pane) == "Gitea · owner/app-old-name", "A remembered remote that is gone falls back to the branch's.");
        stage.Branch = ""; pane.Refresh();
        Require(Line(pane) == "GitHub · Owner/app", "Then to origin.");

        // Two repositories on one forge need the remote's name.
        stage.Say("github", Hub("origin"), Hub("upstream", "team/app"));
        pane.Sync(force: true);
        ForgeChecks.Pump(() => Chips(pane).Length == 3, "three choices");
        Require(Chips(pane).Select(Label).SequenceEqual(["GitHub · origin", "Gitea", "GitHub · upstream"]), "Only a forge that repeats adds the remote's name: " + string.Join(", ", Chips(pane).Select(Label)));

        // One plugin off: the other is untouched.
        stage.Registry.SetActive("github", false);
        pane.Prune(); pane.Sync();
        ForgeChecks.Pump(() => Line(pane) == "Gitea · owner/app-old-name" && Chips(pane).Length == 0, "the remaining forge");
        window.Close();
        Console.WriteLine("PASS two forges, pane: the repository line, choices named by forge, one choice per repository, the branch's remote as default, a remembered choice and its fallback");
    }

    private static void PaneTroubles()
    {
        var stage = new Stage("gitea", "github");
        stage.Say("github", Hub("origin")); stage.Fail("gitea", "tea could not list its logins.");
        var pane = stage.Open();
        var window = ForgeChecks.Show(pane, 300, 420);
        ForgeChecks.Pump(() => ForgeChecks.Named(pane, "ForgeProblem_gitea") is TextBlock, "the line of the forge that failed");
        Require(Line(pane) == "GitHub · Owner/app" && ForgeChecks.Named(pane, "Body_github_origin") is not null, "The working forge shows beside the failure.");
        Require(((TextBlock)ForgeChecks.Named(pane, "ForgeProblem_gitea")!).Text!.EndsWith(": tea could not list its logins.", StringComparison.Ordinal), "The line gives the reason.");
        stage.Say("gitea", Lab("backup"));
        Click((Button)ForgeChecks.Named(pane, "ForgeRetry")!);
        ForgeChecks.Pump(() => Chips(pane).Length == 2 && ForgeChecks.Named(pane, "ForgeProblem_gitea") is null, "both forges after Retry");
        // A forge that fails later keeps its repository, with the reason under it.
        stage.Fail("gitea", "the server is gone");
        pane.Nudge();
        ForgeChecks.Pump(() => ForgeChecks.Named(pane, "ForgeProblem_gitea") is TextBlock, "the later failure");
        Require(Chips(pane).Length == 2, "A failure does not take away what the forge said before.");
        window.Close();

        // One that is late holds nobody up, and says so when time runs out.
        var deadline = ForgePane.Deadline;
        var late = new TaskCompletionSource<IReadOnlyList<RepoHostForgeRemote>>(TaskCreationOptions.RunContinuationsAsynchronously);
        stage = new Stage("gitea", "github");
        stage.Say("github", Hub("origin")); stage.Answers["gitea"] = _ => new(late.Task);
        pane = stage.Open();
        window = ForgeChecks.Show(pane, 300, 420);
        ForgeChecks.Pump(() => Line(pane) == "GitHub · Owner/app", "the forge that answered in time");
        Require(ForgeChecks.Named(pane, "ForgeWaiting_gitea") is TextBlock { Text: { } waiting } && waiting.StartsWith("Still asking", StringComparison.Ordinal), "The pane names the forge it still waits for.");
        late.SetResult([Lab("backup")]);
        ForgeChecks.Pump(() => Chips(pane).Length == 2 && ForgeChecks.Named(pane, "ForgeWaiting_gitea") is null, "the late forge");
        window.Close();
        try
        {
            ForgePane.Deadline = TimeSpan.FromMilliseconds(700);
            stage = new Stage("gitea", "github");
            stage.Say("github", Hub("origin")); stage.Answers["gitea"] = _ => new(new TaskCompletionSource<IReadOnlyList<RepoHostForgeRemote>>().Task);
            pane = stage.Open();
            window = ForgeChecks.Show(pane, 300, 420);
            ForgeChecks.Pump(() => ForgeChecks.Named(pane, "ForgeProblem_gitea") is TextBlock { Text: { } text } && text.EndsWith("did not answer in time.", StringComparison.Ordinal), "the line of the forge that never answered");
            Require(Line(pane) == "GitHub · Owner/app", "The forge that answered stays.");
            window.Close();
        }
        finally { ForgePane.Deadline = deadline; }
        Console.WriteLine("PASS two forges, pane: a forge that fails or is late gets its own line with the reason and Retry beside the working one");
    }

    private static void PaneChanges()
    {
        var stage = new Stage("gitea", "github");
        stage.Say("github", Hub("origin")); stage.Say("gitea");
        var pane = stage.Open();
        var window = ForgeChecks.Show(pane, 300, 420);
        ForgeChecks.Pump(() => Line(pane).Length > 0, "the first repository");
        var body = ForgeChecks.Named(pane, "Body_github_origin");
        var asked = 0;
        stage.Answers["gitea"] = _ => { Interlocked.Increment(ref asked); return ValueTask.FromResult<IReadOnlyList<RepoHostForgeRemote>>([]); };
        var line = ForgeChecks.Named(pane, "ForgeRepository");
        pane.Nudge(); pane.Nudge(); pane.Nudge();
        ForgeChecks.Pump(() => Volatile.Read(ref asked) > 0, "the question after a change");
        Thread.Sleep(150); ForgeChecks.Frame(window);
        Require(asked == 1 && ReferenceEquals(body, ForgeChecks.Named(pane, "Body_github_origin")) && ReferenceEquals(line, ForgeChecks.Named(pane, "ForgeRepository")), $"A burst of changes asks once and an equal answer replaces nothing ({asked}).");
        stage.Say("gitea", Lab("backup"));
        pane.Nudge();
        ForgeChecks.Pump(() => Chips(pane).Length == 2, "the remote added while the pane is open");
        Require(ReferenceEquals(body, ForgeChecks.Named(pane, "Body_github_origin")), "The shown forge keeps its content when another appears.");
        stage.Say("gitea", Lab("moved", "owner/new-name"));
        pane.Nudge();
        ForgeChecks.Pump(() => Chips(pane).Any(chip => chip.Name == "ForgeChoice_gitea_moved"), "the renamed remote");
        stage.Say("gitea");
        pane.Nudge();
        ForgeChecks.Pump(() => Chips(pane).Length == 0, "the removed remote");
        window.Close();
        Console.WriteLine("PASS two forges, pane: remotes added, renamed and removed while it is open show without a restart, and an equal answer changes nothing");
    }

    /// <summary>A window for the Review section: only the branch status matters.</summary>
    public class FakeSurface : DispatchProxy
    {
        internal RepoBranchStatus? Status;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name == "get_Status" ? Status
            : method is { ReturnType.IsValueType: true } && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
    }

    private static void Review()
    {
        var surface = DispatchProxy.Create<IRepoHostSurface, FakeSurface>();
        ((FakeSurface)(object)surface).Status = new("feature", "abc", "github", true, false, 1, 2, new(7, "Title", "https://github.com/o/r/pull/7", "open", false, "passing", "none", "clean", ["squash"], true, 1, 2)) { Remote = "backup" };
        var context = DispatchProxy.Create<IPluginUIContext, ForgeFakeContext>();
        new GitHubUI().Activate(context);
        var section = ((ForgeFakeContext)(object)context).RepoHost!.ReviewSection(surface);
        var window = ForgeChecks.Show(section, 500, 300);
        var words = ForgeChecks.Words(section);
        Require(words.Contains("git pull --rebase backup feature") && !words.Any(word => word.Contains("origin", StringComparison.Ordinal)), "The Review section names the branch's remote: " + string.Join(" | ", words));
        window.Close();
        Console.WriteLine("PASS two forges, Review section: the notice and the command name the branch's remote, not origin");
    }

    private static void Links()
    {
        // Two forges with a tab for the same remote name, and a link that belongs to only one of them.
        var hub = Fake(new GitHubUI(), "github.com", "Owner/app");
        var lab = Fake(new Tereditor.ForgeFixture.UI.TanukiUI(), Tereditor.ForgeFixture.UI.TanukiUI.WebHost, "group/app");
        var registry = new Tereditor.UI.Plugins.PluginRegistry();
        foreach (var (id, fake) in new[] { ("github", hub), ("tanuki", lab) }) { registry.SetActive(id, true); registry.AddRepoHostUi(id, fake.RepoHost!); }
        bool Open(string url)
        {
            var opening = Task.Run(async () => await registry.OpenRepoHostLinkAsync("w", url));
            ForgeChecks.Pump(() => opening.IsCompleted, "the link " + url);
            return opening.GetAwaiter().GetResult();
        }
        Require(Open($"https://{lab.WebHost}/group/app/-/issues/3") && lab.Opened.Count == 1 && hub.Opened.IsEmpty, "A link of the second forge opens there, although another forge comes first.");
        Require(Open("https://github.com/Owner/app/issues/3") && hub.Opened.Count == 1 && lab.Opened.Count == 1, "A link of the first forge opens there.");
        Require(!Open("https://github.com/someone/else/issues/3") && hub.Opened.Count == 1, "The same number in a repository that is not this workspace's is not opened as if it were.");
        Require(!Open("https://elsewhere.example/Owner/app/issues/3") && hub.Opened.Count == 1 && lab.Opened.Count == 1, "A link on an unknown host is nobody's.");
        Console.WriteLine("PASS two forges, links: each opens in the forge of its own host and repository, never in the other");

        static ForgeFakeContext Fake(PluginUIModule module, string host, string repo)
        {
            var context = DispatchProxy.Create<IPluginUIContext, ForgeFakeContext>();
            var fake = (ForgeFakeContext)(object)context;
            fake.WebHost = host; fake.Repo = repo;
            module.Activate(context);
            return fake;
        }
    }

    /// <summary>The pane narrow and wide, light and dark: two forges, one of them failing, and one repository alone (RENDER paths).</summary>
    private static void Renders()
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
                    foreach (var scene in new[] { "one", "two", "many", "failing" })
                    {
                        var hub = DispatchProxy.Create<IPluginUIContext, ForgeFakeContext>();
                        var fake = (ForgeFakeContext)(object)hub;
                        fake.WebHost = "github.com"; fake.Repo = "Owner/app"; fake.Separator = "/";
                        new GitHubUI().Activate(hub);
                        var stage = new Stage("gitea");
                        stage.Registry.SetActive("github", true);
                        stage.Registry.AddRepoHostUi("github", new(_ => new Border())
                        {
                            Forge = new((_, _) => ValueTask.FromResult<IReadOnlyList<RepoHostForgeRemote>>(scene == "many" ? [Hub("origin"), Hub("upstream", "a-team-with-a-long-name/an-app-with-a-long-name")] : [Hub("origin")]), fake.RepoHost!.Forge!.Create)
                        });
                        if (scene == "failing") stage.Fail("gitea", "tea could not list its logins. Run tea login list in a terminal to see why.");
                        else stage.Say("gitea", scene == "one" ? [] : [Lab("backup")]);
                        var pane = stage.Open();
                        var window = ForgeChecks.Show(pane, width, 420);
                        window.Background = Tereditor.Plugins.UI.Kit.Ui.Sidebar;
                        ForgeChecks.Pump(() => Line(pane).Length > 0 && ForgeChecks.Named(pane, "ForgePaneContent") is not null, "the pane to render");
                        ForgeChecks.Frame(window);
                        foreach (var chip in Chips(pane)) Require(chip.Bounds.Right <= width && chip.Bounds.Height < 30, $"A choice stays inside {width} px: {chip.Bounds}.");
                        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("The window did not render.");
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