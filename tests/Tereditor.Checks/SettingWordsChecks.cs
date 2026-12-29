using System.Text.Json;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.ClaudeCode.UI;
using Tereditor.Plugins.Codex;
using Tereditor.Plugins.Codex.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

/// <summary>
/// Headless: the Claude Code and Codex Settings tabs over one fixture that holds every key family the panes group, with
/// pictures at 240, 330 and 760 pixels in both themes (printed as <c>RENDER</c> paths; kept with TEREDITOR_CHECKS_KEEP=1).
/// </summary>
internal static class SettingWordsChecks
{
    private const string Home = "/home/someone";
    private const string User = Home + "/.claude/settings.json";
    private const string Project = Home + "/work/app/.claude/settings.json";
    private const string Local = Home + "/work/app/.claude/settings.local.json";

    private sealed class Host : IClaudeSettingsHost
    {
        public string Query { get; set; } = "";
        public bool ShowDocumented { get; set; }
        public List<(string Path, IReadOnlyList<string>? KeyPath)> Opened { get; } = [];
        public List<(string Key, JsonElement? Value)> Composed { get; } = [];
        public List<PendingEdit> Reviewed { get; } = [];
        public List<string> Copied { get; } = [];
        public void Open(string path, IReadOnlyList<string>? keyPath) => Opened.Add((path, keyPath));
        public void Compose(string key, JsonElement? value, IReadOnlyList<string> knownKeys) => Composed.Add((key, value));
        public void Review(PendingEdit pending) => Reviewed.Add(pending);
        public void Copy(string text) => Copied.Add(text);
    }

    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static ClaudeSettingValue S(string path, ClaudeConfigScope scope, string json, params string[] keyPath) =>
        new(string.Join('.', keyPath), J(json), new ClaudeConfigOrigin(scope, path) { KeyPath = keyPath }, [])
        { DocsUrl = ClaudeSettingsReference.Url(string.Join('.', keyPath)) };

    /// <summary>One set value of every family the pane groups, plus keys it does not know.</summary>
    internal static IReadOnlyList<ClaudeSettingValue> ClaudeFixture()
    {
        var list = new List<ClaudeSettingValue>
        {
            S(User, ClaudeConfigScope.User, "\"opus\"", "model"),
            S(Project, ClaudeConfigScope.Project, "\"high\"", "effortLevel") with { Shadowed = [new(J("\"low\""), new ClaudeConfigOrigin(ClaudeConfigScope.User, User) { KeyPath = ["effortLevel"] })] },
            S(User, ClaudeConfigScope.User, "false", "alwaysThinkingEnabled"),
            S(User, ClaudeConfigScope.User, "400000", "autoCompactWindow"),
            S(User, ClaudeConfigScope.User, "\"~/.claude/bin/key-helper --profile work --region us-east-1 --print-token\"", "apiKeyHelper"),
            S(User, ClaudeConfigScope.User, "\"low\"", "modelSettings", "claude-fable-5-1", "effortLevel"),
            S(User, ClaudeConfigScope.User, "\"medium\"", "modelSettings", "claude-fable-5-2", "effortLevel"),
            S(User, ClaudeConfigScope.User, "\"high\"", "modelSettings", "claude-fable-5", "effortLevel"),
            S(User, ClaudeConfigScope.User, "\"low\"", "modelSettings", "claude-opus-5-5", "effortLevel"),
            S(User, ClaudeConfigScope.User, "300000", "modelSettings", "claude-opus-5-5", "autoCompactWindow"),
            S(User, ClaudeConfigScope.User, "\"debug\"", "env", "ANTHROPIC_LOG"),
            S(User, ClaudeConfigScope.User, "\"--max-old-space-size=8192\"", "env", "NODE_OPTIONS"),
            S(Local, ClaudeConfigScope.Local, "[\"Bash(npm run test:*)\",\"Read(~/.zshrc)\",\"Bash(git diff:*)\"]", "permissions", "allow") with
            {
                Shadowed = [new(J("[\"Bash(git diff:*)\"]"), new ClaudeConfigOrigin(ClaudeConfigScope.Project, Project) { KeyPath = ["permissions", "allow"] })]
            },
            S(Project, ClaudeConfigScope.Project, "[\"Read(./.env)\",\"Read(./secrets/**)\"]", "permissions", "deny"),
            S(Project, ClaudeConfigScope.Project, "\"acceptEdits\"", "permissions", "defaultMode"),
            S(Project, ClaudeConfigScope.Project, "[\"../docs\"]", "permissions", "additionalDirectories"),
            S(Project, ClaudeConfigScope.Project, "[{\"matcher\":\"Edit|Write\",\"hooks\":[{\"type\":\"command\",\"command\":\"$CLAUDE_PROJECT_DIR/.claude/hooks/format.sh\"}]}]", "hooks", "PreToolUse"),
            S(Project, ClaudeConfigScope.Project, "[{\"hooks\":[{\"type\":\"command\",\"command\":\"say done\"}]}]", "hooks", "Stop"),
            S(User, ClaudeConfigScope.User, "true", "enabledPlugins", "typescript-lsp@claude-code-plugins"),
            S(User, ClaudeConfigScope.User, "false", "enabledPlugins", "frontend.design@claude-code-plugins"),
            S(Project, ClaudeConfigScope.Project, "\"github\"", "extraKnownMarketplaces", "team-tools", "source", "source"),
            S(Project, ClaudeConfigScope.Project, "\"acme/claude-plugins\"", "extraKnownMarketplaces", "team-tools", "source", "repo"),
            S(User, ClaudeConfigScope.User, "\"off\"", "skillOverrides", "dataviz"),
            S(User, ClaudeConfigScope.User, "\"name-only\"", "skillOverrides", "pdf"),
            S(Project, ClaudeConfigScope.Project, "true", "sandbox", "enabled"),
            S(Project, ClaudeConfigScope.Project, "[\"github.com\",\"*.npmjs.org\"]", "sandbox", "network", "allowedDomains"),
            S(User, ClaudeConfigScope.User, "\"command\"", "statusLine", "type"),
            S(User, ClaudeConfigScope.User, "\"~/.claude/statusline.sh --format '{model} {cwd} {cost}'\"", "statusLine", "command"),
            S(User, ClaudeConfigScope.User, "\"\"", "attribution", "commit"),
            S(Project, ClaudeConfigScope.Project, "[\"github\",\"linear\"]", "enabledMcpjsonServers"),
            S(User, ClaudeConfigScope.User, "\"beta\"", "zzFutureFlag"),
            S(User, ClaudeConfigScope.User, "3", "zzFuture", "nested", "depth"),
            S(User, ClaudeConfigScope.User, "[{\"name\":\"a\",\"on\":true},{\"name\":\"b\",\"on\":false}]", "zzFutureList"),
            S(User, ClaudeConfigScope.User, "null", "zzNothing")
        };
        return [.. list.OrderBy(entry => entry.Key, StringComparer.Ordinal)];
    }

