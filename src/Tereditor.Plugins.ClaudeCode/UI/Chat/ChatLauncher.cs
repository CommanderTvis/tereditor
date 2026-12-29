using Avalonia.Controls;
using Avalonia.Controls.Primitives;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat.UI;

namespace Tereditor.Plugins.ClaudeCode.UI.Chat;

/// <summary>Starts Claude Code as a chat tab when the setting says so, from the same presets the terminal launcher offers.</summary>
internal static class ChatLauncher
{
    /// <summary>Presets a chat can honour; anything else (teleport, free-form flags) still starts the terminal.</summary>
    public static bool Handles(string args)
    {
        var words = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0 || words is ["--continue"] or ["--resume"] or ["--resume", "--fork-session"] or ["--model", _];
    }

    public static ChatOpenParams Params(string workspaceId, string chatId, ClaudeCodeSettings settings, string args, string? permissionMode, bool? chrome = null, bool? codeMode = null)
    {
        var words = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var model = words is ["--model", var named] ? named : settings.Model;
        return new ChatOpenParams(workspaceId, chatId)
        {
            Model = model.Length > 0 ? model : null,
            Effort = settings.Effort.Length > 0 ? settings.Effort : null,
            PermissionMode = permissionMode is { Length: > 0 } ? permissionMode : null,
            Chrome = chrome,
            CodeMode = codeMode
        };
    }

    /// <summary>Looks for the program now, not at the last probe; an answer that cannot decide lets the chat start.</summary>
    public static async Task<bool> RefusedAsync(IPluginUIContext context)
    {
        AgentInstall install;
        try { install = await Task.Run(async () => await context.RequestAsync(ClaudeCodeContract.Installed, new NoParams())); }
        catch (Exception error) when (error is not OperationCanceledException) { return false; }
        if (install.Reason("Claude Code") is not { } reason) return false;
        ChatDocuments.Refuse(context, "Claude Code", reason, ClaudeCodeContract.Id);
        return true;
    }

    /// <summary>The launcher's <c>Open</c>: Create-workspace and Project Home starts, in Chat mode, open a chat tab with the opening prompt.</summary>
    public static async ValueTask<bool> OpenFromLauncher(IPluginUIContext context, string workspaceId, LauncherCommandOptions options)
    {
        var settings = context.Settings<ClaudeCodeSettings>();
        if (settings.Mode != ClaudeCodeMode.Chat) return false;
        // Handled even when refused: the caller would otherwise start a terminal.
        if (await RefusedAsync(context)) return true;
        var open = Params(workspaceId, ChatDocuments.NewId(), settings, options.Model is { } model ? "--model " + model : "", settings.PermissionMode) with { ResumeSessionId = options.ResumeSessionId };
        ChatDocuments.Open(context, ClaudeChat.Agent(context), workspaceId, open.ChatId, "Claude Code", open, options.InitialPrompt, options.Images);
        return true;
    }

    public static async Task StartAsync(IPluginUIContext context, IChatClient client, string workspaceId, string args, string? permissionMode, Control anchor, bool? chrome = null, bool? codeMode = null)
    {
        if (await RefusedAsync(context)) return;
        var settings = context.Settings<ClaudeCodeSettings>();
        var open = Params(workspaceId, ChatDocuments.NewId(), settings, args, permissionMode, chrome, codeMode);
        if (args.StartsWith("--continue", StringComparison.Ordinal) || args.StartsWith("--resume", StringComparison.Ordinal))
        {
            ChatSessionList sessions;
            try { sessions = await client.RequestAsync(ChatContract.Sessions, new ChatSessionsParams(workspaceId)); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                context.Notify(PluginNotificationKind.Error, "Couldn't list sessions", ChatErrors.Text(error));
                return;
            }
            var fork = args.Contains("--fork-session", StringComparison.Ordinal);
            if (args.StartsWith("--continue", StringComparison.Ordinal))
            {
                // A session another tab runs is focused, never started a second time.
                if (sessions.Sessions.FirstOrDefault() is { ChatId: { } running } busy) ChatDocuments.Open(context, ClaudeChat.Agent(context), workspaceId, running, busy.Title);
                else if (sessions.Sessions.FirstOrDefault() is { } latest) ChatDocuments.Open(context, ClaudeChat.Agent(context), workspaceId, open.ChatId, latest.Title, open with { ResumeSessionId = latest.SessionId });
                else ChatDocuments.Open(context, ClaudeChat.Agent(context), workspaceId, open.ChatId, "Claude Code", open);
                return;
            }
            // The chat's own "Past conversations" list, anchored on the launcher control.
            var flyout = new Flyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
            var width = Math.Clamp(TopLevel.GetTopLevel(anchor)?.ClientSize.Width - 32 ?? ChatView.MenuMaxWidth, 280, ChatView.MenuMaxWidth);
            flyout.Content = ChatView.BuildSessionList(sessions.Sessions, session =>
            {
                flyout.Hide();
                if (session.ChatId is { } running && !fork) ChatDocuments.Open(context, ClaudeChat.Agent(context), workspaceId, running, session.Title);
                else ChatDocuments.Open(context, ClaudeChat.Agent(context), workspaceId, open.ChatId, session.Title, open with { ResumeSessionId = session.SessionId, Fork = fork ? true : null });
            }, DateTime.Now, null, "", 360, width).Panel;
            ChatPopup.Show(flyout, anchor);
            return;
        }
        ChatDocuments.Open(context, ClaudeChat.Agent(context), workspaceId, open.ChatId, "Claude Code", open);
    }
}