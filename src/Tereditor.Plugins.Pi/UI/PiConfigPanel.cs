using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Pi.UI;

/// <summary>
/// The Pi pane of a workspace, in the shared layout: Context (the instruction files a new session loads), Settings (trust and settings keys),
/// Capabilities (MCP servers, packages, skills, extensions, prompt templates, the open chat's commands) and Account (model provider, trust and version). It reads through the host and changes only
/// packages, through `pi install` and `pi remove`, each after the shared confirmation (<see cref="AgentConfirm"/>).
/// </summary>
internal sealed class PiConfigPanel : AgentConfigPane
{
    private enum Surface { Context, Settings, Capabilities, Account }

    private readonly IPluginUIContext context;
    private readonly StackPanel notices = new();
    private readonly ContentControl body = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private Surface surface = Surface.Context;
    private PiConfigSnapshot? snapshot;
    private PiStatus? status;
    private string error = "";
    private bool changing;
    private const string PackagePrefix = "PiPackage";

    private static readonly AgentInstallWords InstallWords = new(PackagePrefix, "Add a package", "npm:@scope/package, git:github.com/user/repo or ./folder", "Package source",
        "Installs with pi install. Without Project settings, the package goes to your user settings. Start a new Pi session to load a change.");

    // Kept across renders: a chat's change redraws the tab while the user types in the filter or a change runs.
    private readonly AgentChangeStatus packageStatus;
    private readonly AgentSettingsList settingsList;
    private readonly AgentSessionHeading heading;
    // What the add dialog starts with: the source of an install that was canceled or failed, and where it was to go.
    private string typedSource = "";
    private bool typedLocal;