    internal static IReadOnlyList<CodexSetting> CodexFixture()
    {
        var user = Home + "/.codex/config.toml";
        var project = Home + "/work/app/.codex/config.toml";
        static CodexSetting C(string path, CodexScope scope, string json, params string[] keyPath) =>
            new(string.Join('.', keyPath.Select(Tereditor.Plugins.Codex.Host.CodexConfig.FormatKeySegment)), keyPath, J(json), scope, path, []);
        return [.. new[]
        {
            C(user, CodexScope.User, "\"gpt-5.3-codex\"", "model"),
            C(project, CodexScope.Project, "\"high\"", "model_reasoning_effort") with { Shadowed = [new(J("\"low\""), CodexScope.User, user)] },
            C(user, CodexScope.User, "\"on-request\"", "approval_policy"),
            C(user, CodexScope.User, "\"workspace-write\"", "sandbox_mode"),
            C(user, CodexScope.User, "true", "features", "hooks"),
            C(user, CodexScope.User, "false", "features", "web_search_request"),
            C(user, CodexScope.User, "\"trusted\"", "projects", Home + "/work/app", "trust_level"),
            C(user, CodexScope.User, "\"o3\"", "profiles", "deep", "model"),
            C(user, CodexScope.User, "\"high\"", "profiles", "deep", "model_reasoning_effort"),
            C(user, CodexScope.User, "[\"AGENTS.md\",\"CLAUDE.md\"]", "project_doc_fallback_filenames"),
            C(user, CodexScope.User, "\"beta\"", "zz_future_flag")
        }.OrderBy(setting => setting.Key, StringComparer.Ordinal)];
    }

    private static Control ClaudeSurface(Host host) =>
        ClaudeSettingsSurface.Create(host, new("w", Home + "/work/app", [], ClaudeFixture(), [], [], [], ClaudeSettingsReference.Keys));

    private static Control CodexSurface() =>
        CodexSettingsSurface.Create(true, CodexFixture(), (_, _, _) => { }, _ => { });

    public static void Run()
    {
        var home = ScopedSetting.HostHome;
        ScopedSetting.HostHome = Home;
        try
        {
            Words();
            WrittenTitles();
            Claude();
            Codex();
            Pi();
            Unset();
            MenuOpens();
            NarrowestFits();
            LongValues();
            Renders("claude", () => ClaudeSurface(new Host()));
            Renders("claude-trimmed", () => LongClaudeSurface(new Host()));
            Renders("claude-unset-mcp", () => ClaudeSurface(new Host { Query = "mcp" }));
            Renders("codex", CodexSurface);
        }
        finally { ScopedSetting.HostHome = home; }
        Console.WriteLine("PASS Setting words: plain titles and values, key families as blocks, long values trimmed and lazily expanded, raw keys still found, renders in both themes");
    }

    /// <summary>The word helpers: titles from identifiers, closed-set values, numbers, plain values and model names.</summary>
    private static void Words()
    {
        Require(SettingWords.Choice("acceptEdits") == "Accept edits" && SettingWords.Choice("xhigh") == "Extra high" && SettingWords.Choice("on-request") == "On request" &&
            SettingWords.Choice("dontAsk") == "Don't ask", "Closed-set values read as words.");
        Require(SettingWords.Plain(J("400000")) == "400,000" && SettingWords.Plain(J("true")) == "On" && SettingWords.Plain(J("false")) == "Off" &&
            SettingWords.Plain(J("\"low\"")) == "low" && SettingWords.Plain(J("[\"a\",\"b\"]")) == "a, b" && SettingWords.Plain(J("null")) == "None" &&
            SettingWords.Plain(J("\"\"")) == "Empty" && SettingWords.Plain(J("{\"x\":1}")) == "x: 1", "Values read with no quotes, brackets or braces.");
        Require(SettingWords.Matches("", "x") && SettingWords.Matches("MODELsettings", "modelSettings.opus.effortLevel") && !SettingWords.Matches("nope", "a", null),
            "The filter is case-insensitive and an empty filter finds everything.");
        Require(ClaudeSettingWords.ModelName("claude-fable-5-1") == "Fable 5.1" && ClaudeSettingWords.ModelName("claude-fable-5") == "Fable 5" &&
            ClaudeSettingWords.ModelName("claude-opus-5-5") == "Opus 5.5" && ClaudeSettingWords.ModelName("claude-3-5-sonnet-20241022") == "Sonnet 3.5" &&
            ClaudeSettingWords.ModelName("claude-opus-4-20250514") == "Opus 4" && ClaudeSettingWords.ModelName("opus[1m]") == "Opus (1M context)" &&
            ClaudeSettingWords.ModelName("my-proxy-model") == "my-proxy-model", "Model ids read as the model's name; an unknown id stays as written.");
    }

    /// <summary>Normalized words of a key or title: letters and digits only, lower case, a trailing "enabled" dropped.</summary>
    private static string Norm(string text)
    {
        var plain = new string([.. text.ToLowerInvariant().Where(char.IsLetterOrDigit)]);
        return plain.EndsWith("enabled", StringComparison.Ordinal) && plain.Length > 7 ? plain[..^7] : plain;
    }

