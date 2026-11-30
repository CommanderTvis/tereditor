using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Codex.UI;

/// <summary>
/// The Codex plugin's UI half: the config side tool, Settings › Codex, the launcher and its start action, the tab
/// decorations with the hook-reported status, the terminal accessory and the IDE-context replies.
/// </summary>
public sealed class CodexUI : PluginUIModule
{
    /// <summary>The launch line with this host's settings: its command, permissions mode and MCP hand-off.</summary>
    public static string LaunchLine(IPluginUIContext context, CodexLaunchOptions options, CodexDaemonState? daemon = null, CodexWritableRoots? roots = null)
    {
        var settings = context.Settings<CodexSettings>();
        return CodexLaunch.Line(settings.Command, options with
        {
            PermissionMode = settings.PermissionMode,
            Model = options.Model ?? settings.Model,
            Effort = options.Effort ?? settings.Effort,
            UiLaunch = true,
            AppendSystemPrompt = settings.AppendSystemPrompt,
            Mcp = settings.Mcp,
            Daemon = settings.SharedDaemon && daemon is { Attach: true } ? CodexDaemonMode.Shared : CodexDaemonMode.Standalone,
            Contributions = context.AgentLaunchContributions(CodexManifest.Id),
            WritableRoots = roots,
            Windows = context.Host().HostPlatform == HostPlatform.Windows
        });
    }

    // Only live pushes ask: a hydrated snapshot row is where a session already stood, not something that just happened.
    private static void NotifyAway(IPluginUIContext context, CodexStore store, CodexStatusPush push)
    {
        AgentAttentionReason? reason = push.Status switch
        {
            CodexStatus.Blocked => AgentAttentionReason.Blocked,
            CodexStatus.Done => AgentAttentionReason.Done,
            _ => null
        };
        if (reason is null) return;
        var project = push.Cwd?.TrimEnd('/', '\\').Split('/', '\\')[^1];
        context.NotifyAttention(new(push.WorkspaceId, push.TabKey, AgentAttention.Title("Codex", reason.Value, project), AgentAttention.Body())
        {
            StillNeeded = () => store.Session(push.WorkspaceId, push.TabKey)?.Status == push.Status,
            Reason = reason == AgentAttentionReason.Blocked ? "blocked" : "done"
        });
    }

