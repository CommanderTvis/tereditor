using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.AirContext;
using Tereditor.Plugins.AirContext.Host;
using Tereditor.Plugins.Api;

namespace Tereditor.Checks;

internal static partial class AirContextChecks
{
    private sealed class WorkflowRuntime(string workspace, Action<string> log) : IContextRuntime
    {
        internal int Indexes;
        internal bool Disposed;
        internal bool SignedIn;
        // Set by the UI flow, where the fixture CLI answers a status probe like the real one: with a login request when signed out.
        internal bool GateStatus;
        internal readonly TaskCompletionSource SearchEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Indexed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string> PrepareLoginAsync(CancellationToken token) => Task.FromResult("fixture-context-login");
        public async Task IndexAsync(CancellationToken token)
        {
            Interlocked.Increment(ref Indexes);
            log("fixture indexing token=fixture-private-secret\n");
            await Indexed.Task.WaitAsync(token);
            if (!SignedIn) throw new ContextLoginRequiredException();
        }
        public async Task<string> SearchAsync(string query, string path, int limit, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!SignedIn) throw new ContextLoginRequiredException(true);
            if (query == "wait") { SearchEntered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); }
            return JsonSerializer.Serialize(new { workspace, query, path, limit, file = "src/example.cs", line = 4 });
        }
        public Task<string> StatusAsync(CancellationToken token) =>
            GateStatus && !SignedIn ? Task.FromException<string>(new ContextLoginRequiredException(true)) : Task.FromResult("{\"indexed\":true}");
        public Task LogoutAsync(CancellationToken token) { SignedIn = false; return Task.CompletedTask; }
        // The in-place sign-in: succeeds like the CLI's login, or holds until the section cancels it.
        internal bool SignInHolds;
        public async Task<string> SignInAsync(CancellationToken token)
        {
            if (SignInHolds) await Task.Delay(Timeout.Infinite, token);
            SignedIn = true;
            return "Signed in as fixture.";
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private static JsonNode Reply((string Text, bool Error) result) => JsonNode.Parse(result.Text)!;

    private static async Task WorkflowTransportAsync(Rig rig, Fixtures fixtures, string workspace)
    {
        var created = new ConcurrentDictionary<string, WorkflowRuntime>();
        fixtures.Value.Runtime = (root, log, _) => Task.FromResult<IContextRuntime>(created.GetOrAdd(root, _ => new(root, log)));
        var tools = rig.Tools(workspace);
        Require(tools.Select(tool => tool.Name).Order().SequenceEqual(new[] { "context_index", "context_search", "context_status" }), "Context exposed consent/login/enable or arbitrary native tools.");
        var search = tools.Single(tool => tool.Name == "context_search");
        var index = tools.Single(tool => tool.Name == "context_index");
        var disabled = await search.Call(new() { ["query"] = "locate behavior" }, default);
        Require(Reply(disabled)["state"]!.ToString() == "disabled" && created.IsEmpty, "Searching enabled or started a disabled Context workspace.");
        var terminal = new TerminalRef(workspace, "context-agent");
        rig.Runtime.SetAgentRecord(terminal, new("codex", "fixture-agent") { LaunchedByUi = true });
        Require(created.IsEmpty, "A disabled workspace indexed on launch.");
        rig.Runtime.SetAgentRecord(terminal, null);
        Require((await rig.Workspace(workspace, "enable")).Enabled, "Explicit user enablement did not persist.");
        Require(Enabled(rig.StateDirectory).Contains(workspace), "Context enablement disappeared from the plugin's state.");
        if (rig.Endpoint is not null)
        {
            using var other = new RemotePluginAdapter(rig.Endpoint, "context-fixture");
            Require(PluginJson.Convert<ContextOutcome>(await other.CallAsync(new(AirContextContract.Id, "workspace", new ContextCall(workspace), "second-client"))).Enabled, "A second remote client lost Context workspace enablement.");
        }
        rig.Runtime.SetAgentRecord(terminal, new("codex", "manual-inside-terminal") { LaunchedByUi = false });
        Require(created.IsEmpty, "A manual/outside agent triggered Context indexing.");
        rig.Runtime.SetAgentRecord(terminal, new("codex", "ui-launch") { LaunchedByUi = true });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!created.TryGetValue(workspace, out var runtime) || runtime.Indexes == 0) await Task.Delay(10, deadline.Token);
        var active = created[workspace];
        if (rig.Endpoint is null)
        {
            // A restored agent launch gets a fresh owned index lifecycle on a host that reopens the same state.
            WorkflowRuntime? resumedRuntime = null;
            fixtures.Value.Runtime = (path, log, _) => Task.FromResult<IContextRuntime>(resumedRuntime = new(path, log));
            await using var reopened = await Rig.Open(workspace, rig.StateDirectory, remote: false);
            var savedAgent = reopened.State.Current.TerminalAgents.Single(agent => agent.Terminal == terminal).Record;
            reopened.Runtime.SetAgentRecord(terminal, savedAgent);
            while (resumedRuntime?.Indexes != 1) await Task.Delay(10, deadline.Token);
            await reopened.Runtime.DisposeAsync();
            Require(resumedRuntime.Disposed, "A restored agent launch did not get a fresh owned index lifecycle.");
            fixtures.Value.Runtime = (root, log, _) => Task.FromResult<IContextRuntime>(created.GetOrAdd(root, _ => new(root, log)));
        }
        await index.Call(new(), deadline.Token);
        rig.Runtime.SetAgentRecord(terminal, new("codex", "ui-launch") { LaunchedByUi = true, Model = "changed" });
        Require(active.Indexes == 1 && (await rig.Workspace(workspace)).State == "indexing", "Indexing was blocking, duplicated or restarted by a status update.");
        Require(Reply(await search.Call(new() { ["query"] = "locate behavior" }, deadline.Token))["state"]!.ToString() == "indexing", "Pending indexing claimed usable search results.");
        active.SignedIn = true; active.Indexed.TrySetResult();
        while ((await rig.Workspace(workspace)).State == "indexing") await Task.Delay(10, deadline.Token);
        var reply = Reply(await search.Call(new() { ["query"] = "locate behavior", ["path"] = ".", ["limit"] = 7 }, deadline.Token));
        var result = reply["results"]!;
        Require(result["workspace"]!.ToString() == workspace && result["limit"]!.GetValue<int>() == 7, "Semantic search lost workspace routing or its prewritten arguments.");
        active.SignedIn = false;
        var expiredReply = Reply(await search.Call(new() { ["query"] = "retry while signed out" }, deadline.Token));
        Require(expiredReply["state"]!.ToString() == "requiresLogin" && expiredReply["detail"]!.ToString().Contains("expired", StringComparison.Ordinal) && expiredReply["detail"]!.ToString().Contains("Sign in again", StringComparison.Ordinal),
            "An expired sign-in was not reported in plain words with the way to sign in again: " + expiredReply["detail"]);
        Require((await rig.Workspace(workspace, "login")).Command == "fixture-context-login", "User-only sign-in did not provide its terminal command.");
        active.SignedIn = true;
        Require(Reply(await search.Call(new() { ["query"] = "retry after sign-in" }, deadline.Token))["state"]!.ToString() == "ready", "Search did not recover after sign-in.");
        var other2 = Path.Combine(workspace, "context-other"); Directory.CreateDirectory(other2);
        Require(!(await rig.Workspace(other2)).Enabled && !Enabled(rig.StateDirectory).Contains(other2), "Cloud enablement was inherited into another workspace.");
        var crossed = await search.Call(new() { ["query"] = "x", ["workspace"] = other2 }, default);
        Require(crossed.Error && crossed.Text.Contains("not a known tereditor workspace of this project", StringComparison.Ordinal) && crossed.Text.Contains("Known workspaces:", StringComparison.Ordinal), "Context search crossed into an unknown workspace or did not list the known ones: " + crossed.Text);
        await ResolveSiblingAsync();
        var escaped = await search.Call(new() { ["query"] = "x", ["path"] = "../outside" }, default);
        Require(escaped.Error && escaped.Text.Contains("outside this workspace", StringComparison.Ordinal), "Context path escaped the workspace.");
        var userOnly = await search.Call(new() { ["query"] = "x", ["operation"] = "enable" }, default);
        Require(userOnly.Error, "An agent supplied a user-only operation.");
        try { await rig.Workspace(workspace, "search"); throw new InvalidOperationException("A client reached the agent-only search through the user-interface method."); }
        catch (PluginCallException) { }
        var logs = await rig.Workspace(workspace, "logs");
        Require(logs.Data.Contains("fixture indexing", StringComparison.Ordinal) && !logs.Data.Contains("fixture-private-secret", StringComparison.Ordinal), "Context logs lost progress or exposed credentials.");
        if (rig.Endpoint is not null)
        {
            using var http = new HttpClient { BaseAddress = rig.Endpoint }; http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "context-fixture");
            var call = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "context_search", arguments = new { query = "locate behavior" } } });
            using var response = await http.PostAsync("/mcp", new StringContent(call, Encoding.UTF8, "application/json"));
            var frame = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
            Require(response.IsSuccessStatusCode && JsonNode.Parse(frame["result"]!["content"]![0]!["text"]!.GetValue<string>())!["state"]!.ToString() == "ready", "Production headless MCP did not forward the Context search.");
        }
        var waiting = search.Call(new() { ["query"] = "wait" }, deadline.Token);
        await active.SearchEntered.Task.WaitAsync(deadline.Token);
        await rig.Workspace(workspace, "disable").WaitAsync(deadline.Token);
        Require(Reply(await waiting.WaitAsync(deadline.Token))["state"]!.ToString() == "stopped", "Disabling did not cancel an in-flight semantic search.");
        Require(active.Disposed && !(await rig.Workspace(workspace)).Enabled && created.Count == 1, "Disabling did not dispose only the owned runtime or leaked into other workspaces.");
        rig.Runtime.SetAgentRecord(terminal, null);
        Console.WriteLine("PASS Context workflow: persisted user enablement, launch indexing, deduplication, namespace search, scope validation, remote state, logs redaction and teardown");
    }

    /// <summary>The workspaces the plugin's state file lists.</summary>
    private static string[] Enabled(string stateDirectory)
    {
        var path = Path.Combine(stateDirectory, PluginIdentity.StateFile(AirContextContract.Id, AirContextContract.ProjectsState));
        return File.Exists(path) ? JsonSerializer.Deserialize<ContextProjects>(File.ReadAllText(path), PluginJson.Options)!.Projects.ToArray() : [];
    }

    private static string[] LegacyEnabled(string stateDirectory)
    {
        var path = Path.Combine(stateDirectory, PluginIdentity.StateFile(AirContextContract.Id, AirContextContract.WorkspacesState));
        return File.Exists(path) ? JsonSerializer.Deserialize<ContextWorkspaces>(File.ReadAllText(path), PluginJson.Options)!.Paths.ToArray() : [];
    }

    private static void WorkflowUi(string root)
    {
        Tereditor.Plugins.AirContext.UI.AirContextPane.SignInPollInterval = TimeSpan.FromMilliseconds(200);
        var storage = Path.Combine(root, "context-workflow-ui"); Directory.CreateDirectory(storage);
        using var handler = new Handler(_ => Task.FromResult("fixture"u8.ToArray())); using var http = new HttpClient(handler);
        var bundle = new ContextBundle("workflow", "fixture", new("https://download.jetbrains.com/fixture"), Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fixture"u8)));
        using var fixtures = new Fixtures();
        fixtures.Value.Consent = directory => new(directory, http, bundle);
        WorkflowRuntime? runtime = null;
        fixtures.Value.Runtime = (workspace, log, _) => Task.FromResult<IContextRuntime>(runtime = new(workspace, log) { GateStatus = true });
        using var app = new E2E.E2eWorkspace(storage);
        var window = app.Window;
        void Await(Task task) { E2E.E2eWorkspace.Until(() => task.IsCompleted); task.GetAwaiter().GetResult(); }
        TurnOn(app);
        var plugins = app.PluginRuntime!;
        // A workbench lookup leaves out the Settings overlay, which repeats some of the same controls.
        T Find<T>(Control owner, string name) where T : Control => owner.GetLogicalDescendants().OfType<T>().Single(control => control.Name == name && (owner is Tereditor.UI.Panels.SettingsView || !control.GetLogicalAncestors().OfType<Tereditor.UI.Panels.SettingsView>().Any()));
        void Button(Control owner, string name) => Find<Button>(owner, name).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        void Toggle()
        {
            var checkbox = Find<CheckBox>(window, "ContextEnabled"); checkbox.BringIntoView(); window.UpdateLayout();
            var point = checkbox.TranslatePoint(new Point(10, checkbox.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, Avalonia.Input.MouseButton.Left); window.MouseUp(point, Avalonia.Input.MouseButton.Left);
        }
        string[] EnabledNow() => Enabled(app.State!.DirectoryPath!);
        var ownedAtStart = Tereditor.Plugins.UI.Kit.DialogWindow.On(window).Count;
        IReadOnlyList<Window> Dialogs() => [.. Tereditor.Plugins.UI.Kit.DialogWindow.On(window).Skip(ownedAtStart)];
        Reveal(app);
        var workspace = app.Window.WorkspaceRoot;
        try
        {
            E2E.E2eWorkspace.Until(() => window.GetLogicalDescendants().OfType<TextBlock>().Any(control => control.Name == "ContextState" && control.Text?.StartsWith("Not enabled", StringComparison.Ordinal) == true));
            Toggle(); E2E.E2eWorkspace.Until(() => Dialogs().Count > 0);
            var confirmation = Dialogs().Single(); confirmation.Dismiss(false);
            E2E.E2eWorkspace.Until(() => Find<CheckBox>(window, "ContextEnabled").IsChecked == false);
            Require(!EnabledNow().Contains(workspace) && runtime is null, "Canceling cloud enablement changed host state or started Context.");
            Toggle(); E2E.E2eWorkspace.Until(() => Dialogs().Count > 0);
            confirmation = Dialogs().Single(); Button(confirmation, "EnableContextConfirm");
            E2E.E2eWorkspace.Until(() => window.OwnedWindows.OfType<Tereditor.Plugins.AirContext.UI.ConsentWindow>().Any());
            var terms = window.OwnedWindows.OfType<Tereditor.Plugins.AirContext.UI.ConsentWindow>().Single();
            E2E.E2eWorkspace.Until(() => Find<CheckBox>(terms, "ConsentCheck").IsEnabled);
            Require(!EnabledNow().Contains(workspace) && runtime is null && Find<CheckBox>(terms, "ConsentCheck").IsChecked == false,
                "Missing vendor consent enabled or executed Context instead of opening review.");
            Require(Equals(Find<Button>(terms, "ConsentAbout").Content, "What is Air Context? ↗") && AirContextContract.AboutUrl == "https://www.jetbrains.com/air/context/",
                "The consent window lacks the What is Air Context? link to the exact URL.");
            terms.Close();
            E2E.E2eWorkspace.Until(() => Find<Button>(window, "ContextReviewTerms").IsEffectivelyVisible);
            // Accepting elsewhere clears the refusal this pane remembered.
            Await(Task.Run(async () =>
            {
                var review = PluginJson.Convert<ContextConsentResult>(await plugins.CallAsync(new(AirContextContract.Id, "consent", new ContextConsentRequest(), "ui")));
                await plugins.CallAsync(new(AirContextContract.Id, "consent", new ContextConsentRequest("acceptAndDownload", review.ArtifactId, review.TermsSha256), "ui"));
            }));
            E2E.E2eWorkspace.Until(() => !Find<Button>(window, "ContextReviewTerms").IsVisible);
            Toggle(); E2E.E2eWorkspace.Until(() => Dialogs().Count > 0);
            confirmation = Dialogs().Single(); Button(confirmation, "EnableContextConfirm");
            E2E.E2eWorkspace.Until(() => EnabledNow().Contains(workspace) && Find<CheckBox>(window, "ContextEnabled").IsChecked == true);
            Require(runtime is null, "Enabling started an index before a launch.");
            // The terms change under an enabled project: the next index stops, and both sections offer the review.
            handler.LegalText += " Changed fixture conditions.";
            Await(Task.Run(async () => await plugins.CallAsync(new(AirContextContract.Id, "workspace", new ContextCall(workspace, "index"), "ui"))));
            E2E.E2eWorkspace.Until(() => Find<Button>(window, "ContextReviewTerms").IsEffectivelyVisible);
            Require(Find<TextBlock>(window, "ContextState").Text!.Contains("Choose Review terms", StringComparison.Ordinal) && runtime is null, "The refusal did not name its button, or the CLI ran without consent.");
            var stale = new Tereditor.UI.Panels.SettingsView(window, () => { }, section: "Code Intelligence");
            window.ShowInOverlay(stale);
            try
            {
                E2E.E2eWorkspace.Until(() => stale.GetLogicalDescendants().OfType<Button>().Any(control => control.Name == "ContextSetup" && Equals(control.Content, "Review terms…")));
                Require(Find<TextBlock>(stale, "AccountState").Text == "Review the current terms to continue.", "Settings did not say that the terms wait.");
            }
            finally { stale.Close(); }
            Button(window, "ContextReviewTerms");
            E2E.E2eWorkspace.Until(() => window.OwnedWindows.OfType<Tereditor.Plugins.AirContext.UI.ConsentWindow>().Any());
            var again = window.OwnedWindows.OfType<Tereditor.Plugins.AirContext.UI.ConsentWindow>().Single();
            E2E.E2eWorkspace.Until(() => Find<CheckBox>(again, "ConsentCheck").IsEnabled);
            Require(Find<CheckBox>(again, "ConsentCheck").IsChecked == false && Find<TextBox>(again, "ConsentText").Text!.Contains("Changed fixture conditions.", StringComparison.Ordinal),
                "The review did not show the changed terms unaccepted.");
            Find<CheckBox>(again, "ConsentCheck").IsChecked = true;
            Button(again, "ConsentDownload");
            E2E.E2eWorkspace.Until(() => !Find<Button>(window, "ContextReviewTerms").IsVisible && Find<TextBlock>(window, "ContextState").Text!.StartsWith("Ready to index", StringComparison.Ordinal));
            again.Close();
            Require(runtime is null, "Accepting the terms ran the CLI.");
            var about = Find<Button>(window, "ContextAbout");
            Require(about.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text == "Air Context") && Avalonia.Automation.AutomationProperties.GetName(about) == "Air Context, opens the website" &&
                !window.GetLogicalDescendants().OfType<Button>().Any(control => Equals(control.Content, "What is Air Context? ↗")), "The Air Context title is not the link, or the separate link line remains.");
            var opened = new List<Uri>();
            Tereditor.Plugins.AirContext.UI.AirContextPane.LaunchOverride = uri => { opened.Add(uri); return Task.CompletedTask; };
            try { about.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent)); E2E.E2eWorkspace.Until(() => opened.Count == 1); }
            finally { Tereditor.Plugins.AirContext.UI.AirContextPane.LaunchOverride = null; }
            Require(opened[0].AbsoluteUri == AirContextContract.AboutUrl, "Clicking the title did not open the Air Context page.");
            // The sign-in lives in Settings › Code Intelligence; the workspace section only follows it.
            Require(!window.GetLogicalDescendants().OfType<Button>().Any(control => control.Name is "ContextLogin" or "ContextSetup" && control.IsEffectivelyVisible), "The workspace section offers its own sign-in.");
            Require(!window.GetLogicalDescendants().OfType<Button>().Any(control => control.Name is "ContextIndex" or "ContextStop" or "ContextLogs"), "The workspace section still offers Index now, Stop or Logs.");
            var settings = new Tereditor.UI.Panels.SettingsView(window, () => { }, section: "Code Intelligence");
            window.ShowInOverlay(settings);
            try
            {
                E2E.E2eWorkspace.Until(() => settings.GetLogicalDescendants().OfType<Button>().Any(control => control.Name == "ContextRefresh"));
                Button(settings, "ContextRefresh");
                E2E.E2eWorkspace.Until(() => Find<TextBlock>(settings, "AccountState").Text?.StartsWith("Your JetBrains sign-in has expired", StringComparison.Ordinal) == true);
                Require(Find<Button>(settings, "ContextLogin").IsVisible && !Find<Button>(settings, "ContextLogout").IsVisible, "A signed-out account offered no Sign in.");
                // The workspace section follows the global state without being reopened.
                E2E.E2eWorkspace.Until(() => Find<StackPanel>(window, "SignInNotice").IsVisible);
                Require(Find<Button>(window, "ContextOpenSettings").IsVisible, "The sign-in notice has no way to Settings.");
                Require(Find<Button>(window, "ContextSignInWorkspace").IsEffectivelyVisible && Find<Button>(window, "ContextSignInWorkspace").Content as string == "Sign in", "The workspace sign-in notice has no Sign in button.");
                // A sign-in that has not completed leaves everything as it was.
                var terminals = app.Window.Layout.Tabs(app.Center).Count(tab => tab.Kind == "terminal");
                Button(settings, "ContextLogin"); E2E.E2eWorkspace.Until(() => app.Window.Layout.Tabs(app.Center).Count(tab => tab.Kind == "terminal") == terminals + 1);
                Button(settings, "ContextRefresh"); E2E.E2eWorkspace.Settle(300);
                Require(Find<TextBlock>(settings, "AccountState").Text?.StartsWith("Your JetBrains sign-in has expired", StringComparison.Ordinal) == true && Find<StackPanel>(window, "SignInNotice").IsVisible,
                    "An unfinished sign-in changed the account state.");
                // The terminal's login succeeds; the account section notices on its own, the workspace section follows.
                runtime!.SignedIn = true;
                E2E.E2eWorkspace.Until(() => Find<TextBlock>(settings, "AccountState").Text?.StartsWith("Signed in", StringComparison.Ordinal) == true);
                Require(Find<Button>(settings, "ContextLogout").IsVisible && !Find<Button>(settings, "ContextLogin").IsVisible, "A signed-in account kept offering Sign in.");
                E2E.E2eWorkspace.Until(() => !Find<StackPanel>(window, "SignInNotice").IsVisible);
                // Signing out from the global section reaches the workspace section too.
                Button(settings, "ContextLogout");
                E2E.E2eWorkspace.Until(() => Find<StackPanel>(window, "SignInNotice").IsVisible);
                runtime.SignedIn = true; Button(settings, "ContextRefresh");
                E2E.E2eWorkspace.Until(() => !Find<StackPanel>(window, "SignInNotice").IsVisible);
                // An expired account shows Sign in under its text; a sign-in made in a terminal clears the text on its own while the section is open.
                Tereditor.Plugins.AirContext.UI.AirContextPane.SignInPollInterval = TimeSpan.FromMilliseconds(100);
                Button(settings, "ContextLogout");
                // The expired-watch probes every 100 ms and the fixture's status answers "expired", so the "Not signed in" text from the logout reply is replaced
                // within one tick. Wait for the stable signed-out state instead of the transient text: either text, with Sign in under it.
                E2E.E2eWorkspace.Until(() => Find<Button>(settings, "ContextSignIn").IsVisible && Find<TextBlock>(settings, "AccountState").Text is { } signedOut
                    && (signedOut.StartsWith("Not signed in", StringComparison.Ordinal) || signedOut.StartsWith("Your JetBrains sign-in has expired", StringComparison.Ordinal)));
                Require(Find<Button>(settings, "ContextSignIn").IsVisible && !Find<Button>(settings, "ContextSignInCancel").IsVisible, "A signed-out account offered no Sign in under its text.");
                runtime.SignedIn = true;
                var polled = System.Diagnostics.Stopwatch.StartNew();
                E2E.E2eWorkspace.Until(() => Find<TextBlock>(settings, "AccountState").Text?.StartsWith("Signed in", StringComparison.Ordinal) == true);
                Require(polled.Elapsed < TimeSpan.FromSeconds(1) && !Find<Button>(settings, "ContextSignIn").IsVisible, "A sign-in made elsewhere was not noticed within a second.");
                // Sign in here: the button runs the sign-in, the text goes away, and a canceled run says so and keeps the account as it was.
                Button(settings, "ContextLogout");
                E2E.E2eWorkspace.Until(() => Find<Button>(settings, "ContextSignIn").IsVisible);
                runtime.SignInHolds = true;
                Button(settings, "ContextSignIn");
                E2E.E2eWorkspace.Until(() => Find<Button>(settings, "ContextSignInCancel").IsVisible && Find<TextBlock>(settings, "AccountState").Text?.StartsWith("Signing in", StringComparison.Ordinal) == true);
                Button(settings, "ContextSignInCancel");
                E2E.E2eWorkspace.Until(() => Find<TextBlock>(settings, "SignInOutput").Text == "Sign-in canceled.");
                Require(!runtime.SignedIn && Find<Button>(settings, "ContextSignIn").IsEnabled && !Find<Button>(settings, "ContextSignInCancel").IsVisible, "A canceled sign-in left the section busy or signed in.");
                runtime.SignInHolds = false;
                Button(settings, "ContextSignIn");
                var clock = System.Diagnostics.Stopwatch.StartNew();
                E2E.E2eWorkspace.Until(() => Find<TextBlock>(settings, "AccountState").Text?.StartsWith("Signed in", StringComparison.Ordinal) == true);
                Require(clock.Elapsed < TimeSpan.FromSeconds(1) && Find<TextBlock>(settings, "SignInOutput").Text == "Signed in as fixture." && !Find<Button>(settings, "ContextSignIn").IsVisible
                    && !Find<TextBlock>(settings, "AccountState").Text!.Contains("expired", StringComparison.Ordinal), "The Sign in button did not clear the expired text within a second.");
                Tereditor.Plugins.AirContext.UI.AirContextPane.SignInPollInterval = TimeSpan.FromSeconds(5);
            }
            finally { settings.Close(); }
            E2E.E2eWorkspace.Until(() => Find<CheckBox>(window, "ContextEnabled").IsEnabled);
            Toggle(); E2E.E2eWorkspace.Until(() => !EnabledNow().Contains(workspace));
            Require(Find<CheckBox>(window, "ContextEnabled").IsChecked == false, "Disabling was not immediately visible.");
        }
        finally { foreach (var dialog in Dialogs()) dialog.Dismiss(); }
        Console.WriteLine("PASS Context workspace UI: cloud confirmation/cancel, host enablement, sign-in terminal, no index, stop or logs buttons");
    }

    private static async Task ResolveSiblingAsync()
    {
        HostWorkspace Workspace(string path, string project) => new(path, project, Path.GetFileName(path), "main", path, false);
        var known = new[] { Workspace("/p/main", "/p/main"), Workspace("/p/feature", "/p/main"), Workspace("/q/other", "/q/other") };
        ValueTask<HostWorkspace?> Find(string id) => ValueTask.FromResult(known.FirstOrDefault(item => item.Id == id));
        ValueTask<IReadOnlyList<HostWorkspace>> List(string? project) => ValueTask.FromResult<IReadOnlyList<HostWorkspace>>([.. known.Where(item => project is null || item.ProjectId == project)]);
        Require(await AirContextHost.ResolveWorkspaceAsync("/p/main", null, Find, List) == "/p/main", "The calling workspace is not the default.");
        Require(await AirContextHost.ResolveWorkspaceAsync("/p/main", "/p/feature", Find, List) == "/p/feature", "A subagent in a sibling worktree of the same project was not routed to it.");
        foreach (var refused in new[] { "/q/other", "/p/unknown" })
        {
            try { await AirContextHost.ResolveWorkspaceAsync("/p/main", refused, Find, List); throw new InvalidOperationException("A workspace outside this project was accepted: " + refused); }
            catch (UnauthorizedAccessException error) { Require(error.Message.Contains("/p/feature", StringComparison.Ordinal) && !error.Message.Contains("/q/other,", StringComparison.Ordinal), "The refusal did not list this project's workspaces: " + error.Message); }
        }
    }
}