    /// <summary>
    /// Titles are written by hand and none restates its key: no title has the key's words, and a key with no written title
    /// shows its exact key. Counts the documented keys with a written title for each page.
    /// </summary>
    private static void WrittenTitles()
    {
        var restating = new List<string>();
        static string Last(string title) => title[(title.LastIndexOf('›') + 1)..];
        foreach (var (key, title) in ClaudeSettingWords.WrittenTitles)
            if (Norm(Last(title)) == Norm(key.Split('.')[^1]) || Norm(Last(title)) == Norm(key.Replace(".", ""))) restating.Add("Claude " + key + " = " + title);
        foreach (var (key, title) in CodexSettingsSurface.Titles)
            if (Norm(title) == Norm(key.Split('.')[^1])) restating.Add("Codex " + key + " = " + title);
        Require(restating.Count == 0, "A title must not restate its key: " + string.Join("; ", restating));
        // Every written title is used by some documented key, and no other key is given words.
        var claudeKeys = ClaudeSettingsReference.All.Select(setting => setting.Key).ToArray();
        var claudeWritten = claudeKeys.Count(key => ClaudeSettingWords.Place(new(key, default, new(ClaudeConfigScope.User) { KeyPath = key.Split('.') }, [])).Title is not null);
        var claudeBare = claudeKeys.Where(key => ClaudeSettingWords.Place(new(key, default, new(ClaudeConfigScope.User) { KeyPath = key.Split('.') }, [])).Title is null).ToArray();
        Require(claudeWritten > 0 && claudeWritten + claudeBare.Length == claudeKeys.Length && claudeBare.Contains("model") && claudeBare.Contains("theme"),
            "Documented Claude keys either have a written title or none: " + claudeWritten);
        var codexKeys = CodexConfigKeys.All.Select(pair => pair.Key).ToArray();
        var codexWritten = codexKeys.Count(CodexSettingsSurface.Titles.ContainsKey);
        var strays = CodexSettingsSurface.Titles.Keys.Where(key => !codexKeys.Contains(key)).ToArray();
        Require(codexWritten > 0 && strays.Length == 0 && !CodexSettingsSurface.Titles.ContainsKey("model") && !ClaudeSettingWords.WrittenTitles.ContainsKey("autoDreamEnabled"),
            "Codex titles belong to documented keys only; a key without a description in the reference has none: " + string.Join(", ", strays) + ' ' + codexWritten);
        Console.WriteLine($"Written titles: Claude {claudeWritten} of {claudeKeys.Length} documented keys ({claudeKeys.Length - claudeWritten} show only the key), Codex {codexWritten} of {codexKeys.Length} ({codexKeys.Length - codexWritten} show only the key), Pi 0 (every key shows only the key)");
        // Search keeps finding a key by its exact key and by its written title.
        var byKey = All(ClaudeSurface(new Host { Query = "agentPushNotifEnabled" })).Where(control => control.Name == "ClaudeUnsetSetting").Select(control => (string)control.Tag!).ToArray();
        var byTitle = All(ClaudeSurface(new Host { Query = "phone notifications" })).Where(control => control.Name == "ClaudeUnsetSetting").Select(control => (string)control.Tag!).ToArray();
        Require(byKey.Contains("agentPushNotifEnabled") && byTitle.Contains("agentPushNotifEnabled") && ClaudeSettingsSurface.UnsetTitle("agentPushNotifEnabled") == "Phone notifications from Claude",
            "A written title and the exact key both find the row.");
        // No row repeats its key under its heading, and a heading that is a title never says the key's words.
        var view = ClaudeSurface(new Host());
        foreach (var row in All(view).Where(control => control.Name is "ClaudeSetting"))
        {
            var key = (string)row.Tag!;
            Require(Texts(row).Count(text => text == key) <= 1, key + " repeats its key under its heading.");
        }
    }

    /// <summary>The documented keys no file sets read under the same titles, a family's key under its family's title; a key with no written title is its own heading.</summary>
    private static void Unset()
    {
        var view = ClaudeSurface(new Host { Query = "mcp" });
        var rows = All(view).Where(control => control.Name == "ClaudeUnsetSetting").ToDictionary(control => (string)control.Tag!);
        string Title(string key) => All(rows[key]).OfType<Button>().Single(button => button.Name == "ClaudeSettingDocs").GetLogicalDescendants().OfType<TextBlock>().Single().Text!;
        Require(Title("allowedMcpServers") == "MCP servers from .mcp.json › Allowlist" && Title("enableAllProjectMcpServers") == "MCP servers from .mcp.json › Approve every server" &&
            Texts(rows["allowedMcpServers"]).Contains("allowedMcpServers") && !rows.ContainsKey("enabledMcpjsonServers") &&
            UnsetTitleOf("permissions.ask") == "Ask first" && UnsetTitleOf("cleanupPeriodDays") == "Keep transcripts (days)" && UnsetTitleOf("theme") is null,
            "An unset key reads under its family's title with its exact key under it; a set key is not listed again.");
        static string? UnsetTitleOf(string key) => ClaudeSettingsSurface.UnsetTitle(key);
    }

