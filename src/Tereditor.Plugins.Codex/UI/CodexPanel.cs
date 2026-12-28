using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Codex.UI;

/// <summary>
/// The Codex side tool: Context (the AGENTS.md chain and the offers), Settings (the trust line and the layered keys),
/// Capabilities (the status hooks and MCP servers) and Account, with a re-read button and the warnings above whichever
/// surface is shown.
/// </summary>
public static class CodexPanel
{
    private enum Surface
    {
        Context,
        Settings,
        Capabilities,
        Account
    }

    private sealed record Offer(CodexInstructionsTarget Target, string Name, string Title, string Words, Func<CodexConfigSnapshot, bool> Missing);

    private static readonly Offer[] Offers =
    [
        new(CodexInstructionsTarget.Project, "CodexOffer_project", "Add AGENTS.md",
            "Shared instructions for everyone on this project. Commit it and it stays with the repo.",
            snapshot => snapshot.Instructions.All(file => file.Scope != CodexInstructionsScope.Project)),
        new(CodexInstructionsTarget.ProjectOverride, "CodexOffer_project_override", "Add AGENTS.override.md",
            "Replaces AGENTS.md here without touching it, can be added to .gitignore for machine-local instructions.",
            snapshot => snapshot.Instructions.All(file => file.RelativePath != "AGENTS.override.md")),
        new(CodexInstructionsTarget.Global, "CodexOffer_global", "Add ~/.codex/AGENTS.md",
            "Your own instructions for every project Codex runs in.",
            snapshot => snapshot.Instructions.All(file => file.Scope != CodexInstructionsScope.Global))
    ];

    private static readonly AgentContextNames CodexNames = new()
    {
        Size = "CodexContextSize",
        Name = "CodexContextName",
        Title = "CodexContextTitle",
        Scope = "CodexInstructionsScope",
        Source = "CodexInstructionsSource",
        Connector = "CodexContextConnector",
        Stem = "CodexContextStem",
        Total = "CodexContextTotal",
        Heading = "CodexContextHeading"
    };

    // Sizes stay in bytes: Codex reports no token counts for these files.
    private static string FormatSize(long bytes) =>
        bytes < 1024 ? Units.Pair(bytes, "B") : Units.Pair(Math.Round(bytes / 1024.0, MidpointRounding.AwayFromZero).ToString("N0", CultureInfo.CurrentCulture), "KB");

    // Each pane's way to move to another workspace, found from the control the host hands back to Retarget.
    private static readonly ConditionalWeakTable<Control, Func<string, bool>> Retargets = new();

    /// <summary>
    /// Points an existing pane at another workspace (the side tool's <c>Retarget</c>): the shown snapshot, error, surface (back to
    /// Context), unsaved setting edits and expanded rows are dropped, reads still in flight for the old workspace are
    /// rejected, and the new workspace's configuration is read. The account surface is not workspace data and stays.
    /// </summary>
    public static bool Retarget(Control pane, string workspaceId) => Retargets.TryGetValue(pane, out var retarget) && retarget(workspaceId);

    private static readonly ConditionalWeakTable<Control, Action<AgentPaneTab>> ShowTabs = new();

    /// <summary>Shows one of the four tabs the Agent pane offers; the pane draws no switcher of its own.</summary>
    public static void ShowTab(Control pane, AgentPaneTab tab) { if (ShowTabs.TryGetValue(pane, out var show)) show(tab); }

    private static readonly ConditionalWeakTable<Control, Action<TabRef?>> Focuses = new();

    /// <summary>Points the pane at the tab the Agent pane reports as focused: a Codex terminal pins that session, null follows the first shown Codex.</summary>
    public static void Focus(Control pane, TabRef? tab) { if (Focuses.TryGetValue(pane, out var focus)) focus(tab); }

