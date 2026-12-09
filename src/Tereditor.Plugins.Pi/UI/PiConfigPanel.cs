using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Pi.UI;

/// <summary>
/// The Pi pane of a workspace, shaped like omp's: Context (what a new session loads), Settings (settings keys), Capabilities (packages, the open
/// chat's commands and the form that adds a package) and Account (model provider, version and trust). It reads through the host and changes only
/// packages, through `pi install` and `pi remove`, each after the shared confirmation (<see cref="AgentConfirm"/>).
/// </summary>
internal sealed class PiConfigPanel : AgentConfigPane
{
    private enum Surface { Context, Settings, Capabilities, Account }

    private readonly IPluginUIContext context;
    private readonly StackPanel scopeBlock = new() { Name = "PiConfigScope", Margin = new Thickness(8, 0, 8, 4) };
    private readonly StackPanel notices = new();
    private readonly ContentControl body = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private Surface surface = Surface.Context;
    private PiConfigSnapshot? snapshot;
    private PiStatus? status;
    private string error = "";
    private bool changing;
    // Kept across renders: a chat's change redraws the tab while the user types or a change runs.
    private readonly AgentInstallForm packageForm;
    private readonly CheckBox packageLocal = new() { Name = "PiPackageLocal", Content = "Project settings" };

