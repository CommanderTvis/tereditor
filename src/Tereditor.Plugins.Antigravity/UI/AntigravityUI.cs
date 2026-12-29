using System.Text;

using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Antigravity.UI;

/// <summary>
/// The Antigravity plugin's UI half: its settings page, the launcher and its start action (ACP's chat, or <c>agy</c> in a terminal tab when the
/// Presentation setting says so), and the icon, status and row of terminals running <c>agy</c>. The Agent pane is ACP's for both.
/// </summary>
public sealed class AntigravityUI : PluginUIModule
{
    /// <summary>Said when a chat is asked for and ACP has no Antigravity agent.</summary>
    internal const string NoChatAgent = "No Antigravity agent is set up for chats. Add Google Antigravity in Settings › ACP, or choose Terminal in Settings › Google Antigravity.";

    private const string PermissionPreset = "permission-";
    // The menu's "Antigravity's default": leave the mode to Antigravity for this run. Not "default", which is a mode its chat lists.
    private const string OwnMode = "own";

    /// <summary>
    /// The start button's menu: continue, resume, and the permission mode for one run. A terminal takes agy's modes; a chat takes the ones its
    /// agent listed (<paramref name="chatModes"/>).
    /// </summary>
    public static IReadOnlyList<AgentLaunchPreset> LaunchPresets(bool terminal, IReadOnlyList<AgentPermissionMode> chatModes)
    {
        var modes = terminal
            ? AntigravityLaunch.PermissionModes.Select(mode => new AgentLaunchPreset(PermissionPreset + mode.Id, mode.Label) { Dangerous = mode.Id == AcpPermissions.Bypass })
            : chatModes.Select(mode => new AgentLaunchPreset(PermissionPreset + mode.Id, mode.Dangerous ? mode.Name + " (dangerous)" : mode.Name) { Dangerous = mode.Dangerous });
        return
        [
            AgentLaunchMenu.Continue, AgentLaunchMenu.Resume,
            new("permission", "Permission mode") { Items = [new(PermissionPreset + OwnMode, "Antigravity's default"), .. modes] }
        ];
    }

    /// <summary>The terminal launch line with this host's settings (<see cref="AntigravityLaunch.Line"/>).</summary>
    public static string LaunchLine(IPluginUIContext context, LauncherCommandOptions options, AntigravityStatus? status, AgentLaunchPreset? preset = null, string? mode = null)
    {
        var settings = context.Settings<AntigravitySettings>();
        var extras = status is { Extras: true };
        return AntigravityLaunch.Line(settings.Command, new()
        {
            Windows = context.Host().HostPlatform == HostPlatform.Windows,
            Report = extras,
            Tools = extras && settings.Mcp,
            Model = options.Model is { Length: > 0 } model ? model : settings.Model,
            Effort = settings.Effort,
            Mode = mode ?? settings.Mode,
            Conversation = options.ResumeSessionId,
            Continue = preset?.Id == AgentLaunchMenu.Continue.Id,
            SystemPrompt = options.SystemPrompt,
            InitialPrompt = options.InitialPrompt,
            Images = options.Images,
            Contributions = context.AgentLaunchContributions(AntigravityManifest.Id)
        });
    }

    private static string? Missing(AntigravityStatus? status) =>
        status is { Installed: false } ? $"The Antigravity CLI ({status.Command}) is not installed; see {AntigravityLaunch.InstallUrl}" : null;

    /// <summary>Whether the launcher can start Antigravity now: the program for a terminal, an agent in ACP for a chat.</summary>
    internal static LauncherAvailability Availability(IPluginUIContext context, AntigravityStatus? status) =>
        context.Settings<AntigravitySettings>().InTerminal ? LauncherAvailability.Of(context.AgentLaunchContributions(AntigravityManifest.Id), Missing(status), status?.Installed)
        : AgentChats.Find(AntigravityManifest.Id) is not null ? new(true, null, true) : new(false, NoChatAgent, status?.Installed);

    /// <summary>Antigravity's icon from the ACP registry when ACP has it on this computer, else the generic glyph: tereditor ships no mark of Antigravity.</summary>
    private static Control Glyph(double size, IBrush? color = null) => AgentChats.Find(AntigravityManifest.Id)?.IconOf(AntigravityManifest.Id) is { } svg
        ? new SvgAsset(Encoding.UTF8.GetBytes(svg), size, color ?? Ui.TextBrush) { Agent = "acp-registry" } : Ui.Icon("code", color ?? Ui.TextBrush, size);