    public override PluginDisposer? Activate(IPluginUIContext context)
    {
        CodexGlyph.Reset();
        var store = new CodexStore();
        var launcherIdeContext = new HashSet<(string, string)>();
        CodexDaemonState? daemonState = null;
        var writableRoots = new System.Collections.Concurrent.ConcurrentDictionary<string, CodexWritableRoots>();
        _ = KnownRoots(context.Host().ActiveWorkspaceId, null);
        CodexEditorContext.Register(context);
        context.Subscribe(CodexContract.Status, push =>
        {
            store.Apply(push);
            NotifyAway(context, store, push);
        });
        _ = LoadModels();

        var hydrated = new HashSet<string>();
        void EnsureHydrated(string workspaceId)
        {
            if (!hydrated.Add(workspaceId)) return;
            _ = Hydrate();

            async Task Hydrate()
            {
                try
                {
                    var rows = await context.RequestAsync(CodexContract.StatusSnapshot, new CodexWorkspaceParams(workspaceId));
                    Dispatcher.UIThread.Post(() => { foreach (var row in rows) store.Apply(row); });
                }
                catch (Exception) { }
            }
        }
        context.OnWorkspaceRemoved(workspaceId =>
        {
            hydrated.Remove(workspaceId);
            store.EvictWorkspace(workspaceId);
        });

        context.SettingsSection(new("Codex", CodexManifest.Icon, () => CodexSettingsSection.Create(context)));
        context.KeymapAction(new("OpenConfig", "Open Codex configuration", "Codex", () =>
        {
            if (context.Host().ActiveWorkspaceId is { Length: > 0 } workspace) context.RevealTool(workspace, "agent");
        }));

        // The host looks for the configured command on its PATH; until it answers, and when it cannot decide, the launcher stays available.
        AgentInstall? install = null;
#pragma warning disable TDT001 // A settings event probes the install; nothing awaits it, and it handles its own failures.
        async void Probe()
#pragma warning restore TDT001
        {
            try
            {
                var read = await context.RequestAsync(CodexContract.Installed, new CodexNoParams());
                Dispatcher.UIThread.Post(() => { install = read; context.Invalidate(); });
            }
            catch (Exception error) when (error is not OperationCanceledException) { }
        }
        Probe();
        var probeOnSettings = context.OnSettings<CodexSettings>(_ => Probe());
        context.Launcher(new AgentLauncher(CodexManifest.Id, "Codex", CodexManifest.Icon,
            options => LaunchLine(context, new(true, false)
            {
                Model = options.Model,
                SystemPrompt = options.SystemPrompt,
                InitialPrompt = options.InitialPrompt,
                Images = options.Images,
                Resume = options.ResumeSessionId is not null,
                ResumeSessionId = options.ResumeSessionId
            }, KnownDaemon(), KnownRoots(context.Host().ActiveWorkspaceId, null)),
            () => LauncherAvailability.Of(context.AgentLaunchContributions(CodexManifest.Id), install?.Reason("Codex"), install?.Installed))
        {
            CreateIcon = (size, color) => new CodexGlyph(context, size, color as ISolidColorBrush),
            Models = () => [.. store.Models.Select(model => new LauncherModel(model.Id, model.Label, "openai-line"))]
        });

        context.AgentPane(new(CodexManifest.Id, "Codex", CodexManifest.Icon, workspace => CodexPanel.Create(context, workspace))
        {
            Usable = () => LauncherAvailability.Of(context.AgentLaunchContributions(CodexManifest.Id), install?.Reason("Codex"), install?.Installed).Available,
            Owns = tab => tab is TerminalTabRef terminal && context.Host().Terminals.GetValueOrDefault(terminal.WorkspaceId)?
                .FirstOrDefault(item => item.TabKey == terminal.TabKey)?.Agent?.Kind == CodexManifest.Id,
            Retarget = CodexPanel.Retarget,
            ShowTab = CodexPanel.ShowTab,
            Focus = CodexPanel.Focus
        });

        context.WorkspaceAction(new WorkspaceScopedActionRegistration("codex-launch", (workspace, group) =>
            CodexLauncher.Create(context, store, preset => _ = Start(workspace, group, preset))));

        // Core re-reads decorations on plugin invalidation, not on agent records, so a new or departing Codex invalidates.
        context.WatchHost(host => string.Join("\n", host.Terminals.SelectMany(pair =>
            pair.Value.Where(tab => tab.Agent?.Kind == CodexManifest.Id).Select(tab => pair.Key + "\t" + tab.TabKey))), (_, _) => context.Invalidate());
        context.TabDecoration(tab =>
        {
            switch (tab)
            {
                case TerminalTabRef terminal:
                    var agent = context.Host().Terminals.GetValueOrDefault(terminal.WorkspaceId)?.FirstOrDefault(item => item.TabKey == terminal.TabKey)?.Agent;
                    if (agent?.Kind != CodexManifest.Id) return null;
                    EnsureHydrated(terminal.WorkspaceId);
                    return new TabDecoration
                    {
                        Icon = CodexManifest.Icon,
                        Adornment = () => new CodexStatusBadge(store, terminal.WorkspaceId, terminal.TabKey),
                        IsWorking = () => store.Session(terminal.WorkspaceId, terminal.TabKey)?.Status == CodexStatus.Running
                    };
                default:
                    return null;
            }
        });

        // The id `codex resume` takes: the host's agent record carries it once Codex reports its session.
        string? SessionOf(TerminalTabRef terminal) => context.Host().Terminals.GetValueOrDefault(terminal.WorkspaceId)?
            .FirstOrDefault(item => item.TabKey == terminal.TabKey)?.Agent is { SessionId: { Length: > 0 } id } agent && agent.Kind == CodexManifest.Id ? id : null;
        context.TerminalTabAction(new("copy-session-id", terminal => SessionOf(terminal) is null ? null : "Copy session ID",
            terminal => { if (SessionOf(terminal) is { } id) context.CopyText(id, "Copied session ID"); }));

        context.TerminalAccessory(new(terminal => new CodexTerminalFacts(context, store, terminal,
            accessory => launcherIdeContext.Contains((accessory.WorkspaceId, accessory.TabKey)))));
        return () => probeOnSettings.Dispose();

        async Task LoadModels()
        {
            try
            {
                var models = await context.RequestAsync(CodexContract.Models, new CodexNoParams());
                Dispatcher.UIThread.Post(() => store.SetModels(models));
            }
            catch (Exception) { }
        }

        // A synchronous launch cannot wait for the probe, so it uses the last answer and refreshes it in the background.
        CodexDaemonState? KnownDaemon()
        {
            if (!context.Settings<CodexSettings>().SharedDaemon) return null;
            _ = ProbeDaemon();
            return daemonState;
        }

        async Task<CodexDaemonState> ProbeDaemon()
        {
            try { daemonState = await context.RequestAsync(CodexContract.Daemon, new CodexNoParams()); }
            catch (Exception) { daemonState = new(false, "the Codex daemon could not be queried"); }
            return daemonState;
        }

        // The user's own writable roots come from the host's config read, kept per profile. A synchronous launch uses the last answer and
        // refreshes it; with none yet it passes no roots override, so the user's roots are never replaced.
        CodexWritableRoots KnownRoots(string? workspace, CodexLaunchPreset? preset)
        {
            var settings = context.Settings<CodexSettings>();
            var profile = CodexLaunch.ProfileOf(settings.Command, preset?.Args);
            _ = ReadRoots(workspace, profile);
            return writableRoots.TryGetValue(profile ?? "", out var known) ? known : new([], false);
        }

        async Task<CodexWritableRoots> ReadRoots(string? workspace, string? profile)
        {
            CodexWritableRoots answer;
            try { answer = await context.RequestAsync(CodexContract.WritableRoots, new CodexRootsParams(workspace, profile)); }
            catch (Exception) { answer = new([], false); }
            return writableRoots[profile ?? ""] = answer;
        }

        async Task Start(string workspace, string group, CodexLaunchPreset? preset)
        {
            CodexDaemonState? daemon = null;
            if (context.Settings<CodexSettings>().SharedDaemon)
            {
                daemon = await ProbeDaemon();
                if (!daemon.Attach) context.Notify(PluginNotificationKind.Info, $"Starting Codex standalone: {daemon.Reason}.");
            }
            var roots = await ReadRoots(workspace, CodexLaunch.ProfileOf(context.Settings<CodexSettings>().Command, preset?.Args));
            var tabKey = await context.OpenTerminalAsync(workspace, new() { Command = LaunchLine(context, new(true, false) { Preset = preset }, daemon, roots), GroupId = group });
            if (context.Settings<CodexSettings>().IdeContext) launcherIdeContext.Add((workspace, tabKey));
        }
    }
}

