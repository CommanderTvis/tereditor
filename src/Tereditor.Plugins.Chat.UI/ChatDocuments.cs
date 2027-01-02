using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Chat.UI;

/// <summary>Registers an agent's chat document and opens chats into it: the launcher, resume and fork all end at <see cref="Open"/>.</summary>
internal static class ChatDocuments
{
    /// <summary>Registers the agent's chat document; <paramref name="readFile"/> reads a workspace file for the diff of a proposed edit.</summary>
    public static IDisposable Register(IPluginUIContext context, IChatClient client, ChatAgent agent, Func<string, string, Task<string>> readFile, Func<string, Task<string?>>? noticeRequest = null)
    {
        var selection = new SelectionSource();
        var watch = context.Editors.OnEvent(change => selection.Observe(change, editor => context.Editors.List(editor.WorkspaceId).Any(listed => listed.Id == editor.Id)));
        context.Document(new PluginDocumentRegistration(agent.Scheme,
            props =>
            {
                var view = new ChatView(Environment(context, client, agent, readFile, props.WorkspaceId, selection, noticeRequest), props.WorkspaceId, props.Id);
                var chat = (agent.Scheme, props.WorkspaceId, props.Id);
                view.AttachedToVisualTree += (_, _) => Shown(chat, true);
                view.DetachedFromVisualTree += (_, _) => Shown(chat, false);
                return view;
            })
        {
            Icon = agent.Icon,
            // A chat tab hosts the same embedded companion panes as a terminal (the visualize view, for one).
            HostsCompanions = true,
            // Beside another document the chat keeps a width its text and composer can use.
            MinWidth = ChatView.MinDocumentWidth,
            // Closing the tab ends the child process; the transcript stays on disk and reopening the chat resumes it.
            Closed = props => { Ended((agent.Scheme, props.WorkspaceId, props.Id)); ChatView.ForgetChat(props.WorkspaceId, props.Id); _ = CloseAsync(context, client, props); },
            Rename = (props, title) => _ = RenameAsync(context, client, props, title)
        });
        return watch;
    }

    // The chat documents on screen, latest first, and those whose tab was closed: what the Agent pane describes. UI thread only.
    private static readonly List<(string Scheme, string WorkspaceId, string ChatId)> onScreen = [];
    private static readonly HashSet<(string Scheme, string WorkspaceId, string ChatId)> ended = [];

    /// <summary>A chat document came on screen, left it or was closed. Raised later on the UI thread, never during a layout pass.</summary>
    public static event Action? Changed;

    /// <summary>The chats of the agent that are on screen in the workspace, the latest first.</summary>
    public static IEnumerable<string> OnScreen(string scheme, string workspaceId) =>
        onScreen.Where(chat => chat.Scheme == scheme && chat.WorkspaceId == workspaceId).Select(chat => chat.ChatId);

    /// <summary>Whether the chat's tab was closed and not opened again.</summary>
    public static bool IsEnded(string scheme, string workspaceId, string chatId) => ended.Contains((scheme, workspaceId, chatId));

    private static void Shown((string, string, string) chat, bool shown)
    {
        onScreen.Remove(chat);
        if (shown)
        {
            onScreen.Insert(0, chat);
            ended.Remove(chat);
        }
        Announce();
    }

    private static void Ended((string, string, string) chat)
    {
        onScreen.Remove(chat);
        ended.Add(chat);
        Announce();
    }

    private static void Announce() => Avalonia.Threading.Dispatcher.UIThread.Post(() => Changed?.Invoke());

    private static async Task CloseAsync(IPluginUIContext context, IChatClient client, PluginDocumentProps props)
    {
        try { await client.RequestAsync(ChatContract.Close, new ChatKey(props.WorkspaceId, props.Id)); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            context.Notify(PluginNotificationKind.Error, "Couldn't end the chat's session", ChatErrors.Text(error));
        }
    }

    private static async Task RenameAsync(IPluginUIContext context, IChatClient client, PluginDocumentProps props, string title)
    {
        try { await client.RequestAsync(ChatContract.SetTitle, new ChatSetParams(props.WorkspaceId, props.Id, title)); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            context.Notify(PluginNotificationKind.Error, "Couldn't rename the chat", ChatErrors.Text(error));
        }
    }

    /// <summary>The last selection each editor reported: the source the terminal's IDE context shares.</summary>
    internal sealed class SelectionSource
    {
        private readonly Dictionary<string, EditorSelection?> selections = [];
        private readonly PluginDocumentSelection documents = new();

        public void Observe(EditorEvent editorEvent, Func<EditorRef, bool> isListed)
        {
            if (editorEvent is EditorSelectionEvent selected) selections[selected.Editor.Id] = selected.Selection;
            documents.Observe(editorEvent, isListed);
        }

        /// <summary>What a selection in a plugin's own document (not an open editor) says: its file and lines, until a real editor is selected in or activated.</summary>
        public ChatSelection? Document(string workspaceId) =>
            documents.For(workspaceId) is { } held ? new ChatSelection(held.Editor.Path, held.Selection.StartLine, held.Selection.EndLine, true) : null;

        public ChatSelection? For(EditorRef? editor, string workspaceId)
        {
            if (editor is not { Kind: EditorKind.File } || editor.WorkspaceId != workspaceId) return null;
            return selections.GetValueOrDefault(editor.Id) switch
            {
                { Text.Length: > 0, Mapped: false } quoted => new ChatSelection(editor.Path, 1, 1, false) { Quote = quoted.Text },
                { Text.Length: > 0 } chosen => new ChatSelection(editor.Path, chosen.StartLine, chosen.EndLine, true),
                _ => new ChatSelection(editor.Path, 1, 1, false)
            };
        }
    }

