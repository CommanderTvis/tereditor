using System.Globalization;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Omp.UI;

/// <summary>
/// The omp pane of a workspace: the installed version or the missing-binary state with the install link, the model provider, which
/// code intelligence sessions use, the profile note, and the context files omp reads for the workspace with token
/// estimates, imports nested under their importer, and offers to add missing files. All reads run on the host.
/// </summary>
internal sealed partial class OmpPanel : AgentConfigPane
{
    private readonly IPluginUIContext context;
    private readonly OmpPanelFrame frame = new();
    private readonly TextBlock error;
    private readonly StackPanel rows, offers;
    // The Account tab, built once; the reads fill it in.
    private readonly TextBlock missingText = Ui.Note("", Ui.Danger, 13), missingNote = Ui.Note("", Ui.Muted, 12), signInResult = Ui.Note("", Ui.Muted, 12), nothing = Ui.Note("", Ui.Hint, 12);
    private readonly StackPanel missing = new() { Name = "OmpMissing", Spacing = 4, IsVisible = false }, signIn = new() { Name = "OmpSignIn", Spacing = 4, IsVisible = false };
    private readonly ContentControl version = new() { Name = "OmpVersion", HorizontalContentAlignment = HorizontalAlignment.Stretch },
        provider = new() { Name = "OmpProviderHost", HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly Button install, importSignIn;
    private readonly AgentSessionHeading heading;
    private readonly AgentSettingsList settingsList = new("Omp", "omp has no other settings here. Change these in Settings, omp.");
    private bool installed, importing;
    // What the rows and offers last drawn were built from: an identical snapshot (every refresh, settings change and
    // re-attach asks again) leaves the controls, and the reader's place among them, alone.
    private string? rowsKey, offersKey;

    private static string CodeIntelligence(OmpSettings settings) => settings.OwnCodeIntelligence ? "omp's own language servers" : "tereditor's lsp_* tools";

    private static SettingEntry Setting(string key, string title, string value, string name)
    {
        var entry = AgentSettingsList.Entry(key, title, value);
        entry.Value.Name = name;
        return entry;
    }

    public static string? ProfileNote(OmpSettings settings) => settings.Mcp
        ? $"omp runs with its own \"{OmpLaunch.Profile}\" profile and sign-in. Copy your default sign-in on the Account tab or run /login once in a tereditor omp tab."
        : null;

    public OmpPanel(IPluginUIContext context, string workspaceId)
        : base(workspaceId, "Omp", "omp", badgeTip: "Early support: launch, MCP and context files work. Deeper integration is still to come.")
    {
        this.context = context;
        Name = "OmpPanel";
        error = frame.FindControl<TextBlock>("OmpError")!;
        rows = frame.FindControl<StackPanel>("OmpContextRows")!;
        offers = frame.FindControl<StackPanel>("OmpOffers")!;
        heading = new AgentSessionHeading(context, workspaceId, "OmpContextIntro", "omp", "Showing what a new omp session here would load", AgentContextList.OpenHint,
            tab => tab.Agent?.Kind == OmpManifest.Id);
        frame.FindControl<ContentControl>("OmpContextIntroHost")!.Content = heading;
        frame.FindControl<ScrollViewer>("OmpSettingsTab")!.Content = settingsList;

        install = Ui.WebLink("Install from omp.sh", () => TopLevel.GetTopLevel(this)?.Launcher.LaunchUriAsync(new Uri(OmpLaunch.InstallUrl)));
        install.Name = "OmpInstall";
        missingText.Name = "OmpMissingText";
        missingNote.Name = "OmpMissingNote";
        missing.Children.AddRange([missingText, missingNote, install]);
        importSignIn = Ui.Button("Use my omp sign-in in tereditor", () => _ = ImportSignInAsync());
        importSignIn.Name = "OmpImportSignIn";
        importSignIn.HorizontalAlignment = HorizontalAlignment.Left;
        ToolTip.SetTip(importSignIn, "Runs omp auth export into omp --profile tereditor auth import on the host; tereditor never stores the credentials.");
        signInResult.Name = "OmpSignInResult";
        signInResult.IsVisible = false;
        signIn.Children.AddRange([importSignIn, signInResult]);
        nothing.Name = "OmpAccountNothing";
        nothing.Text = "omp keeps its own sign-in. To copy it, turn on Give sessions tereditor's tools in Settings › omp.";
        frame.FindControl<ScrollViewer>("OmpAccountTab")!.Content = Account.Surface(
            Account.Section("Account", provider, signIn, nothing),
            Account.Section("omp CLI", version, missing));
        InitExtensions();
        Children.Add(frame);
    }

    public override void Focus(TabRef? tab) => heading.Focus(tab);

    public override void ShowTab(AgentPaneTab tab)
    {
        foreach (var (page, name) in new[]
        {
            (AgentPaneTab.Context, "OmpContextTab"), (AgentPaneTab.Settings, "OmpSettingsTab"),
            (AgentPaneTab.Capabilities, "OmpCapabilitiesTab"), (AgentPaneTab.Account, "OmpAccountTab")
        })
            frame.FindControl<Control>(name)!.IsVisible = page == tab;
    }

    protected override IDisposable Watch() => context.OnSettings<OmpSettings>(_ => Reload());

    // The sign-in result and the install status are host-wide, not workspace data, so they stay.
    protected override void Forget()
    {
        heading.Retarget(WorkspaceId);
        rows.Children.Clear();
        offers.Children.Clear();
        rowsKey = offersKey = null;
        error.IsVisible = false;
        ForgetExtensions();
    }

    protected override void Reload()
    {
        var current = NextRead();
        var owner = WorkspaceId;
        Notes(context.Settings<OmpSettings>());
        provider.Content = Account.Provider(AgentLaunchComposition.ProviderName(context.AgentLaunchContributions(OmpManifest.Id)) ?? "omp's own provider (built in)", "Omp");
        // The reads run off the UI thread: the embedded host would otherwise start them on the caller's thread.
        Reading = true;
        _ = Finish(Task.WhenAll(Task.Run(Load), LoadExtensions(current, owner)));

        // The reload button turns until both reads ended, however they ended.
        async Task Finish(Task reads)
        {
            try { await reads; }
            finally { Dispatcher.UIThread.Post(() => { if (IsCurrent(current)) Reading = false; }); }
        }

        async Task Load()
        {
            try
            {
                var status = await context.RequestAsync(OmpContract.Status, new OmpNoParams());
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsCurrent(current)) return;
                    installed = status.Installed;
                    Notes(context.Settings<OmpSettings>());
                    var managed = status.Source == OmpSources.Managed;
                    version.Content = status.Installed ? Account.Row("Version", Account.Version(status.Version ?? "", managed)) : null;
                    missing.IsVisible = !status.Installed;
                    // A managed omp that cannot run (no Bun) says why instead of offering the download.
                    missingText.Text = status.Installed ? null
                        : managed && !status.Usable && !status.Installing && status.Error.Length == 0 ? status.Detail
                        : Account.Missing("omp", managed, status.Installing, status.Progress, status.Error, status.Detail);
                    missingNote.Text = Account.MissingNote("omp", managed);
                    install.IsVisible = !managed;
                });
            }
            catch (Exception) { }
            try
            {
                var snapshot = await context.RequestAsync(OmpContract.Context, new OmpWorkspaceParams(owner));
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsCurrent(current)) return;
                    error.IsVisible = false;
                    ShowContext(snapshot);
                });
            }
            catch (Exception failure)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsCurrent(current)) return;
                    error.Text = "Couldn't read omp's context files: " + failure.Message;
                    error.IsVisible = true;
                });
            }
        }
    }

    private bool? toolsMcp;

    private void Notes(OmpSettings settings)
    {
        settingsList.Show([
            Setting("ownCodeIntelligence", "Code intelligence", CodeIntelligence(settings), "OmpCodeIntelligence"),
            Setting("mcp", "Profile", settings.Mcp ? $"\"{OmpLaunch.Profile}\"" : "Your default omp profile", "OmpProfile") with { Description = ProfileNote(settings) }
        ]);
        // Every refresh comes here; the row is built again only when MCP is switched, so the list is not asked for twice.
        var tools = frame.FindControl<ContentControl>("TereditorToolsHost")!;
        if (tools.Content is null || toolsMcp != settings.Mcp)
        {
            toolsMcp = settings.Mcp;
            tools.Content = settings.Mcp
                ? new TereditorToolsView(context, () => WorkspaceId, TereditorToolsState.Provided, agentName: "omp")
                : new TereditorToolsView(context, () => WorkspaceId, TereditorToolsState.Off, "Off for new sessions. Turn on Give sessions tereditor's tools in Settings › omp.", "omp");
        }
        (tools.Content as TereditorToolsView)?.Refresh();
        skills.Refresh();
        signIn.IsVisible = installed && settings.Mcp;
        nothing.IsVisible = !signIn.IsVisible;
    }

    // Runs only on this click: the host pipes omp auth export into the tereditor profile's import.
    private async Task ImportSignInAsync()
    {
        if (importing) return;
        importing = true;
        importSignIn.IsEnabled = false;
        signInResult.Foreground = Ui.Muted;
        signInResult.Text = "Copying your omp sign-in…";
        signInResult.IsVisible = true;
        OmpSignInResult result;
        try { result = await Task.Run(async () => await context.RequestAsync(OmpContract.ImportSignIn, new OmpNoParams())); }
        catch (Exception) { result = new(false, "The host could not run the import."); }
        Dispatcher.UIThread.Post(() =>
        {
            importing = false;
            importSignIn.IsEnabled = true;
            signInResult.Foreground = result.Success ? Ui.Muted : Ui.Danger;
            signInResult.Text = result.Message;
        });
    }

    private void ShowContext(OmpContextSnapshot snapshot)
    {
        var nextRows = string.Join('\n', snapshot.Files.Select(file => $"{file.Path}|{file.Depth}|{file.Scope}|{file.Provider}|{file.Tokens}|{file.Shadowed}|{file.Cycle}"));
        var nextOffers = string.Join('\n', snapshot.Offers.Select(offer => $"{offer.Target}|{offer.Label}"));
        if (nextRows != rowsKey) ShowRows(snapshot, nextRows);
        if (nextOffers != offersKey) ShowOffers(snapshot, nextOffers);
    }

    private static readonly AgentContextNames ContextNames = new()
    {
        Size = "OmpContextSize",
        Name = "OmpContextName",
        Title = "OmpContextTitle",
        Scope = "OmpContextScope",
        Source = "OmpContextSource",
        Connector = "OmpContextConnector",
        Stem = "OmpContextStem",
        Total = "OmpContextTotal",
        Heading = "OmpContextHeading"
    };

    // What each file the pane offers is for, in a line.
    private static string OfferWords(OmpContextTarget target) => target switch
    {
        OmpContextTarget.Agents => "Shared instructions for everyone on this project. Commit it and it stays with the repo.",
        OmpContextTarget.Rules => "Rules for omp in this project.",
        _ => "Text added to omp's system prompt in this project."
    };

    private void ShowRows(OmpContextSnapshot snapshot, string key)
    {
        rowsKey = key;
        rows.Children.Clear();
        // omp's own count is bytes / 4: a file it skips (shadowed, or already imported) adds nothing.
        var total = snapshot.Files.Where(file => !file.Shadowed && !file.Cycle).Sum(file => file.Tokens);
        var amount = new TokenAmount(TokenAmount.Abbreviate(total), total, Ui.TextBrush, " in new session") { Name = "OmpContextTotalSize", VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(amount, "An estimate from the file sizes, not omp's own count");
        // As in Claude Code, a workspace with no file shows the note alone, with no heading.
        if (snapshot.Files.Count == 0) rows.Children.Add(AgentContextList.Empty("No instruction files reach this workspace.", "OmpContextNone"));
        else rows.Children.Add(AgentContextList.Heading(amount, ContextNames));
        for (var index = 0; index < snapshot.Files.Count; index++)
        {
            var file = snapshot.Files[index];
            var nextDepth = index + 1 < snapshot.Files.Count ? snapshot.Files[index + 1].Depth : 0;
            Control size;
            if (file.Shadowed || file.Cycle)
            {
                size = Ui.Text(file.Shadowed ? "shadowed" : "cycle", Ui.Hint, 11);
                size.Name = "OmpContextTokens";
                size.VerticalAlignment = VerticalAlignment.Center;
                ToolTip.SetTip(size, file.Shadowed ? "Another file at the same level wins, so omp does not read this one" : "Already imported higher up, so omp skips it");
            }
            else
            {
                size = new TokenAmount(TokenAmount.Abbreviate(file.Tokens), file.Tokens, Ui.Muted) { Name = "OmpContextTokens", VerticalAlignment = VerticalAlignment.Center };
                ToolTip.SetTip(size, "An estimate from the file size");
            }
            rows.Children.Add(AgentContextList.FileRow(new AgentContextFile
            {
                Label = file.Label,
                Path = file.Path,
                Scope = file.Depth > 0 ? "import" : file.Scope.ToString().ToLowerInvariant(),
                Open = path => OpenFile(context, path),
                Size = size,
                Depth = Math.Min(file.Depth, 4),
                HasChildren = nextDepth > file.Depth,
                LastChild = nextDepth < file.Depth,
                PathTip = file.Path + (file.Depth > 0 ? "" : $" ({file.Provider})"),
                Dimmed = file.Shadowed || file.Cycle,
                RowName = "OmpContextRow",
                RowTag = file.Path,
                Names = ContextNames
            }));
        }
    }

    private void ShowOffers(OmpContextSnapshot snapshot, string key)
    {
        offersKey = key;
        offers.Children.Clear();
        foreach (var offer in snapshot.Offers)
            offers.Children.Add(AgentContextList.Offer("OmpOffer_" + offer.Target.ToString().ToLowerInvariant(), offer.Label, OfferWords(offer.Target), () => _ = CreateAsync(offer.Target)));
    }

    private async Task CreateAsync(OmpContextTarget target)
    {
        var owner = WorkspaceId;
        try
        {
            var snapshot = await Task.Run(async () => await context.RequestAsync(OmpContract.CreateContextFile, new OmpCreateParams(owner, target)));
            Dispatcher.UIThread.Post(() => { if (owner == WorkspaceId) ShowContext(snapshot); });
        }
        catch (Exception) { context.Notify(PluginNotificationKind.Error, "Couldn't create the omp context file"); }
    }
}