    /// <summary>The right-click menu of a line opens with its three items, in the kit's menu look.</summary>
    private static void MenuOpens()
    {
        var view = ClaudeSurface(new Host());
        var window = new Window { Width = 400, Height = 600, Content = new ScrollViewer { Content = view } };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var line = Line(view, "modelSettings.claude-fable-5-1.effortLevel");
            var menu = line.ContextMenu!;
            menu.Open(line);
            Dispatcher.UIThread.RunJobs();
            Require(menu.IsOpen && menu.Items.Cast<MenuItem>().Select(item => item.Header as string).SequenceEqual(["Copy setting key", "Copy value", "Open in file at this key"]),
                "Right-clicking a line opens Copy setting key, Copy value and Open in file at this key.");
            menu.Close();
        }
        finally { window.Close(); }
    }

    /// <summary>At the narrowest pane (240 px) every line keeps its chip and actions inside the row, beside a readable label.</summary>
    private static void NarrowestFits()
    {
        const double width = 240;
        var view = ClaudeSurface(new Host());
        var window = new Window { Width = width, Height = 800, Content = new ScrollViewer { Content = view, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled } };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Rect In(Control control) => new(control.TranslatePoint(new(0, 0), view)!.Value, control.Bounds.Size);
            foreach (var line in All(view).Where(control => control.Name == "ClaudeSetting"))
            {
                var key = (string)line.Tag!;
                var ends = All(line).Where(control => control is Button { Classes: var classes } && classes.Contains("row-action") || Chip(control)).ToArray();
                foreach (var end in ends)
                    Require(end.Bounds.Width > 0 && In(end).Right <= width + 0.5 && In(end).Left >= 0, $"{key}: {end.Name} sits inside the 240 px row: {In(end)}");
                var label = All(line).OfType<TextBlock>().First(text => text.Name == "ClaudeSettingTitle");
                var natural = label.DesiredSize.Width - label.Margin.Left - label.Margin.Right;
                Require(label.Bounds.Width >= Math.Min(40, natural) - 0.5 && ends.All(end => !In(end).Intersects(In(label))),
                    $"{key}: its label keeps room beside the actions at 240 px: {In(label)}");
            }
        }
        finally { window.Close(); }
    }

    /// <summary>Pi's settings list is not built on the shared row, but reads the same way: plain titles, values in words, the exact key and JSON as tips.</summary>
    private static void Pi()
    {
        var config = new Tereditor.Plugins.Pi.UI.PiConfigPanel(null!, "workspace");
        var snapshot = new Tereditor.Plugins.Pi.PiConfigSnapshot("/work", "/agent", "trusted", "/agent/trust.json", [],
            [new("defaultThinkingLevel", Tereditor.Plugins.Pi.PiScopes.User, "\"medium\"", true), new("hideThinkingBlock", Tereditor.Plugins.Pi.PiScopes.User, "true", true),
                new("enabledModels", Tereditor.Plugins.Pi.PiScopes.User, "[\"claude-*\",\"gpt-5", true)], [], false);
        var rows = All(config.SettingsSurface(snapshot)).Where(control => control.Name == "PiConfigSetting").ToDictionary(control => (string)control.Tag!);
        Require(Texts(rows["defaultThinkingLevel"]).Take(2).SequenceEqual(["defaultThinkingLevel", "medium"]) && Texts(rows["hideThinkingBlock"]).Contains("On") &&
            Texts(rows["enabledModels"]).Contains("[\"claude-*\",\"gpt-5") &&
            All(rows["defaultThinkingLevel"]).Any(control => ToolTip.GetTip(control) as string == "defaultThinkingLevel"),
            "Pi's settings show their exact key as the heading and values in words; a value the host cut short stays as sent; the exact key is the tip: " + string.Join("|", Texts(rows["defaultThinkingLevel"])));
    }

    private static IEnumerable<Control> All(Control root) => root.GetLogicalDescendants().OfType<Control>();
    private static Control Line(Control root, string key) => All(root).Single(control => control.Name is "ClaudeSetting" or "CodexSetting" && Equals(control.Tag, key));
    private static Control Group(Control root, string key) => All(root).Single(control => control.Name is "ClaudeSettingGroup" or "CodexSettingGroup" && Equals(control.Tag, key));
    // What a person reads: visible text, leaving out the scope chips and the row actions.
    // A path control reads as its whole text, not as what it shows after trimming.
    private static string[] Texts(Control root) => [.. All(root).Where(control => control is TextBlock { IsVisible: true, Name: not "PathTextBlock" } or PathText { IsVisible: true } &&
        !control.GetLogicalAncestors().OfType<Control>().Any(parent => parent.Classes.Contains("row-action") || parent.Name?.EndsWith("ScopeChip", StringComparison.Ordinal) == true))
        .Select(control => control is PathText path ? path.FullText : ((TextBlock)control).Text ?? "")];
    private static void Type(TextBox box, string text)
    {
        box.Text = text;
        Dispatcher.UIThread.RunJobs();
    }

    private static bool Chip(Control control) => control.Name?.EndsWith("ScopeChip", StringComparison.Ordinal) == true;
    private static void Click(Control button) => button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

    private static void Menu(Control line, string item)
    {
        var menu = line.ContextMenu ?? line.GetLogicalAncestors().OfType<Control>().First(control => control.ContextMenu is not null).ContextMenu!;
        menu.Items.Cast<MenuItem>().Single(entry => entry.Name == item).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
    }

    /// <summary>The Claude tab over the fixture: blocks, lines, words, shared parts once, actions and the filter by words or raw key.</summary>
    private static void Claude()
    {
        var host = new Host();
        var view = ClaudeSurface(host);
        var models = Group(view, "modelSettings");
        var summary = ClaudeSettingsReference.NoteFor("modelSettings")!.Summary;
        Require(Texts(models).Count(text => text == summary) == 1 && Texts(models).Count(text => text == "~/.claude/settings.json") == 1 &&
            Texts(models).Contains("modelSettings") && All(models).Count(Chip) == 1,
            "Per-model settings are one block: its explanation, file and scope once.");
        string[] keys = ["modelSettings.claude-fable-5-1.effortLevel", "modelSettings.claude-fable-5-2.effortLevel", "modelSettings.claude-fable-5.effortLevel",
            "modelSettings.claude-opus-5-5.autoCompactWindow", "modelSettings.claude-opus-5-5.effortLevel"];
        Require(All(models).Where(control => control.Name == "ClaudeSetting").Select(control => (string)control.Tag!).Order(StringComparer.Ordinal).SequenceEqual(keys),
            "Each per-model key is one line tagged with its exact key.");
        var fable = Line(models, "modelSettings.claude-fable-5-1.effortLevel");
        Require(Texts(fable).SequenceEqual(["Fable 5.1", "effortLevel", "Low"]) && Texts(Line(models, "modelSettings.claude-opus-5-5.autoCompactWindow")).SequenceEqual(["Opus 5.5", "autoCompactWindow", "300,000"]),
            "A per-model line reads as the model's name, the field and the value in words: " + string.Join("|", Texts(fable)));
        Require(Texts(view).All(text => !text.StartsWith('"') && !text.StartsWith('[') && !text.StartsWith('{') && !text.Contains(" = ", StringComparison.Ordinal)),
            "No value is shown with JSON quotes, brackets or braces, and no row reads key = value.");
        var shownKeys = Texts(view).Where(text => text.StartsWith("zz", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        Require(shownKeys.SequenceEqual(["zzFuture", "zzFutureFlag", "zzFutureList", "zzNothing"]) &&
            !Texts(view).Any(text => text.StartsWith("modelSettings.", StringComparison.Ordinal) || text.StartsWith("permissions.", StringComparison.Ordinal)),
            "A key with no written title is its own heading, once: " + string.Join(", ", shownKeys));
        Require(Texts(Line(view, "zzFutureList")).Contains("zzFutureList") && Texts(Line(view, "zzFutureList")).Count(text => text == "name") == 2 &&
            Texts(Line(view, "zzNothing")).Contains("None") && Texts(Line(view, "zzFuture.nested.depth")).Contains("nested.depth"),
            "An unknown key keeps all of its value: a list of maps as name and value pairs, nothing as None.");

        var env = Line(view, "env.NODE_OPTIONS");
        Require(All(env).OfType<TextBlock>().Any(text => text.Text == "NODE_OPTIONS" && Equals(text.FontFamily, Ui.CodeFont)) && Texts(env).Contains("--max-old-space-size=8192"),
            "An environment variable reads as its name and value in the code font.");
        var hook = Line(view, "hooks.PreToolUse");
        Require(Texts(hook).Contains("Before a tool runs") && Texts(hook).Contains("Edit|Write") && Texts(hook).Contains("$CLAUDE_PROJECT_DIR/.claude/hooks/format.sh") &&
            Texts(Line(view, "hooks.Stop")).Contains("Every tool"), "A hook reads as when it runs, for which tools, and its command.");
        var plugin = Line(view, "enabledPlugins.frontend.design@claude-code-plugins");
        Require(Texts(plugin).SequenceEqual(["frontend.design", "from claude-code-plugins", "Off"]), "A plugin reads as its name, its marketplace and On or Off, a dot in its name kept.");
        Require(Texts(Line(view, "permissions.defaultMode")).Contains("Accept edits") && Texts(Line(view, "skillOverrides.pdf")).Contains("Name only") &&
            Texts(Line(view, "extraKnownMarketplaces.team-tools.source.source")).SequenceEqual(["team-tools", "Source", "GitHub"]) &&
            Texts(Line(view, "model")).Contains("Opus") && Texts(Line(view, "statusLine.type")).Contains("Command") &&
            Texts(Line(view, "attribution.commit")).Contains("Empty"), "Closed-set values, model aliases and empty text read as words.");

        // A block names the file most of its lines share once; a line from another file keeps its own scope and path.
        var permissions = Group(view, "permissions");
        var allow = Line(permissions, "permissions.allow");
        Require(All(permissions).Count(control => Chip(control) && Equals(control.Tag, "project")) == 2 &&
            All(allow).Any(control => Chip(control) && Equals(control.Tag, "local")) &&
            All(allow).OfType<Button>().Any(button => button.Name == "ClaudeOpenSource" && Equals(button.Tag, Local)) &&
            !All(Line(permissions, "permissions.deny")).Any(control => control.Name is "ClaudeScopeChip" or "ClaudeOpenSource") &&
            All(allow).Any(control => control.Name == "ClaudeSettingShadowed"),
            "The project file is named once for Permissions; the local Allow line names its own file and shows what it overrides.");
        Require(All(Line(view, "effortLevel")).Single(control => control.Name == "ClaudeSettingShadowed") is var shadow && Texts(shadow).Contains("Low"),
            "An overridden value reads in words, struck through, with its scope.");

        // Actions keep working by exact key.
        Click(All(Line(view, "effortLevel")).OfType<Button>().Single(button => button.Name == "ClaudeSettingChange"));
        Click(All(fable).OfType<Button>().Single(button => button.Name == "ClaudeSettingRemove"));
        Click(All(hook).OfType<Button>().Single(button => button.Name == "ClaudeSettingOpenAt"));
        Click(All(allow).OfType<Button>().Single(button => button.Name == "ClaudeSettingEditList"));
        Menu(fable, "SettingCopyKey");
        Menu(Line(view, "apiKeyHelper"), "SettingCopyValue");
        Menu(env, "SettingOpenAtKey");
        Click(All(models).OfType<Button>().Single(button => button.Name == "ClaudeGroupOpenSource"));
        Require(host.Composed.Select(item => item.Key).SequenceEqual(["effortLevel", "permissions.allow"]) && host.Composed[0].Value?.GetString() == "high" &&
            host.Reviewed.Single().Edit is SettingEdit { Key: "modelSettings.claude-fable-5-1.effortLevel" } &&
            host.Copied.SequenceEqual(["modelSettings.claude-fable-5-1.effortLevel", "\"~/.claude/bin/key-helper --profile work --region us-east-1 --print-token\""]) &&
            host.Opened.Select(item => (item.Path, string.Join(".", item.KeyPath ?? []))).SequenceEqual([(Project, "hooks.PreToolUse"), (User, "env.NODE_OPTIONS"), (User, "modelSettings")]),
            "Change, Remove, Edit in file, the list editor, copying the exact key and value and opening the file at the key all use the exact key: " +
            string.Join(", ", host.Opened.Select(item => item.Path + "#" + string.Join(".", item.KeyPath ?? []))));
        Require(All(fable).OfType<Control>().Any(control => ToolTip.GetTip(control) is string tip && tip.StartsWith("modelSettings.claude-fable-5-1.effortLevel", StringComparison.Ordinal)),
            "The exact key is the line's tooltip.");

        // The filter finds a line by its words, a block by its title, and any line by its exact key.
        var filter = All(view).OfType<TextBox>().Single(box => box.Name == "ClaudeSettingFilter");
        string[] Shown() => [.. All(view).Where(control => control.Name == "ClaudeSetting").Select(control => (string)control.Tag!)];
        Type(filter, "modelSettings.claude-opus-5-5.autoCompactWindow");
        Require(Shown().SequenceEqual(["modelSettings.claude-opus-5-5.autoCompactWindow"]), "The exact key finds its line: " + string.Join(", ", Shown()));
        Type(filter, "fable 5.1");
        Require(Shown().SequenceEqual(["modelSettings.claude-fable-5-1.effortLevel"]), "A model's name finds its line.");
        Type(filter, "modelSettings");
        Require(Shown().Length == 5, "A block's key finds all of its lines.");
        Type(filter, "hook");
        Require(Shown().Contains("hooks.PreToolUse"), "A hook's words find it.");
        Type(filter, "Accept edits");
        Require(Shown().SequenceEqual(["permissions.defaultMode"]), "A value's words find its line.");
        Type(filter, "permissions.deny");
        Require(Shown().SequenceEqual(["permissions.deny"]), "A raw key finds only its own line.");
        Type(filter, "no setting has this");
        Require(Texts(view).Contains("No settings match."), "A filter that finds nothing says so.");
    }

    /// <summary>The Codex tab over its fixture: tables and named families as blocks, words for enum values, raw keys still found.</summary>
    private static void Codex()
    {
        var view = CodexSurface();
        var project = Line(view, "projects.\"" + Home + "/work/app\".trust_level");
        Require(Texts(Group(view, "projects")).Contains("projects") && Texts(project).SequenceEqual(["~/work/app", "Trusted or untrusted", "Trusted"]),
            "A project's trust reads as its folder, Trust and the value in words: " + string.Join("|", Texts(project)));
        Require(Texts(Line(view, "profiles.deep.model_reasoning_effort")).SequenceEqual(["deep", "model_reasoning_effort", "High"]) &&
            Texts(Line(view, "approval_policy")).Contains("On request") && Texts(Line(view, "features.hooks")).SequenceEqual(["hooks", "On"]) &&
            Texts(Line(view, "project_doc_fallback_filenames")).Any(text => text.Contains("AGENTS.md", StringComparison.Ordinal) && !text.Contains('"')),
            "Codex keys read as titles and words, a list with no brackets or quotes.");
        Require(All(Line(view, "zz_future_flag")).OfType<TextBlock>().Count(text => text.Text == "zz_future_flag") == 1 && !All(Line(view, "zz_future_flag")).OfType<TextBlock>().Any(text => text.Name == "CodexSettingKey"),
            "A Codex key with no written title is its own heading, with no second line repeating it.");
        Require(All(Line(view, "features.hooks")).OfType<Button>().Single(button => button.Name == "CodexSettingChange").GetLogicalParent()?.GetType().Name == "CodexSettingValue",
            "Codex values still come from the compiled value frame.");
        var filter = All(view).OfType<TextBox>().Single(box => box.Name == "CodexSettingFilter");
        Type(filter, "projects.\"" + Home + "/work/app\".trust_level");
        Require(All(view).Count(control => control.Name == "CodexSetting") == 1, "The exact Codex key finds its line.");
    }

    private static string[] SampleEnvironmentEntries() =>
    [
        .. Enumerable.Range(1, 25).Select(i => i == 2
            ? $"Rule {i:00}: first line of a multi-line note\nSecond line describing the sandbox boundary\nThird line listing allowed fixture hosts\nFourth line with extra detail for entry {i:00}"
            : $"Rule {i:00}: Sample workspace environment description for fictional service alpha-{i:00} running inside an isolated development container with synthetic hostnames, fake endpoints and extended guidance spanning multiple lines when wrapped in a narrow pane.")
    ];

    private static Control LongClaudeSurface(Host host)
    {
        var entries = SampleEnvironmentEntries();
        var longSingle = "Run the synthetic helper script --profile sandbox --region sample-west-1 --endpoint https://fixtures.example.invalid/v2/tokens/exchange --retry-policy exponential --timeout-seconds 45 --audit-tag workspace-preview";
        var nestedObjectJson = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["region"] = "sample-west-1",
            ["endpoint"] = "https://fixtures.example.invalid/v2/very/long/synthetic/path/for/nested/object/trimming/check/alpha/beta/gamma/delta",
            ["nested"] = Enumerable.Range(1, 8).ToDictionary(i => $"subKey{i:00}", i => $"Synthetic nested value {i:00} with plenty of made-up words so it wraps beyond two lines at narrow widths."),
            ["items"] = Enumerable.Range(1, 7).Select(i => $"Nested list item {i:00}: made-up text long enough to wrap past two lines inside an indented nested list.").ToArray(),
            ["alpha"] = "one",
            ["beta"] = "two",
            ["gamma"] = "three",
            ["delta"] = "four",
            ["epsilon"] = "five"
        });
        var settings = new[]
        {
            S(User, ClaudeConfigScope.User, JsonSerializer.Serialize(entries), "autoMode", "environment"),
            S(User, ClaudeConfigScope.User, JsonSerializer.Serialize(longSingle), "apiKeyHelper"),
            S(User, ClaudeConfigScope.User, nestedObjectJson, "zzSampleNested"),
            S(User, ClaudeConfigScope.User, "\"low\"", "effortLevel")
        };
        return ClaudeSettingsSurface.Create(host, new("w", Home + "/work/app", [], settings, [], [], [], ClaudeSettingsReference.Keys));
    }

    /// <summary>
    /// Long lists, long single strings and nested objects trim to two lines per entry and five entries per list/object,
    /// build hidden entries lazily on expand, expand and collapse on click, and keep full text for editing, copying,
    /// filtering and tooltips across Claude Code, Codex, Pi and AgentSettingsList.
    /// </summary>
    private static void LongValues()
    {
        static void Pump(Window window)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
        static void PointerClick(Window window, Control target)
        {
            var point = target.TranslatePoint(new Point(Math.Min(12, Math.Max(1, target.Bounds.Width / 2)), Math.Min(8, Math.Max(1, target.Bounds.Height / 2))), window)!.Value;
            window.MouseDown(point, Avalonia.Input.MouseButton.Left);
            window.MouseUp(point, Avalonia.Input.MouseButton.Left);
            Pump(window);
        }

        // 1. Claude Code: 25-entry list of long strings, long editable single string, nested object.
        var host = new Host();
        var view = LongClaudeSurface(host);
        var window = new Window
        {
            Width = 330,
            Height = 900,
            Content = new ScrollViewer { Content = view, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled }
        };
        window.Show();
        try
        {
            Pump(window);
            var envRow = Line(view, "autoMode.environment");
            var entriesBefore = All(envRow).OfType<TrimmedText>().ToArray();
            Require(entriesBefore.Length == ScopedSetting.MaxCollapsedItems,
                $"A 25-entry list must build only {ScopedSetting.MaxCollapsedItems} entries before expansion, found {entriesBefore.Length}.");
            var listToggle = All(envRow).OfType<Button>().Single(button => button.Name == "SettingListToggle");
            Require(Texts(listToggle).Single() == "Show 20 more", "List toggle says how many entries are hidden: " + string.Join("|", Texts(listToggle)));

            // Each visible long string is trimmed to at most 2 lines with full text in its tooltip.
            var first = entriesBefore[0];
            var multiLine = entriesBefore[1];
            Require(first.IsTrimmed && !first.IsExpanded && first.MaxLines == 2 && first.TextLayout.TextLines.Count <= 2 &&
                ToolTip.GetTip(first) as string == first.FullText && first.Focusable && first.Cursor is not null,
                $"First list entry must trim to 2 lines with full tooltip: trimmed={first.IsTrimmed}, lines={first.TextLayout.TextLines.Count}");
            Require(multiLine.IsTrimmed && multiLine.Text!.EndsWith('\u2026') && multiLine.FullText.Contains("Fourth line", StringComparison.Ordinal) &&
                ToolTip.GetTip(multiLine) as string == multiLine.FullText,
                "An explicit multi-line string shows a trailing ellipsis when collapsed and keeps all lines in FullText and tooltip.");

            // Clicking an entry expands it in place; clicking again collapses it back.
            var collapsedHeight = first.Bounds.Height;
            PointerClick(window, first);
            Require(first.IsExpanded && first.MaxLines == 0 && first.TextLayout.TextLines.Count > 2 && first.Bounds.Height > collapsedHeight,
                $"Clicking a trimmed entry expands it: expanded={first.IsExpanded}, lines={first.TextLayout.TextLines.Count}, before={collapsedHeight}, after={first.Bounds.Height}");
            Require(!entriesBefore[2].IsExpanded, "Expanding one entry leaves sibling entries collapsed.");
            PointerClick(window, first);
            Require(!first.IsExpanded && first.MaxLines == 2 && first.TextLayout.TextLines.Count <= 2 && Math.Abs(first.Bounds.Height - collapsedHeight) < 1,
                "Clicking an expanded entry collapses it back to 2 lines.");

            // Clicking an explicit multi-line entry shows all lines with no synthetic ellipsis, then collapses back.
            multiLine.Toggle();
            Pump(window);
            Require(multiLine.IsExpanded && multiLine.Text == multiLine.FullText && !multiLine.Text!.EndsWith('\u2026'),
                "Expanding a multi-line entry restores its exact original text.");
            multiLine.Toggle();
            Pump(window);
            Require(!multiLine.IsExpanded && multiLine.Text!.EndsWith('\u2026'), "Collapsing restores the ellipsis.");

            // At the narrowest pane (240 px), even a multi-line entry whose first line wraps to two visual lines keeps a visible ellipsis.
            window.Width = 240;
            Pump(window);
            Require(multiLine.TextLayout.TextLines.Count <= 2 && multiLine.Text!.EndsWith('\u2026'),
                "At 240 px a multi-line entry still shows at most 2 lines and ends with an ellipsis: " + multiLine.Text);

            // A first line that wraps onto both lines drops the explicit break, so the ellipsis still shows.
            var wrapped = new TrimmedText("Rule 99: a first line long enough to wrap onto a second line in a narrow pane with no room left\nSecond line\nThird line");
            var wrapWindow = new Window { Width = 240, Height = 200, Content = wrapped };
            wrapWindow.Show();
            try
            {
                Pump(wrapWindow);
                Require(wrapped.TextLayout.TextLines.Count == 2 && wrapped.Text!.EndsWith('\u2026') && (wrapped.TextLayout.TextLines[^1].HasCollapsed || !wrapped.Text.Contains('\n')) && wrapped.IsTrimmed && wrapped.FullText.Contains("Third line", StringComparison.Ordinal),
                    $"A first line that wraps past both lines shows an ellipsis and keeps the full text: lines={wrapped.TextLayout.TextLines.Count}, text={wrapped.Text}");
            }
            finally { wrapWindow.Close(); }
            window.Width = 330;
            Pump(window);
            Require(multiLine.Text!.Contains('\n') && multiLine.Text.EndsWith('\u2026'),
                $"Widening back to 330 px restores the second line with its ellipsis (window={window.Bounds.Width}, text={multiLine.Bounds.Width}, value={multiLine.Text}).");

            // Clicking "Show 20 more" lazily builds the hidden 20 entries and flips to "Show less"; clicking again collapses back to 5.
            Click(listToggle);
            Pump(window);
            var entriesExpanded = All(envRow).OfType<TrimmedText>().ToArray();
            Require(entriesExpanded.Length == 25 && Texts(listToggle).Single() == "Show less" &&
                entriesExpanded[24].IsTrimmed && entriesExpanded[24].FullText.StartsWith("Rule 25:", StringComparison.Ordinal),
                $"Expanding the list reveals all 25 entries, each trimmed: count={entriesExpanded.Length}, label={Texts(listToggle).Single()}");
            Click(listToggle);
            Pump(window);
            Require(All(envRow).OfType<TrimmedText>().Count() == ScopedSetting.MaxCollapsedItems && Texts(listToggle).Single() == "Show 20 more",
                "Collapsing the list returns to 5 visible entries and restores Show 20 more.");

            // Editing, copying and filtering keep all 25 entries in full.
            Click(All(envRow).OfType<Button>().Single(button => button.Name == "ClaudeSettingEditList"));
            Menu(envRow, "SettingCopyValue");
            Require(host.Composed.Last().Key == "autoMode.environment" && host.Composed.Last().Value?.GetArrayLength() == 25 &&
                host.Composed.Last().Value?[24].GetString()?.StartsWith("Rule 25:", StringComparison.Ordinal) == true &&
                host.Copied.Last().Contains("Rule 25:", StringComparison.Ordinal),
                "Editing and copying keep all 25 entries and their full untrimmed text.");

            // Long editable single string: trimmed to 2 lines with "Show more" / "Show less"; short scalar has no toggle.
            var helperRow = Line(view, "apiKeyHelper");
            var helperText = All(helperRow).OfType<TextBlock>().Single(text => text.Name == "ClaudeSettingValueLink");
            var helperChange = All(helperRow).OfType<Button>().Single(button => button.Name == "ClaudeSettingChange");
            var helperToggle = All(helperRow).OfType<Button>().Single(button => button.Name == "SettingValueToggle");
            Require(helperText.MaxLines == 2 && helperText.TextLayout.TextLines.Count <= 2 && Texts(helperToggle).Single() == "Show more" &&
                (ToolTip.GetTip(helperChange) as string)?.Contains("--audit-tag workspace-preview", StringComparison.Ordinal) == true,
                "A long editable string trims to 2 lines, offers Show more, and keeps the full value in its tooltip.");
            Click(helperToggle);
            Pump(window);
            Require(helperText.MaxLines == 0 && helperText.TextLayout.TextLines.Count > 2 && Texts(helperToggle).Single() == "Show less",
                "Show more expands the long editable string in place.");
            Click(helperToggle);
            Pump(window);
            Require(helperText.MaxLines == 2 && helperText.TextLayout.TextLines.Count <= 2 && Texts(helperToggle).Single() == "Show more",
                "Show less collapses the long editable string back to 2 lines.");
            Click(helperChange);
            Menu(helperRow, "SettingCopyValue");
            Require(host.Composed.Last().Value?.GetString()?.EndsWith("--audit-tag workspace-preview", StringComparison.Ordinal) == true &&
                host.Copied.Last().Contains("--audit-tag workspace-preview", StringComparison.Ordinal),
                "Editing and copying a trimmed single string keep its full text.");
            var shortRow = Line(view, "effortLevel");
            Require(!All(shortRow).OfType<Button>().Any(button => button.Name == "SettingValueToggle"),
                "A short editable string does not allocate or show a Show more toggle.");

            // Nested objects and nested lists: lazily folded at every level.
            var nestedRow = Line(view, "zzSampleNested");
            var nestedToggles = All(nestedRow).OfType<Button>().Where(button => button.Name == "SettingListToggle").ToArray();
            var toggleLabels = nestedToggles.Select(button => Texts(button).Single()).ToArray();
            Require(toggleLabels.SequenceEqual(["Show 3 more", "Show 2 more", "Show 4 more"]),
                "Nested object (8 -> 3 more), nested list (7 -> 2 more) and outer object (9 -> 4 more) each fold after 5 entries: " + string.Join(", ", toggleLabels));
            Require(!Texts(nestedRow).Contains("subKey08") && !Texts(nestedRow).Contains("epsilon"),
                "Hidden properties of both the outer and nested objects are not built before expansion.");
            Click(nestedToggles[0]); // Expand inner nested object
            Click(nestedToggles[2]); // Expand outer object
            Pump(window);
            Require(Texts(nestedRow).Contains("subKey08") && Texts(nestedRow).Contains("epsilon"),
                "Expanding the nested and outer objects builds and shows their hidden properties.");
            Click(nestedToggles[0]);
            Click(nestedToggles[2]);
            Pump(window);
            Require(!Texts(nestedRow).Contains("subKey08") && !Texts(nestedRow).Contains("epsilon"),
                "Collapsing them hides the extra properties again.");

            // Filtering still matches text in hidden entries.
            var filter = All(view).OfType<TextBox>().Single(box => box.Name == "ClaudeSettingFilter");
            Type(filter, "alpha-25");
            Require(All(view).Where(control => control.Name == "ClaudeSetting").Select(control => (string)control.Tag!).SequenceEqual(["autoMode.environment"]),
                "Filtering finds a row by text inside its hidden list entries.");
        }
        finally { window.Close(); }

        // 2. Disposed JsonDocument safety: lazy expansion still works after the caller disposes JsonDocument.
        Control lazyView;
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(SampleEnvironmentEntries())))
            lazyView = ScopedSetting.ValueView(doc.RootElement);
        var lazyToggle = All(lazyView).OfType<Button>().Single(button => button.Name == "SettingListToggle");
        Require(All(lazyView).OfType<TrimmedText>().Count() == 5, "Only 5 entries exist before expansion.");
        Click(lazyToggle);
        Require(All(lazyView).OfType<TrimmedText>().Count() == 25, "Expanding after JsonDocument disposal succeeds and reveals all 25 entries.");

        // 3. Shared control parity in Codex, Pi and AgentSettingsList (used by omp and ACP).
        var codexList = SampleEnvironmentEntries().Take(12).ToArray();
        var codexLongString = "Synthetic Codex instruction path /workspace/fixtures/long-path/segment-one/segment-two/segment-three/segment-four/instructions.md";
        var codexView = CodexSettingsSurface.Create(true,
        [
            new("sandbox_workspace_write.writable_roots", ["sandbox_workspace_write", "writable_roots"], J(JsonSerializer.Serialize(codexList)), CodexScope.User, Home + "/.codex/config.toml", []),
            new("model_instructions_file", ["model_instructions_file"], J(JsonSerializer.Serialize(codexLongString)), CodexScope.User, Home + "/.codex/config.toml", [])
        ], (_, _, _) => { }, _ => { });
        var codexWindow = new Window
        {
            Width = 330,
            Height = 800,
            Content = new ScrollViewer { Content = codexView, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled }
        };
        codexWindow.Show();
        try
        {
            Pump(codexWindow);
            var listRow = Line(codexView, "sandbox_workspace_write.writable_roots");
            var listToggle = All(listRow).OfType<Button>().Single(button => button.Name == "SettingListToggle");
            Require(All(listRow).OfType<TrimmedText>().Count() == 5 && Texts(listToggle).Single() == "Show 7 more" &&
                All(listRow).OfType<Button>().Any(button => button.Name == "CodexSettingEditList"),
                "Codex trims editable lists with the shared control (5 shown + Show 7 more) and offers Edit like Claude Code.");
            Click(listToggle);
            Pump(codexWindow);
            Require(All(listRow).OfType<TrimmedText>().Count() == 12 && Texts(listToggle).Single() == "Show less",
                "Expanding a Codex list shows all 12 entries.");
            var strRow = Line(codexView, "model_instructions_file");
            var strToggle = All(strRow).OfType<Button>().Single(button => button.Name == "SettingValueToggle");
            Require(Texts(strToggle).Single() == "Show more", "Codex trims long editable single strings with Show more.");
        }
        finally { codexWindow.Close(); }

        // Pi: host keeps full JSON (no 120-char truncation) and UI renders via shared ValueView.
        var piDir = Path.Combine(CheckRoot.Root, "pi-long-settings");
        var piAgent = Path.Combine(piDir, "agent");
        var piWork = Path.Combine(piDir, "work");
        Directory.CreateDirectory(piAgent);
        Directory.CreateDirectory(piWork);
        var piEntries = SampleEnvironmentEntries().Take(8).ToArray();
        File.WriteAllText(Path.Combine(piAgent, "settings.json"), JsonSerializer.Serialize(new Dictionary<string, object> { ["sampleList"] = piEntries }));
        var piRead = Tereditor.Plugins.Pi.Host.PiConfigReader.Read(new(piAgent, piDir, piWork), [], false);
        var piRaw = piRead.Settings.Single(setting => setting.Key == "sampleList").Value;
        Require(piRaw.Contains("Rule 08:", StringComparison.Ordinal) && !piRaw.EndsWith('\u2026'),
            "PiConfigReader keeps the full JSON value so the UI can trim, expand and copy it whole.");
        var piCopied = new List<string>();
        var piList = new Tereditor.Plugins.Pi.UI.PiConfigPanel(null!, "workspace").SettingsSurface(piRead);
        var piRow = All(piList).Single(control => control.Name == "PiConfigSetting" && Equals(control.Tag, "sampleList"));
        var piToggle = All(piRow).OfType<Button>().Single(button => button.Name == "SettingListToggle");
        Require(All(piRow).OfType<TrimmedText>().Count() == 5 && Texts(piToggle).Single() == "Show 3 more",
            "Pi renders JSON list settings through the shared trimmed control.");
        Click(piToggle);
        Require(All(piRow).OfType<TrimmedText>().Count() == 8 && Texts(piToggle).Single() == "Show less",
            "Expanding a Pi list shows all 8 entries.");

        // AgentSettingsList (shared by omp and ACP): long plain strings use TrimmedText.
        var sharedList = new Tereditor.Plugins.Agent.UI.AgentSettingsList("Sample", "Intro", piCopied.Add);
        var longPlain = "First synthetic sentence explaining a long setting value in an ACP or omp pane.\nSecond line of detail.\nThird line that triggers trimming.";
        sharedList.Show([Tereditor.Plugins.Agent.UI.AgentSettingsList.Entry("sampleKey", "Sample", longPlain)]);
        var sharedRow = All(sharedList).Single(control => control.Name == "SampleSetting");
        var sharedText = All(sharedRow).OfType<TrimmedText>().Single();
        Require(sharedText.IsTrimmed && sharedText.Text!.EndsWith('\u2026') && ToolTip.GetTip(sharedText) as string == longPlain,
            "AgentSettingsList trims long strings with TrimmedText and preserves the full tooltip.");
        Menu(sharedRow, "SettingCopyValue");
        Require(piCopied.Single() == longPlain, "Copying from AgentSettingsList copies the full untrimmed text.");
        sharedText.Toggle();
        Require(sharedText.IsExpanded && sharedText.Text == longPlain, "Clicking expands the AgentSettingsList entry to full text.");
    }

    private static void Renders(string pane, Func<Control> build)
    {
        var original = Ui.Theme;
        try
        {
            foreach (var theme in new[] { "light", "dark" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                foreach (var (label, width) in new[] { ("narrowest", 240d), ("narrow", 330d), ("wide", 760d) })
                {
                    var view = build();
                    var window = new Window
                    {
                        Width = width,
                        Height = 2600,
                        Background = Ui.Terminal,
                        RequestedThemeVariant = theme == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark,
                        Content = new ScrollViewer { Content = view }
                    };
                    window.Show();
                    Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    // Fit the picture to what the pane draws, so a long list is not cut and a short one has no empty tail.
                    view.Measure(new Size(width, double.PositiveInfinity));
                    window.Height = Math.Max(200, view.DesiredSize.Height + 8);
                    Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs();
                    using (var frame = window.CaptureRenderedFrame())
                    {
                        Require(frame is not null, $"The {pane} settings did not render.");
                        var path = CheckRoot.Artifact("setting-words", $"{pane}-{label}-{theme}.png");
                        frame!.Save(path, PngBitmapEncoderOptions.Default);
                        Console.WriteLine("RENDER " + path);
                    }
                    window.Close();
                }
            }
        }
        finally { Ui.Apply(original); }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}