    // Early support covers all of Pi, so the badge sits above every tab with its tip, as on omp's pane; the pane's agent picker names Pi.
    public PiConfigPanel(IPluginUIContext context, string workspaceId)
        : base(workspaceId, "Pi", "Pi", badgeTip: "Early support: chat, terminal, MCP, packages and context files work; deeper integration is still to come.")
    {
        this.context = context;
        Name = "PiConfigPanel";
        var hint = Ui.Text("Click a file path to open it", Ui.Hint, 12);
        scopeBlock.Children.Add(Ui.Note("Showing what a new Pi session here would load", Ui.Muted, 13));
        scopeBlock.Children.Add(hint);
        SetDock(scopeBlock, Dock.Top);
        Children.Add(scopeBlock);
        SetDock(notices, Dock.Top);
        Children.Add(notices);
        Children.Add(new ScrollViewer { Name = "PiConfigBody", Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        packageForm = new AgentInstallForm("PiPackage", "ADD A PACKAGE", "npm:@scope/package, git:github.com/user/repo or ./folder", "Package source",
            "Installs with pi install. Without Project settings, the package goes to your user settings. Start a new Pi session to load a change.");
        ToolTip.SetTip(packageLocal, "Adds -l: the package goes to the project's .pi/settings.json");
        packageForm.AddOption(packageLocal);
        packageForm.InstallClicked += () => _ = InstallAsync();
        packageForm.CancelClicked += () => _ = Task.Run(async () =>
        {
            try { await context.RequestAsync(PiContract.CancelPackageChange, new PiNoParams()); }
            catch (Exception failed) when (failed is not OperationCanceledException) { }
        });
    }

    // A chat that opens, lists its commands or ends changes what the pane shows.
    protected override IDisposable Watch() => context.Subscribe(PiContract.ConfigChange, change => Dispatcher.UIThread.Post(() =>
    {
        if (change.WorkspaceId == WorkspaceId) Load(readVersion: false);
    }));

    protected override void Reload() => Load();

    protected override void Forget()
    {
        snapshot = null; error = "";
        packageForm.ShowResult("", ok: true);
        Render();
    }

    // The version probe runs pi, so a chat's change asks for it only while no version is known.
    private void Load(bool readVersion = true)
    {
        var mine = NextRead();
        var id = WorkspaceId;
        readVersion |= status is null;
        _ = Task.Run(async () =>
        {
            PiConfigSnapshot? read = null;
            PiStatus? version = null;
            string failure = "";
            try { read = await context.RequestAsync(PiContract.Config, new PiConfigParams(id)); }
            catch (Exception failed) when (failed is not OperationCanceledException) { failure = "Couldn't read Pi's configuration: " + failed.Message; }
            try { if (readVersion) version = await context.RequestAsync(PiContract.Status, new PiNoParams()); }
            catch (Exception failed) when (failed is not OperationCanceledException) { }
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsCurrent(mine)) return;
                snapshot = read ?? snapshot;
                status = version ?? status;
                error = failure;
                Render();
            });
        });
    }

    /// <summary>The command a package change runs, as the confirmation shows it.</summary>
    public static string CommandLine(string verb, string source, bool local) => PiPackageSources.CommandLine(verb, source, local);

    // Why changes cannot run from this host: a Pi inside the browser tab has no package manager to run.
    private string Blocked() => status?.NoTerminal is { Length: > 0 } ? "Packages can be changed only from a Pi that runs on this computer." : "";

    private string SettingsFile(PiConfigSnapshot current, bool local) =>
        local ? System.IO.Path.Combine(current.Cwd, ".pi", "settings.json") : System.IO.Path.Combine(current.AgentDir, "settings.json");

    // The source and the scope are read once, at the click: the confirmation names them and the host gets exactly those.
    private async Task InstallAsync()
    {
        if (changing || snapshot is not { } shown) return;
        var source = packageForm.Source;
        var local = packageLocal.IsChecked == true;
        if (!PiPackageSources.Valid(source))
        {
            packageForm.ShowResult(source.Length == 0 ? "Type where the package comes from first."
                : "Pi would read this as an option or cannot take it as one word. Type one source, such as npm:@scope/package, git:github.com/user/repo or a folder path, without blanks.", ok: false);
            return;
        }
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var confirmed = await AgentConfirm.ShowAsync(owner, "Install this Pi package?",
            "Pi downloads the package, or reads the folder, and runs its code on this computer: npm or git installs it, then every new Pi session loads its extensions, skills and prompts. Install only packages you trust.",
            [("Source", source), ("Runs", CommandLine("install", source, local)), ("Settings", SettingsFile(shown, local))],
            "Install", "PiInstallDialog");
        if (confirmed) Change(install: true, source, local, $"Installing {source}…");
    }

    private async Task RemoveAsync(PiConfigItem item)
    {
        if (changing || snapshot is not { } shown || TopLevel.GetTopLevel(this) is not Window owner) return;
        var local = item.Scope == PiScopes.Project;
        var confirmed = await AgentConfirm.ShowAsync(owner, $"Remove {item.Name}?",
            "Pi removes the package from the settings file. New Pi sessions no longer load it.",
            [("Package", item.Name), ("Runs", CommandLine("remove", item.Name, local)), ("Settings", item.Path.Length > 0 ? item.Path : SettingsFile(shown, local))],
            "Remove", "PiRemoveDialog");
        if (confirmed) Change(install: false, item.Name, local, $"Removing {item.Name}…");
    }

    // Runs on the host, off the UI thread; the result applies only while the pane still shows the same workspace.
    private void Change(bool install, string source, bool local, string progress)
    {
        if (changing) return;
        changing = true;
        packageForm.ShowResult(progress, ok: true);
        Render();
        var id = WorkspaceId;
        _ = Task.Run(async () =>
        {
            PiPackageResult answer;
            try { answer = await context.RequestAsync(install ? PiContract.PackageInstall : PiContract.PackageRemove, new PiPackageParams(id, source, local)); }
            catch (OperationCanceledException) { answer = new(false, "Canceled."); }
            catch (Exception failed) { answer = new(false, "The host could not run the change: " + failed.Message); }
            Dispatcher.UIThread.Post(() =>
            {
                // Not the read counter: a chat's change reads again while pi install runs.
                changing = false;
                if (id != WorkspaceId) { Render(); return; }
                if (answer.Ok && install) packageForm.Source = "";
                packageForm.ShowResult(answer.Ok ? answer.Output + "\nStart a new Pi session to load the change." : answer.Output, answer.Ok);
                Load();
            });
        });
    }

    public override void ShowTab(AgentPaneTab tab)
    {
        var next = (Surface)(int)tab;
        if (next == surface) return;
        surface = next;
        Render();
    }

    private void Render()
    {
        notices.Children.Clear();
        if (error.Length > 0) notices.Children.Add(Notice(error, Ui.Danger, "PiConfigError"));
        packageForm.SetState(changing, Blocked().Length > 0);
        scopeBlock.IsVisible = surface == Surface.Context;
        body.Content = snapshot is null
            ? Padded(Ui.Note(error.Length > 0 ? "Couldn't read Pi's configuration." : "Reading Pi's configuration…", Ui.Muted, 13))
            : surface switch
            {
                Surface.Context => ContextSurface(snapshot),
                Surface.Settings => SettingsSurface(snapshot),
                Surface.Capabilities => CapabilitiesSurface(snapshot),
                _ => AccountSurface(snapshot, status)
            };
    }

    private Control ContextSurface(PiConfigSnapshot current)
    {
        var list = new StackPanel();
        list.Children.Add(TrustLine(current));
        // The same heading and rows as every agent's Context tab. Pi measures no tokens, so the heading has no total.
        var instructions = Items(current, PiConfigKinds.Context);
        if (instructions.Count == 0) list.Children.Add(AgentContextList.Empty("No instruction files reach this workspace.", "PiContextNone"));
        else
        {
            list.Children.Add(AgentContextList.Heading(null, ContextNames));
            foreach (var item in instructions) list.Children.Add(ItemRow(item));
        }
        list.Children.Add(Section("EXTENSIONS", Items(current, PiConfigKinds.Extension).Select(ItemRow).ToList(), "No extensions are found."));
        list.Children.Add(Section("SKILLS", Items(current, PiConfigKinds.Skill).Select(ItemRow).ToList(), "No skills are found."));
        list.Children.Add(Section("PROMPT TEMPLATES", Items(current, PiConfigKinds.Prompt).Select(ItemRow).ToList(), "No prompt templates are found."));
        list.Children.Add(Section("MCP SERVERS", Items(current, PiConfigKinds.Mcp).Select(ItemRow).ToList(), "No MCP servers are configured."));
        return list;
    }

    // Settings groups are 16 apart with 4 inside a group, as in Claude Code's Settings tab. Packages are on the Capabilities tab, as omp's plugins are.
    internal Control SettingsSurface(PiConfigSnapshot current)
    {
        var list = new StackPanel { Spacing = 16 };
        var keys = current.Settings.Select(setting =>
        {
            var line = new DockPanel { Name = "PiConfigSetting", Tag = setting.Key, Margin = new Thickness(8, 4) };
            // The host sends the value as JSON text, cut at 120 characters; a whole value reads in words, a cut one as sent.
            var words = setting.Value;
            try { using var json = System.Text.Json.JsonDocument.Parse(setting.Value); words = SettingWords.Plain(json.RootElement); }
            catch (System.Text.Json.JsonException) { }
            var value = Ui.Text(setting.Loaded ? words : words + " · not loaded until the project is trusted", Ui.Hint, 11);
            value.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
            ToolTip.SetTip(value, setting.Value);
            var column = new StackPanel();
            var title = new WrapPanel { ItemSpacing = 6 };
            // No hand-written titles for Pi's keys: the exact key is the heading.
            var name = Ui.Text(setting.Key, Ui.TextBrush, 12);
            name.FontFamily = Ui.CodeFont;
            ToolTip.SetTip(name, setting.Key);
            title.Children.Add(name);
            title.Children.Add(ScopedSetting.ScopeChip(setting.Scope, "PiScopeChip"));
            column.Children.Add(title);
            column.Children.Add(value);
            line.Children.Add(column);
            return (Control)line;
        }).ToList();
        var section = Section("SETTINGS", keys, "No settings are set.");
        // As on omp's Settings tab: where the rest is changed.
        var elsewhere = Padded(Ui.Note("Change these with /settings in a Pi chat. tereditor's own Pi settings are in Settings, Pi.", Ui.Hint, 12));
        elsewhere.Name = "PiSettingsElsewhere";
        ((Panel)section).Children.Add(elsewhere);
        list.Children.Add(section);
        return list;
    }

    // The same order and parts as omp's tab: the line naming where changes go, the packages, the open chat's commands, then the add form.
    internal Control CapabilitiesSurface(PiConfigSnapshot current)
    {
        var list = new StackPanel { Name = "PiCapabilities", Margin = new Thickness(8, 4), Spacing = 8 };
        list.Children.Add(TereditorToolsRow.Create(TereditorToolsState.Provided));
        var top = new StackPanel { Spacing = 2 };
        var where = Ui.Note("Changes act on Pi's settings files, the ones tereditor starts Pi with.", Ui.Muted, 13);
        where.Name = "PiPackagesWhere";
        top.Children.Add(where);
        var folder = Ui.Text("Agent folder: " + ScopedSetting.AbbreviateHomePath(current.AgentDir), Ui.Hint, 12);
        folder.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(folder, current.AgentDir);
        top.Children.Add(folder);
        list.Children.Add(top);
        if (Blocked() is { Length: > 0 } blocked)
        {
            var line = Ui.Note(blocked, Ui.Danger, 12);
            line.Name = "PiPackagesBlocked";
            list.Children.Add(line);
        }
        var packages = new StackPanel { Spacing = 2 };
        packages.Children.Add(AgentCapabilities.Heading("PACKAGES"));
        var rows = new StackPanel { Name = "PiPackageRows", Spacing = 2 };
        AgentCapabilities.Fill(rows, Items(current, PiConfigKinds.Package).Select(Capability), "PiPackage", "No packages are installed.");
        packages.Children.Add(rows);
        list.Children.Add(packages);
        var commands = new StackPanel { Spacing = 2 };
        commands.Children.Add(AgentCapabilities.Heading("COMMANDS"));
        if (!current.ChatOpen) commands.Children.Add(Ui.Note("Open a Pi chat in this workspace to list its commands.", Ui.Muted, 13));
        else if (current.Commands.Count == 0) commands.Children.Add(Ui.Note("This Pi reports no commands.", Ui.Muted, 13));
        foreach (var command in current.Commands.OrderBy(command => command.Source, StringComparer.Ordinal).ThenBy(command => command.Name, StringComparer.Ordinal))
        {
            var line = new StackPanel { Name = "PiCommand", Margin = new Thickness(0, 2) };
            var title = new WrapPanel { ItemSpacing = 6 };
            title.Children.Add(Ui.Text("/" + command.Name, Ui.TextBrush, 13));
            if (command.Source.Length > 0) title.Children.Add(ScopedSetting.ScopeChip(command.Source, "PiSourceChip"));
            line.Children.Add(title);
            if (command.Description.Length > 0) line.Children.Add(Ui.Note(command.Description, Ui.Hint, 12));
            commands.Children.Add(line);
        }
        list.Children.Add(commands);
        (packageForm.Parent as Panel)?.Children.Remove(packageForm);
        list.Children.Add(packageForm);
        return list;
    }

    // A package of an untrusted project is listed but off: Pi does not load it until the project is trusted.
    private AgentCapabilityItem Capability(PiConfigItem item) => new()
    {
        Id = item.Name,
        Name = item.Name,
        Scope = item.Scope,
        Enabled = item.Loaded,
        Path = item.Path,
        OpenPath = path => OpenFile(context, path),
        Description = item.Detail,
        Remove = ("Remove…", () => _ = RemoveAsync(item), !changing && Blocked().Length == 0)
    };

    // The chat header shows the model and thinking level, so this pane leaves them out.
    internal static Control AccountSurface(PiConfigSnapshot current, PiStatus? status)
    {
        var list = new StackPanel { Margin = new Thickness(8, 4), Spacing = 4 };
        if (current.Provider is { } provider) list.Children.Add(Account.Provider(provider, "Pi"));
        // The same version line and missing state as omp's Account tab.
        var managed = status?.Source == PiSources.Managed;
        var version = status is null ? "Reading the version…"
            : status.Installed ? (status.Version is { Length: > 0 } found ? Account.Version(found, managed) : "Version unknown")
            : null;
        if (version is not null)
        {
            var versionLine = Ui.Note(version, Ui.Hint, 12);
            versionLine.Name = "PiVersion";
            list.Children.Add(versionLine);
        }
        else
        {
            var missing = new StackPanel { Name = "PiMissing", Spacing = 4 };
            var text = Ui.Note(Account.Missing("Pi", managed, status!.Installing, status.Progress, status.Error, status.Detail), Ui.Danger, 13);
            text.Name = "PiMissingText";
            missing.Children.Add(text);
            missing.Children.Add(Ui.Note(Account.MissingNote("pi", managed), Ui.Muted, 12));
            if (!managed)
            {
                var link = Ui.WebLink("Install from GitHub", () => TopLevel.GetTopLevel(list)?.Launcher.LaunchUriAsync(new Uri(PiLaunch.InstallUrl)));
                link.Name = "PiInstall";
                missing.Children.Add(link);
            }
            list.Children.Add(missing);
        }
        var trust = Ui.Note("Trust: " + current.Trust + " (set with /trust in Pi)", Ui.Hint, 12);
        trust.Name = "PiAccountTrust";
        list.Children.Add(trust);
        return list;
    }

    private Control TrustLine(PiConfigSnapshot current)
    {
        var line = new DockPanel { Name = "PiTrust", Margin = new Thickness(8, 4) };
        var value = Ui.Text(current.Trust, Ui.Muted, 12);
        DockPanel.SetDock(value, Dock.Right);
        line.Children.Add(value);
        line.Children.Add(Ui.Text("Project trust", Ui.TextBrush, 13));
        var column = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        column.Children.Add(line);
        var detail = Ui.Text("Pi loads project extensions, skills, prompts, MCP servers and settings only after you trust the project. Set this with /trust in a Pi chat; tereditor only shows it.", Ui.Hint, 12);
        detail.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        detail.Margin = new Thickness(8, 0, 8, 4);
        column.Children.Add(detail);
        return column;
    }

    private static readonly AgentContextNames ContextNames = new() { Scope = "PiScopeChip", Source = "SourcePath", Total = "PiContextTotal", Heading = "PiContextHeading" };

    private Control ItemRow(PiConfigItem item) => AgentContextList.FileRow(new AgentContextFile
    {
        Label = item.Name,
        Path = item.Path,
        Scope = item.Scope,
        Open = path => OpenFile(context, path),
        Icon = KindIcon(item.Kind),
        Dimmed = !item.Loaded,
        Below = item.Detail.Length > 0 ? [Ui.Text(item.Detail, Ui.Hint, 12)] : [],
        RowName = "PiConfigItem",
        RowTag = item.Kind,
        Names = ContextNames
    });

    private static Control Section(string title, IReadOnlyList<Control> rows, string empty)
    {
        var section = new StackPanel();
        section.Children.Add(Padded(Ui.Text(title, Ui.Hint, 10)));
        if (rows.Count == 0) section.Children.Add(Padded(Ui.Note(empty, Ui.Muted, 13)));
        foreach (var row in rows) section.Children.Add(row);
        return section;
    }

    private static IReadOnlyList<PiConfigItem> Items(PiConfigSnapshot current, string kind) => current.Items.Where(item => item.Kind == kind).ToArray();

    private static string KindIcon(string kind) => kind switch
    {
        PiConfigKinds.Extension => "plug",
        PiConfigKinds.Skill => "sparkling",
        PiConfigKinds.Prompt => "chat",
        PiConfigKinds.Mcp => "server",
        PiConfigKinds.Package => "box",
        _ => "fileText"
    };

    private static TextBlock Notice(string text, Avalonia.Media.IBrush color, string name)
    {
        var block = Ui.Text(text, color, 13);
        block.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        block.Margin = new Thickness(8, 4);
        block.Name = name;
        return block;
    }

    private static Control Padded(Control child)
    {
        child.Margin = new Thickness(8, 4);
        return child;
    }
}