    public static Control Create(IPluginUIContext context, string workspaceId)
    {
        CodexConfigSnapshot? snapshot = null;
        string? error = null;
        var surface = Surface.Context;
        var root = new CodexPanelFrame();
        var refresh = new RefreshButton { Name = "CodexConfigRefresh" };
        bool reading = false, readingAccount = false;
        var notices = root.FindControl<StackPanel>("Notices")!;
        var errorText = root.FindControl<TextBlock>("CodexConfigError")!;
        var body = root.FindControl<ContentControl>("BodyContent")!;
        var headerHost = root.FindControl<RefreshHost>("HeaderHost")!;
        var bodyHost = root.FindControl<RefreshHost>("BodyHost")!;
        var scope = root.FindControl<StackPanel>("CodexConfigScope")!;
        var scopeHeading = root.FindControl<TextBlock>("CodexConfigScopeHeading")!;
        var scopeDetail = root.FindControl<TextBlock>("CodexConfigScopeDetail")!;
        var scopeFolder = root.FindControl<ContentControl>("CodexConfigScopeFolder")!;
        scopeFolder.Content = Ui.Icon("folder", Ui.Muted, 12);
        string? subject = null;
        var (session, activeTab) = Shown(context.Host(), workspaceId, subject);
        var generation = 0;
        var snapshotKey = "";
        (Surface, string, string?)? rendered = null;
        (Control View, Action Reload)? account = null;
        Focuses.Add(root, tab =>
        {
            var next = (tab as TerminalTabRef)?.TabKey;
            if (next == subject) return;
            var (previousTab, previousCommand) = (session?.TabKey, session?.Agent?.Command);
            subject = next;
            (session, activeTab) = Shown(context.Host(), workspaceId, subject);
            if (session?.TabKey != previousTab || session?.Agent?.Command != previousCommand) Refresh();
            else Render();
        });
        ShowTabs.Add(root, tab => { var next = (Surface)(int)tab; if (next == surface) return; surface = next; Render(); });
        refresh.Click += (_, _) =>
        {
            if (surface == Surface.Account) account?.Reload();
            else Refresh();
        };
        void Spin() => refresh.Work = (surface == Surface.Account ? readingAccount : reading) ? "Refreshing" : null;
        void ReadingAccount(bool value) { readingAccount = value; Spin(); }

        // Only the latest read lands, so a slow read for a tab no longer shown cannot overwrite the current one.
        void Run(Func<Task<CodexConfigSnapshot>> call) { reading = true; Spin(); _ = RunAsync(++generation, call); }
        async Task RunAsync(int revision, Func<Task<CodexConfigSnapshot>> call)
        {
            try
            {
                var next = await call();
                var key = await Task.Run(() => PluginJson.Serialize(next));
                Dispatcher.UIThread.Post(() => { if (revision != generation) return; reading = false; snapshot = next; snapshotKey = key; error = null; Render(); });
            }
            catch (Exception failure)
            {
                Dispatcher.UIThread.Post(() => { if (revision != generation) return; reading = false; if (failure is not OperationCanceledException) error = failure.Message; Render(); });
            }
        }
        CodexConfigParams Scope() => new(workspaceId) { TabKey = session?.TabKey };
        void Refresh() => Run(async () => await context.RequestAsync(CodexContract.ConfigGet, Scope()));

        void Open(string path) => _ = OpenAsync(path);
        async Task OpenAsync(string path)
        {
            var owner = workspaceId;
            try
            {
                if (await context.Editors.OpenAsync(owner, path) is null) throw new IOException();
            }
            catch (Exception) { context.Notify(PluginNotificationKind.Error, $"Couldn't open {ScopedSetting.AbbreviateHomePath(path)}"); }
        }

        async Task OfferAsync(CodexInstructionsTarget target)
        {
            var owner = workspaceId;
            try
            {
                var created = await context.RequestAsync(CodexContract.CreateInstructions, new CodexCreateInstructionsParams(owner, target));
                if (created.RelativePath is { } relative) await context.Editors.OpenAsync(owner, relative);
                else context.Notify(PluginNotificationKind.Info, $"Created {created.Path}");
                if (owner == workspaceId) Refresh();
            }
            catch (Exception failure) { Dispatcher.UIThread.Post(() => { if (owner != workspaceId) return; error = failure.Message; Render(); }); }
        }

        void Save(CodexWritableScope scope, IReadOnlyList<string> keyPath, JsonElement? value) =>
            Run(async () =>
            {
                // Evaluated when the click runs, so an edit made in one workspace is never written into another.
                await context.RequestAsync(CodexContract.SetValue, new CodexSetValueParams(workspaceId, scope, keyPath) { Value = value });
                return await context.RequestAsync(CodexContract.ConfigGet, Scope());
            });

        void Render()
        {
            refresh.Tip = surface == Surface.Account ? "Refresh account and usage" : "Re-read configuration";
            Spin();

            scope.IsVisible = surface == Surface.Context;
            // The title's host holds the button on Context, the body's host elsewhere.
            headerHost.IsVisible = scope.IsVisible;
            (scope.IsVisible ? headerHost : bodyHost).Take(refresh);
            scope.Tag = session is not null ? "session" : "workspace";
            if (session is not null)
            {
                scopeHeading.Text = $"Context of Codex in tab {TabNames.Quote(session.Title)}";
                scopeDetail.Text = TerminalFacts.CwdLabel(snapshot?.Root) ?? "…";
                scopeFolder.IsVisible = true;
                scopeDetail.FontFamily = Ui.CodeFont;
                scopeDetail.Foreground = Ui.Muted;
                ToolTip.SetTip(scopeDetail, snapshot?.Root ?? "Reading the directory…");
            }
            else
            {
                scopeHeading.Text = activeTab is not null ? $"No Codex in tab {TabNames.Quote(activeTab.Title)}" : "No terminal open";
                scopeDetail.Text = "Showing what a new session here would load";
                scopeFolder.IsVisible = false;
                scopeDetail.ClearValue(TextBlock.FontFamilyProperty);
                scopeDetail.Foreground = Ui.Hint;
                ToolTip.SetTip(scopeDetail, null);
            }
            errorText.Text = error;
            errorText.IsVisible = error is not null;
            var key = (surface, snapshotKey, error);
            if (rendered == key) return;
            rendered = key;
            notices.Children.Clear();
            foreach (var (detail, path) in Problems())
            {
                var problem = new CodexProblemNotice();
                problem.FindControl<ContentControl>("WarningIcon")!.Content = Ui.Icon("alertWarning", Ui.Warning, 14);
                problem.FindControl<TextBlock>("Detail")!.Text = detail;
                var source = problem.FindControl<ContentControl>("Source")!;
                if (path is null) source.IsVisible = false;
                else source.Content = ScopedSetting.SourcePath(path, Open);
                notices.Children.Add(problem);
            }

            body.Content = surface == Surface.Account ? (account ??= CodexAccountSurface.Create(context, ReadingAccount)).View
                : snapshot is null ? Padded(new RefreshSlot(Ui.Note("Reading Codex configuration…", Ui.Muted, 13)))
                : surface switch
                {
                    Surface.Context => ContextSurface(snapshot),
                    Surface.Settings => SettingsSurface(snapshot),
                    _ => CapabilitiesSurface(snapshot)
                };
        }

        IEnumerable<(string Detail, string? Path)> Problems()
        {
            foreach (var layer in snapshot?.Layers ?? [])
            {
                if (layer.Error is { } failure) yield return (failure, layer.Path);
                else if (layer.Ignored) yield return ("Skipped: Codex does not trust this project yet, so it ignores this file.", layer.Path);
            }
            if (snapshot is { HooksInstalled: true, HooksTrusted: false })
                yield return ("Codex skips the status hooks until you trust them: run /hooks inside Codex once, then refresh.", null);
        }

        Control ContextSurface(CodexConfigSnapshot current)
        {
            var frame = new StackPanel { Name = "CodexContext" };
            foreach (var offer in Offers.Where(offer => offer.Missing(current)))
                frame.Children.Add(AgentContextList.Offer(offer.Name, offer.Title, offer.Words, () => _ = OfferAsync(offer.Target)));
            // The launch file is tereditor's instructions: drawn as their entry below, not as a file row.
            var launch = current.Instructions.FirstOrDefault(file => file.Scope == CodexInstructionsScope.Launch);
            var files = current.Instructions.Where(file => file.Scope != CodexInstructionsScope.Launch).ToList();
            var total = new TextBlock { Name = "ContextSize", Text = FormatSize(current.Instructions.Sum(file => file.Bytes)), FontFamily = Ui.CodeFont, FontSize = 12, Foreground = Ui.TextBrush };
            frame.Children.Add(AgentContextList.Heading(total, CodexNames));
            foreach (var file in files)
            {
                frame.Children.Add(AgentContextList.FileRow(new AgentContextFile
                {
                    Label = Path.GetFileName(file.Path),
                    Path = file.Path,
                    Scope = file.Scope == CodexInstructionsScope.Global ? "user" : "project",
                    Open = _ => Open(file.RelativePath ?? file.Path),
                    Size = new TextBlock { Name = "CodexInstructionsSize", Text = FormatSize(file.Bytes), FontFamily = Ui.CodeFont, FontSize = 12, Foreground = Ui.Muted },
                    RowName = "CodexInstructions",
                    RowTag = file.Path,
                    Names = CodexNames
                }));
            }
            var rows = frame;
            // tereditor's instructions: one entry sized by the launch file, expanding to the sections the project can turn off.
            if (launch is not null || context.Settings<CodexSettings>().AppendSystemPrompt)
            {
                var view = new InstructionSectionsView("Codex",
                    () => context.RequestAsync(CodexContract.InstructionsList, new InstructionSectionQuery { WorkspaceId = workspaceId }).AsTask(),
                    (id, enabled) => context.RequestAsync(CodexContract.InstructionsSet, new InstructionSectionToggle { WorkspaceId = workspaceId, Id = id, Enabled = enabled }).AsTask(),
                    message => context.Notify(PluginNotificationKind.Error, "Couldn't change tereditor's instructions", message));
                IDisposable? subscription = null;
                view.AttachedToVisualTree += (_, _) => subscription ??= context.Subscribe(CodexContract.InstructionsChanged, _ => view.Refresh());
                view.DetachedFromVisualTree += (_, _) => { subscription?.Dispose(); subscription = null; };
                Control? size = null;
                if (launch is not null) size = new TextBlock { Name = "CodexLaunchSize", Text = FormatSize(launch.Bytes), FontFamily = Ui.CodeFont, FontSize = 12, Foreground = Ui.Muted };
                view.SetEntry(size, launch is null ? null : ScopedSetting.SourcePath(launch.Path, _ => Open(launch.RelativePath ?? launch.Path), "CodexLaunchSource"));
                rows.Children.Add(view);
            }
            return frame;
        }

        Control SettingsSurface(CodexConfigSnapshot current)
        {
            var view = CodexSettingsSurface.Create(current.ProjectTrusted, current.Settings, Save, Open, text => context.CopyText(text, "Copied"));
            RefreshSlot.ClaimToolbar((Control)view.FindControl<ContentControl>("Toolbar")!.Content!);
            return view;
        }

        Control CapabilitiesSurface(CodexConfigSnapshot current)
        {
            var frame = new StackPanel { Name = "CodexCapabilities" };
            // Codex takes servers and hooks from its own files, so only a skill can be added from here.
            var skills = new AgentSkillsSection(context, () => workspaceId, CodexManifest.Id, "CodexSkill", (_, path) => Open(path));
            var title = (Border)AgentCapabilities.Header("Codex", "CodexCapability", AgentSkillDialog.AddItem(() => _ = AddSkillAsync(skills)));
            var slot = new RefreshSlot();
            DockPanel.SetDock(slot, Dock.Right);
            // After the add button, which keeps the corner it has in every other agent's tab.
            ((DockPanel)title.Child!).Children.Insert(1, slot);
            frame.Children.Add(title);
            frame.Children.Add(context.Host().HostPlatform == HostPlatform.Windows
                ? new TereditorToolsView(context, () => workspaceId, TereditorToolsState.Unavailable, "tereditor cannot add its server to Codex launches on Windows.", "Codex")
                : context.Settings<CodexSettings>().Mcp
                ? new TereditorToolsView(context, () => workspaceId, TereditorToolsState.Provided, agentName: "Codex")
                : new TereditorToolsView(context, () => workspaceId, TereditorToolsState.Off, "Off for new sessions. Turn on Give sessions tereditor's tools in Settings › Codex.", "Codex"));
            var servers = current.McpServers.Select(server => new AgentCapabilityItem
            {
                Id = "mcp",
                Name = server.Name,
                Scope = server.Scope.ToString().ToLowerInvariant(),
                Path = server.Path,
                OpenPath = Open,
                Detail = server.Target
            });
            var hooks = new AgentCapabilityItem
            {
                Id = "hooks",
                Name = "tereditor status hooks",
                Scope = current.HooksInstalled ? "user" : "",
                Description = !current.HooksInstalled ? "Report running, waiting and done to tereditor. Inert outside a tereditor terminal."
                    : current.HooksTrusted ? "Installed and trusted." : "Installed; waiting for you to trust them in Codex.",
                Trailing = current.HooksInstalled ? null : ScopedSetting.RowAction("CodexInstallHooks", "Install",
                    () => Run(async () => await context.RequestAsync(CodexContract.InstallHooks, Scope())))
            };
            var sections = new StackPanel();
            AgentCapabilities.Fill(sections, "CodexCapabilities", AgentCapabilities.Section("MCP servers", servers, "CodexCapability"),
                AgentCapabilities.Section("Hooks", [hooks], "CodexCapability"));
            frame.Children.Add(sections);
            frame.Children.Add(skills);
            return frame;
        }

        async Task AddSkillAsync(AgentSkillsSection skills)
        {
            if (TopLevel.GetTopLevel(root) is not Window owner) return;
            // A tab drawn again meanwhile has a new list, which reads by itself.
            if (await AgentSkillDialog.ShowAsync(context, owner, workspaceId, CodexManifest.Id)) skills.Refresh();
        }

        // The pane describes the first shown Codex terminal; another tab or a relaunch rereads its configuration.
        IDisposable? watch = null;
        void Start()
        {
            (session, activeTab) = Shown(context.Host(), workspaceId, subject);
            Render();
            Refresh();
            watch ??= context.WatchHost(host =>
            {
                var (found, active) = Shown(host, workspaceId, subject);
                return (found?.TabKey, found?.Title, found?.Agent?.Command, active?.TabKey, active?.Title);
            }, (next, previous) =>
            {
                (session, activeTab) = Shown(context.Host(), workspaceId, subject);
                if (next.Item1 != previous.Item1 || next.Item3 != previous.Item3) Refresh();
                else Render();
            });
        }
        root.AttachedToVisualTree += (_, _) => Start();
        root.DetachedFromVisualTree += (_, _) => { watch?.Dispose(); watch = null; };
        Retargets.Add(root, next =>
        {
            if (next == workspaceId) return true;
            workspaceId = next;
            // Rejects the old workspace's reads; the key comparison below would otherwise keep a stale body on screen.
            generation++;
            reading = false;
            snapshot = null; snapshotKey = ""; error = null; surface = Surface.Context; rendered = null; subject = null;
            (session, activeTab) = Shown(context.Host(), workspaceId, subject);
            Render();
            // The host watch compares against the old workspace's tab, so it is registered again for the new one.
            watch?.Dispose(); watch = null;
            if (TopLevel.GetTopLevel(root) is not null) Start();
            return true;
        });

        Render();
        Refresh();
        return root;
    }

    private static (TerminalTabInfo? Session, TerminalTabInfo? Active) Shown(PluginHostProjection host, string workspaceId, string? subject)
    {
        var tabs = host.Terminals.GetValueOrDefault(workspaceId) ?? [];
        var shownKeys = host.ShownTerminalTabKeys.GetValueOrDefault(workspaceId) ?? [];
        // Pinned only while its tab is still visible: a terminal hidden behind an editor is no longer what the user looks at.
        var pinned = subject is null || !shownKeys.Contains(subject) ? null : tabs.FirstOrDefault(tab => tab.TabKey == subject && tab.Agent?.Kind == CodexManifest.Id);
        if (pinned is not null) return (pinned, pinned);
        var shown = shownKeys.Select(key => tabs.FirstOrDefault(tab => tab.TabKey == key))
            .OfType<TerminalTabInfo>().ToArray();
        return (shown.FirstOrDefault(tab => tab.Agent?.Kind == CodexManifest.Id), shown.FirstOrDefault());
    }

    private static Control Padded(Control child)
    {
        child.Margin = new Thickness(8);
        return child;
    }
}