    // Early support covers all of Pi, so the badge sits above every tab with its tip, as on omp's pane; the pane's agent picker names Pi.
    public PiConfigPanel(IPluginUIContext context, string workspaceId)
        : base(workspaceId, "Pi", "Pi", badgeTip: "Early support: chat, terminal, MCP, packages and context files work. Deeper integration is still to come.")
    {
        this.context = context;
        heading = new AgentSessionHeading(context, workspaceId, "PiConfigScope", "Pi", "Showing what a new Pi session here would load", AgentContextList.OpenHint,
            tab => tab.Agent?.Kind == PiManifest.Id, new PluginChatClient(context), PiChat.Agent.Scheme);
        Name = "PiConfigPanel";
        SetDock(notices, Dock.Top);
        Children.Add(notices);
        Children.Add(new ScrollViewer { Name = "PiConfigBody", Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        settingsList = new AgentSettingsList("PiConfig", "", text => context.CopyText(text, "Copied"));
        packageStatus = new AgentChangeStatus(PackagePrefix, () => _ = Task.Run(async () =>
        {
            try { await context.RequestAsync(PiContract.CancelPackageChange, new PiNoParams()); }
            catch (Exception failed) when (failed is not OperationCanceledException) { }
        }));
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
        heading.Retarget(WorkspaceId);
        packageStatus.Show("", ok: true);
        Render();
    }

    // The version probe runs pi, so a chat's change asks for it only while no version is known.
    private void Load(bool readVersion = true)
    {
        var mine = NextRead();
        var id = WorkspaceId;
        readVersion |= status is null;
        Reading = true;
        _ = Task.Run(async () =>
        {
            PiConfigSnapshot? read = null;
            PiStatus? version = null;
            string failure = "";
            try
            {
                try { read = await context.RequestAsync(PiContract.Config, new PiConfigParams(id)); }
                catch (Exception failed) when (failed is not OperationCanceledException) { failure = "Couldn't read Pi's configuration: " + failed.Message; }
                try { if (readVersion) version = await context.RequestAsync(PiContract.Status, new PiNoParams()); }
                catch (Exception failed) when (failed is not OperationCanceledException) { }
            }
            finally
            {
                // Also after a canceled read, which leaves what is shown and only stops the reload button.
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsCurrent(mine)) return;
                    Reading = false;
                    snapshot = read ?? snapshot;
                    status = version ?? status;
                    error = failure;
                    Render();
                });
            }
        });
    }

    /// <summary>The command a package change runs, as the confirmation shows it.</summary>
    public static string CommandLine(string verb, string source, bool local) => PiPackageSources.CommandLine(verb, source, local);

    // Why changes cannot run from this host: a Pi inside the browser tab has no package manager to run.
    private string Blocked() => status?.NoTerminal is { Length: > 0 } ? "Packages can be changed only from a Pi that runs on this computer." : "";

    private string SettingsFile(PiConfigSnapshot current, bool local) =>
        local ? System.IO.Path.Combine(current.Cwd, ".pi", "settings.json") : System.IO.Path.Combine(current.AgentDir, "settings.json");

    private static string? SourceProblem(string source) => PiPackageSources.Valid(source) ? null
        : source.Length == 0 ? "Type where the package comes from first."
        : "Pi would read this as an option or cannot take it as one word. Type one source, such as npm:@scope/package, git:github.com/user/repo or a folder path, without blanks.";

    // The add dialog, then the confirmation: it names the source and the scope the dialog gave, and the host gets exactly those.
    private async Task InstallAsync()
    {
        if (changing || snapshot is not { } shown || TopLevel.GetTopLevel(this) is not Window owner) return;
        var workspace = WorkspaceId;
        var project = new CheckBox { Name = "PiPackageLocal", Content = "Project settings", IsChecked = typedLocal };
        ToolTip.SetTip(project, "Adds -l: the package goes to the project's .pi/settings.json");
        if (await AgentInstallDialog.ShowAsync(owner, InstallWords, typedSource, SourceProblem, project) is not { } source) return;
        var local = project.IsChecked == true;
        (typedSource, typedLocal) = (source, local);
        var confirmed = await AgentConfirm.ShowAsync(owner, "Install this Pi package?",
            "Pi downloads the package, or reads the folder, and runs its code on this computer: npm or git installs it, then every new Pi session loads its extensions, skills and prompts. Install only packages you trust.",
            [("Source", source), ("Runs", CommandLine("install", source, local)), ("Settings", SettingsFile(shown, local))],
            "Install", "PiInstallDialog");
        if (confirmed && workspace == WorkspaceId) Change(install: true, source, local, $"Installing {source}…");
    }

    private async Task AddSkillAsync()
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var workspace = WorkspaceId;
        if (await AgentSkillDialog.ShowAsync(context, owner, workspace, PiManifest.Id) && workspace == WorkspaceId) Load(readVersion: false);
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
        packageStatus.Show(progress, ok: true);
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
                if (answer.Ok && install) (typedSource, typedLocal) = ("", false);
                if (id != WorkspaceId) { Render(); return; }
                packageStatus.Show(answer.Ok ? answer.Output + "\nStart a new Pi session to load the change." : answer.Output, answer.Ok);
                Load();
            });
        });
    }

    public override void Focus(TabRef? tab) => heading.Focus(tab);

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
        packageStatus.SetChanging(changing);
        body.Content = snapshot is null
            ? AgentCapabilities.Line(error.Length > 0 ? "Couldn't read Pi's configuration." : "Reading Pi's configuration…", "PiConfigReading")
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
        (heading.Parent as Panel)?.Children.Remove(heading);
        list.Children.Add(heading);
        // The same heading and rows as every agent's Context tab. Pi measures no tokens, so the heading has no total.
        var instructions = Items(current, PiConfigKinds.Context);
        if (instructions.Count == 0) list.Children.Add(AgentContextList.Empty("No instruction files reach this workspace.", "PiContextNone"));
        else
        {
            list.Children.Add(AgentContextList.Heading(null, ContextNames));
            foreach (var item in instructions) list.Children.Add(ItemRow(item));
        }
        return list;
    }

    internal Control SettingsSurface(PiConfigSnapshot current)
    {
        settingsList.Intro = $"Project trust: {current.Trust}. Pi loads project extensions, skills, prompts, MCP servers and settings only after you trust the project with /trust. "
            + "Change the settings below with /settings in a Pi chat. tereditor's own Pi settings are in Settings, Pi.";
        settingsList.Show([.. current.Settings.Select(setting =>
        {
            // No hand-written titles for Pi's keys: the exact key is the heading.
            var path = SettingsFile(current, setting.Scope == PiScopes.Project);
            var description = setting.Loaded ? null : "Not loaded until the project is trusted.";
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(setting.Value);
                var root = json.RootElement;
                return new SettingEntry(setting.Key, ScopedSetting.ValueView(root), new(setting.Scope, path))
                {
                    ValueBelow = ScopedSetting.IsMultiline(root),
                    RawValue = setting.Value,
                    Words = SettingWords.Plain(root),
                    Description = description,
                    OnOpen = file => OpenFile(context, file)
                };
            }
            catch (System.Text.Json.JsonException)
            {
                return AgentSettingsList.Entry(setting.Key, null, setting.Value, setting.Scope, path) with
                {
                    RawValue = setting.Value,
                    Description = description,
                    OnOpen = file => OpenFile(context, file)
                };
            }
        })]);
        return settingsList;
    }

    internal Control CapabilitiesSurface(PiConfigSnapshot current)
    {
        var list = new StackPanel { Name = "PiCapabilities" };
        list.Children.Add(AgentCapabilities.Header("Pi", PackagePrefix, new AgentAddItem("package", "Package…", () => _ = InstallAsync(), () => !changing && Blocked().Length == 0), AgentSkillDialog.AddItem(() => _ = AddSkillAsync())));
        list.Children.Add(new TereditorToolsView(context, () => WorkspaceId, TereditorToolsState.Provided, agentName: "Pi"));
        (packageStatus.Parent as Panel)?.Children.Remove(packageStatus);
        list.Children.Add(packageStatus);
        if (Blocked() is { Length: > 0 } blocked) list.Children.Add(Notice(blocked, Ui.Danger, "PiPackagesBlocked"));
        var sections = new StackPanel();
        AgentCapabilities.Fill(sections, "PiCapabilities",
            Section("MCP servers", PiConfigKinds.Mcp), AgentCapabilities.Section("Packages", Items(current, PiConfigKinds.Package).Select(Package), PackagePrefix),
            Section("Skills", PiConfigKinds.Skill), Section("Extensions", PiConfigKinds.Extension), Section("Prompt templates", PiConfigKinds.Prompt),
            AgentCapabilities.Section("Commands", current.Commands.OrderBy(command => command.Source, StringComparer.Ordinal).ThenBy(command => command.Name, StringComparer.Ordinal)
                .Select(command => new AgentCapabilityItem
                {
                    Id = command.Name,
                    Name = "/" + command.Name,
                    Chips = command.Source.Length > 0 ? [(command.Source, "PiSourceChip")] : [],
                    Description = command.Description
                }), "PiCommand"));
        list.Children.Add(sections);
        if (!current.ChatOpen) list.Children.Add(AgentCapabilities.Hint("Open a Pi chat in this workspace to list its commands.", "PiCommandsHint"));
        else if (current.Commands.Count == 0) list.Children.Add(AgentCapabilities.Hint("This Pi reports no commands.", "PiCommandsHint"));
        list.Children.Add(AgentCapabilities.Hint("Changes act on Pi's settings files, the ones tereditor starts Pi with.", "PiPackagesWhere"));
        list.Children.Add(new PathText { Name = "PiAgentFolder", Prefix = "Agent folder: ", Path = ScopedSetting.AbbreviateHomePath(current.AgentDir), Foreground = Ui.Hint, Margin = new Thickness(8, 4) });
        return list;

        StackPanel? Section(string title, string kind) => AgentCapabilities.Section(title, Items(current, kind).Select(Item), "PiResource");
    }

    // Something a session finds in a file: Pi has no switch for one of them, so its row has no menu.
    private AgentCapabilityItem Item(PiConfigItem item) => new()
    {
        Id = item.Kind + ":" + item.Name,
        Name = item.Name,
        Scope = item.Scope,
        Enabled = item.Loaded,
        Path = item.Path,
        OpenPath = path => OpenFile(context, path),
        Description = item.Detail
    };

    // A package of an untrusted project is listed but off: Pi does not load it until the project is trusted.
    private AgentCapabilityItem Package(PiConfigItem item) => Item(item) with
    {
        Id = item.Name,
        Remove = ("Remove…", () => _ = RemoveAsync(item), !changing && Blocked().Length == 0)
    };

    // The chat header shows the model and thinking level, so this pane leaves them out.
    internal static Control AccountSurface(PiConfigSnapshot current, PiStatus? status)
    {
        // The same version row and missing state as omp's Account tab.
        var managed = status?.Source == PiSources.Managed;
        var program = Account.Section("Pi CLI");
        if (status is null or { Installed: true })
        {
            var version = Account.Row("Version", status is null ? "Reading…" : status.Version is { Length: > 0 } found ? Account.Version(found, managed) : "Unknown");
            version.Name = "PiVersion";
            program.Children.Add(version);
        }
        else
        {
            var missing = new StackPanel { Name = "PiMissing", Spacing = 4 };
            var text = Ui.Note(Account.Missing("Pi", managed, status.Installing, status.Progress, status.Error, status.Detail), Ui.Danger, 13);
            text.Name = "PiMissingText";
            missing.Children.Add(text);
            missing.Children.Add(Ui.Note(Account.MissingNote("pi", managed), Ui.Muted, 12));
            if (!managed)
            {
                var link = Ui.WebLink("Install from GitHub", () => TopLevel.GetTopLevel(program)?.Launcher.LaunchUriAsync(new Uri(PiLaunch.InstallUrl)));
                link.Name = "PiInstall";
                missing.Children.Add(link);
            }
            program.Children.Add(missing);
        }
        var trust = Account.Row("Project trust", current.Trust);
        trust.Name = "PiAccountTrust";
        return Account.Surface(
            Account.Section("Account", current.Provider is { } provider ? Account.Provider(provider, "Pi") : null, trust, Ui.Note("Set the trust with /trust in a Pi chat.", Ui.Hint, 12)),
            program);
    }

    private static readonly AgentContextNames ContextNames = new() { Scope = "PiScopeChip", Source = "SourcePath", Total = "PiContextTotal", Heading = "PiContextHeading" };

    private Control ItemRow(PiConfigItem item) => AgentContextList.FileRow(new AgentContextFile
    {
        Label = item.Name,
        Path = item.Path,
        Scope = item.Scope,
        Open = path => OpenFile(context, path),
        Dimmed = !item.Loaded,
        Below = item.Detail.Length > 0 ? [Ui.Text(item.Detail, Ui.Hint, 12)] : [],
        RowName = "PiConfigItem",
        RowTag = item.Kind,
        Names = ContextNames
    });

    private static IReadOnlyList<PiConfigItem> Items(PiConfigSnapshot current, string kind) => current.Items.Where(item => item.Kind == kind).ToArray();

    private static TextBlock Notice(string text, Avalonia.Media.IBrush color, string name)
    {
        var block = Ui.Text(text, color, 13);
        block.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        block.Margin = new Thickness(8, 4);
        block.Name = name;
        return block;
    }
}