/// <summary>The status a Codex terminal's tab wears: a spinner while running, the warning glyph when blocked, a dot when done.</summary>
internal sealed class CodexStatusBadge : ContentControl
{
    private readonly CodexStore store;
    private readonly string workspaceId;
    private readonly string tabKey;
    private CodexStatus? shown;

    public CodexStatusBadge(CodexStore store, string workspaceId, string tabKey)
    {
        this.store = store; this.workspaceId = workspaceId; this.tabKey = tabKey;
        Name = "TerminalCodexStatus";
        VerticalAlignment = VerticalAlignment.Center;
        Margin = new Thickness(4, 0, 0, 0);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        store.Changed += Update;
        shown = null;
        Update();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        store.Changed -= Update;
    }

    private void Update()
    {
        var status = store.Session(workspaceId, tabKey)?.Status;
        if (status == shown && Content is not null) return;
        shown = status;
        Tag = status?.ToString().ToLowerInvariant();
        var label = status switch
        {
            CodexStatus.Running => "Codex is working",
            CodexStatus.Blocked => "Codex: Action required",
            CodexStatus.Done => "Codex finished",
            _ => null
        };
        ToolTip.SetTip(this, label);
        AutomationProperties.SetName(this, label);
        IsVisible = label is not null;
        Content = status switch
        {
            CodexStatus.Running => new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), BorderBrush = Ui.Muted, BorderThickness = new Thickness(2) },
            CodexStatus.Blocked => Ui.Icon("alertWarning", Ui.Warning, 14),
            CodexStatus.Done => new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = Ui.Success },
            _ => null
        };
    }
}