    private static void NotifyAway(IPluginUIContext context, AntigravityStore store, AntigravityReport report)
    {
        AgentAttentionReason? reason = report.Activity switch
        {
            AntigravityActivity.Blocked => AgentAttentionReason.Blocked,
            AntigravityActivity.Done => AgentAttentionReason.Done,
            _ => null
        };
        if (reason is null) return;
        context.NotifyAttention(new(report.WorkspaceId, report.TabKey, AgentAttention.Title(AntigravityManifest.ShortName, reason.Value, report.Cwd?.TrimEnd('/', '\\').Split('/', '\\')[^1]), AgentAttention.Body(report.Title))
        {
            StillNeeded = () => store.Of(report.WorkspaceId, report.TabKey)?.Activity == report.Activity,
            Reason = reason == AgentAttentionReason.Blocked ? "blocked" : "done"
        });
    }

    public override PluginDisposer? Activate(IPluginUIContext context)
    {
        AntigravityStatus? status = null;
        Action? statusChanged = null;
        var store = new AntigravityStore(context);
        // A title or token report repeats the activity: only a change of it asks for the user.
        var last = new Dictionary<(string, string), AntigravityActivity>();
        store.Reported += report =>
        {
            var key = (report.WorkspaceId, report.TabKey);
            if (last.TryGetValue(key, out var before) && before == report.Activity) return;
            last[key] = report.Activity;
            NotifyAway(context, store, report);
        };
        void Apply(AntigravityStatus read)
        {
            status = read;
            statusChanged?.Invoke();
            context.Invalidate();
        }
        async Task<AntigravityStatus?> Probe()
        {
            try
            {
                // Off the UI thread: the embedded host would run the read on the caller's thread until its first real await.
                var read = await Task.Run(async () => await context.RequestAsync(AntigravityContract.Status, new AntigravityNoParams()));
                if (Dispatcher.UIThread.CheckAccess()) Apply(read);
                else Dispatcher.UIThread.Post(() => Apply(read));
                return read;
            }
            catch (Exception error) when (error is not OperationCanceledException) { return null; }
        }
        // A terminal start reads the state again; a missing program is never downloaded by it: the start is skipped and a toast says where to get it.
        async Task<AntigravityStatus?> Prepare()
        {
            var current = await Probe() ?? status;
            if (Missing(current) is not { } missing) return current ?? new(true, context.Settings<AntigravitySettings>().Command);
            context.Notify(PluginNotificationKind.Error, "Antigravity is not installed", missing);
            return null;
        }
        bool InTerminal() => context.Settings<AntigravitySettings>().InTerminal;
        async Task<bool> ChatAsync(string workspace, AgentChatStart start, Control? anchor)
        {
            if (AgentChats.Find(AntigravityManifest.Id) is not { } chats)
            {
                context.Notify(PluginNotificationKind.Error, "Antigravity cannot start a chat", NoChatAgent);
                return false;
            }
            await chats.StartAsync(workspace, AntigravityManifest.Id, start, anchor);
            return true;
        }
        var picker = new ChatSessionPicker(context);
        // A conversation a terminal of this workspace runs is focused, never started twice.
        async Task OpenSessionAsync(string workspace, string? group, ChatSessionInfo session)
        {
            if (context.Host().Terminals.GetValueOrDefault(workspace)?.FirstOrDefault(tab => tab.Agent is { Kind: AntigravityManifest.Id } agent && agent.SessionId == session.SessionId) is { } open)
            {
                await context.OpenTerminalAsync(workspace, new() { TabKey = open.TabKey });
                return;
            }
            if (await Prepare() is not { } ready) return;
            await context.OpenTerminalAsync(workspace, new() { Command = LaunchLine(context, new() { ResumeSessionId = session.SessionId }, ready), GroupId = group });
        }
        async Task StartAsync(string workspace, string? group, AgentLaunchPreset? preset, Control anchor)
        {
            var resume = preset?.Id == AgentLaunchMenu.Resume.Id;
            // This run's permission mode: null follows the setting, empty leaves it to Antigravity.
            var mode = preset?.Id.StartsWith(PermissionPreset, StringComparison.Ordinal) == true ? preset.Id[PermissionPreset.Length..] : null;
            if (mode == OwnMode) mode = "";
            if (!InTerminal())
            {
                await ChatAsync(workspace, new() { Kind = resume ? AgentChatStartKind.Resume : preset?.Id == AgentLaunchMenu.Continue.Id ? AgentChatStartKind.Continue : AgentChatStartKind.New, PermissionMode = mode }, anchor);
                return;
            }
            if (resume)
            {
                await picker.ShowAsync(anchor, async token => (await context.RequestAsync(ChatContract.Sessions, new ChatSessionsParams(workspace), token)).Sessions,
                    session => _ = OpenSessionAsync(workspace, group, session), "tereditor has seen no Antigravity conversation in this workspace. Antigravity's own /resume lists all of them.");
                return;
            }
            if (await Prepare() is not { } ready) return;
            await context.OpenTerminalAsync(workspace, new() { Command = LaunchLine(context, new(), ready, preset, mode), GroupId = group });
        }

        context.SettingsSection(new(AntigravityManifest.Name, AntigravityManifest.Icon,
            () => new AntigravitySettingsView(context, () => status, listener => statusChanged += listener, listener => statusChanged -= listener, () => _ = Probe())));
        var settingsWatch = context.OnSettings<AntigravitySettings>(changed => _ = Probe());
        context.Launcher(new AgentLauncher(AntigravityManifest.Id, AntigravityManifest.ShortName, "code", options => LaunchLine(context, options, status), () => Availability(context, status))
        {
            // Every start that offers the launcher calls this first: the chat opens here, and in terminal mode the line is built once the state is read.
            Open = async (workspace, options) =>
            {
                if (InTerminal()) return await Prepare() is null;
                await ChatAsync(workspace, new() { Model = options.Model, ResumeSessionId = options.ResumeSessionId, Prompt = options.InitialPrompt, Images = options.Images }, null);
                return true;
            },
            CreateIcon = Glyph
        });
        context.WorkspaceAction(new WorkspaceScopedActionRegistration("antigravity-launch", (workspace, group) =>
        {
            var glyph = new ContentControl { Content = Glyph(16) };
            var button = AgentConfigPane.StartButton("NewAntigravity", "Start Antigravity", "Start Antigravity (early support)", glyph);
            AgentLaunchMenu.Attach(button, "AntigravityLaunchMenu", "Start Antigravity", () => LaunchPresets(InTerminal(), AgentChats.Find(AntigravityManifest.Id)?.PermissionModes(AntigravityManifest.Id) ?? []), preset => _ = StartAsync(workspace, group, preset, button));
            // The plugin is on by default, so its button shows only to someone who has Antigravity here or asked for its terminal.
            void Follow()
            {
                button.IsVisible = InTerminal() || status is { Installed: true } || AgentChats.Find(AntigravityManifest.Id) is not null;
                glyph.Content = Glyph(16);
            }
            Follow();
            button.AttachedToVisualTree += (_, _) => { Follow(); statusChanged += Follow; AgentChats.Changed += Follow; };
            button.DetachedFromVisualTree += (_, _) => { statusChanged -= Follow; AgentChats.Changed -= Follow; };
            return button;
        }));
        AgentChats.Changed += context.Invalidate;

        // Core reads decorations again on invalidation, not on agent records, so an agy that comes or goes invalidates.
        context.WatchHost(host => string.Join("\n", host.Terminals.SelectMany(pair =>
            pair.Value.Where(tab => tab.Agent?.Kind == AntigravityManifest.Id).Select(tab => pair.Key + "\t" + tab.TabKey))), (now, before) =>
            {
                foreach (var gone in before.Split('\n', StringSplitOptions.RemoveEmptyEntries).Except(now.Split('\n')).Select(line => line.Split('\t')))
                {
                    store.Drop(gone[0], gone[1]);
                    last.Remove((gone[0], gone[1]));
                }
                context.Invalidate();
            });
        context.TabDecoration(tab =>
        {
            if (tab is not TerminalTabRef terminal || !AgentConfigPane.Runs(context, tab, AntigravityManifest.Id)) return null;
            store.Ensure(terminal.WorkspaceId);
            return new TabDecoration
            {
                Icon = AntigravityManifest.Icon,
                IconSvg = AgentChats.Find(AntigravityManifest.Id)?.IconOf(AntigravityManifest.Id),
                Adornment = () => new AgentStatusBadge("TerminalAntigravityStatus", AntigravityManifest.ShortName, () => store.TabStatus(terminal.WorkspaceId, terminal.TabKey),
                    listener => store.Changed += listener, listener => store.Changed -= listener),
                IsWorking = () => store.Of(terminal.WorkspaceId, terminal.TabKey)?.Activity == AntigravityActivity.Running
            };
        });
        string? ConversationOf(TerminalTabRef terminal) => context.Host().Terminals.GetValueOrDefault(terminal.WorkspaceId)?
            .FirstOrDefault(item => item.TabKey == terminal.TabKey)?.Agent is { Kind: AntigravityManifest.Id, SessionId: { Length: > 0 } id } ? id : null;
        context.TerminalTabAction(new("copy-session-id", terminal => ConversationOf(terminal) is null ? null : "Copy session ID",
            terminal => { if (ConversationOf(terminal) is { } id) context.CopyText(id, "Copied session ID"); }));
        var ide = new AgentIdeUI(context);
        context.TerminalAccessory(new(terminal => new AntigravityTerminalFacts(context, store, ide, terminal)));
        _ = Probe();
        return () => { settingsWatch.Dispose(); AgentChats.Changed -= context.Invalidate; };
    }
}