    public static ChatEnvironment Environment(IPluginUIContext context, IChatClient client, ChatAgent agent, Func<string, string, Task<string>> readFile, string workspaceId, SelectionSource selection, Func<string, Task<string?>>? noticeRequest = null) => new(client, agent)
    {
        RunRequest = noticeRequest ?? (_ => Task.FromResult<string?>("This chat cannot do that.")),
        // A proposal opens tereditor's own diff of the file against the text the call would write; a call that already ran shows the file's changes.
        OpenDiff = request => OpenDiffAsync(context, readFile, workspaceId, request),
        ReadFile = path => readFile(workspaceId, path),
        OpenFile = async path => { if (path.Length > 0) await context.Editors.OpenAsync(workspaceId, path); },
        OpenFileAt = async (path, line, column) => { if (path.Length > 0) await context.Editors.OpenAsync(workspaceId, path, new() { Line = line > 0 ? line : null, Column = line > 0 && column > 0 ? column : null }); },
        OpenFileIn = async (root, path, line, column) => { if (path.Length > 0) await context.Editors.OpenAsync(root, path, new() { Line = line > 0 ? line : null, Column = line > 0 && column > 0 ? column : null }); },
        OpenLink = url => Launch(url),
        RunInTerminal = async command =>
        {
            try { await context.OpenTerminalAsync(workspaceId, new TerminalOpenOptions { Command = command }); }
            catch (Exception error) when (error is not OperationCanceledException) { context.Notify(PluginNotificationKind.Error, "Couldn't open the terminal", error.Message); }
        },
        ModelPreference = context.Preference("chat-models"),
        ComposerPreference = context.Preference("chat-composer"),
        ChipChoices = agent.ChipChoices ?? ChatChipChoices.InMemory(),
        ZoomPreference = context.Preference("chat-zoom"),
        WorkspaceChips = () => context.WorkspaceChips(workspaceId),
        ActiveSelection = () => selection.Document(workspaceId) ?? selection.For(context.Editors.Active, workspaceId),
        WatchSelection = changed => context.Editors.OnEvent(editorEvent => { if (editorEvent is EditorSelectionEvent or EditorLifecycleEvent) changed(); }),
        PickFile = async () => await context.PickFileAsync(new FilePickOptions(workspaceId)),
        PickFolder = async () => await context.PickFileAsync(new FilePickOptions(workspaceId, true)),
        Notify = context.Notify,
        TurnOnRuntime = (kind, token) => context.TurnOnRuntimeAsync(kind, token).AsTask(),
        OpenChat = (chatId, title, open) => Open(context, agent, workspaceId, chatId, title, open)
    };

    private static async Task OpenDiffAsync(IPluginUIContext context, Func<string, string, Task<string>> readFile, string workspaceId, ChatDiffRequest request)
    {
        if (request.Path.Length == 0) return;
        if (request.Propose is null)
        {
            await context.Editors.OpenAsync(workspaceId, request.Path);
            context.SetDiffScope(workspaceId, new UncommittedDiffScope());
            return;
        }
        var current = "";
        try { current = await readFile(workspaceId, request.Path); }
        catch (Exception error) when (error is PluginCallException or IOException) { }
        await context.OpenTextDiffAsync(workspaceId, request.Path, request.Propose(current));
    }

    private static void Launch(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception) { }
    }

    /// <summary>Opens a chat tab; the open params wait for the view that mounts it.</summary>
    public static void Open(IPluginUIContext context, ChatAgent agent, string workspaceId, string chatId, string title, ChatOpenParams? open = null,
        string? prompt = null, IReadOnlyList<string>? images = null)
    {
        // Two processes writing one transcript would mix two conversations: a session a terminal of this workspace runs is not resumed here.
        if (agent.TerminalKind.Length > 0 && open?.ResumeSessionId is { } session && open.Fork != true &&
            context.Host().Terminals.GetValueOrDefault(workspaceId)?.Any(tab => tab.Agent is { SessionId: { } running } agentTab && agentTab.Kind == agent.TerminalKind && running == session) == true)
        {
            context.Notify(PluginNotificationKind.Error, "That conversation is running in a terminal", "Close that terminal first, or fork it from the sessions list.");
            return;
        }
        if (open is not null) ChatLaunches.Put(open with { WorkspaceId = workspaceId, ChatId = chatId }, prompt, images);
        _ = OpenAsync(context, agent, workspaceId, chatId, title);
    }

    private static async Task OpenAsync(IPluginUIContext context, ChatAgent agent, string workspaceId, string chatId, string title)
    {
        try { await context.OpenDocumentAsync(workspaceId, agent.Scheme, chatId, title); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            context.Notify(PluginNotificationKind.Error, "Couldn't open the chat", ChatErrors.Text(error));
        }
    }

    /// <summary>
    /// What a start does instead of opening a chat when the agent's program is neither downloaded nor on PATH: it says why and shows the
    /// agent's settings page, which downloads only on a click. Every agent's chat starts refuse this way; a restored tab shows the start's error.
    /// </summary>
    public static void Refuse(IPluginUIContext context, string agent, string reason, string settingsOf)
    {
        void Tell()
        {
            context.Notify(PluginNotificationKind.Error, agent + " cannot start a chat", reason);
            context.OpenSettings(UiPages.PluginSection(settingsOf));
        }
        if (Dispatcher.UIThread.CheckAccess()) Tell();
        else Dispatcher.UIThread.Post(Tell);
    }

    public static string NewId() => "chat-" + Guid.NewGuid().ToString("N")[..12];
}