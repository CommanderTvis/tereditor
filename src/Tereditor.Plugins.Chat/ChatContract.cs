using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Chat;

// Chat mode: an agent driven headless by its plugin's host (Claude Code over stream-json is the first), shown as a conversation. The host owns the
// child process and folds its events into an ordered, id-keyed list of items; the UI renders that list and sends
// requests back. Both halves agree on the records below and nothing else.

public sealed record Ack(bool Ok = true);

/// <summary>Where a chat is in its turn cycle.</summary>
public enum ChatStatus { Starting, Idle, Running, AwaitingPermission, Failed, Exited }

/// <summary>What a chat's tab shows beside its name: a spinner while a turn runs, a quiet mark while the chat waits for the user, nothing otherwise.</summary>
public enum ChatActivity { Idle, Working, Attention }

public enum ChatToolState { Pending, Running, Done, Failed, Denied }

public enum ChatNoticeLevel { Info, Warning, Error }

public enum ChatTaskKind { Subagent, Workflow, Monitor, Shell, Other }

public enum ChatTaskStatus { Running, Done, Failed, Stopped }

public enum ChatPermissionDecision { Pending, Allowed, Denied }

/// <summary>One entry of a chat's conversation. Ids are stable, so an update to an item replaces it in place.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(ChatUserItem), "user")]
[JsonDerivedType(typeof(ChatAssistantItem), "assistant")]
[JsonDerivedType(typeof(ChatThinkingItem), "thinking")]
[JsonDerivedType(typeof(ChatToolItem), "tool")]
[JsonDerivedType(typeof(ChatPermissionItem), "permission")]
[JsonDerivedType(typeof(ChatQuestionItem), "question")]
[JsonDerivedType(typeof(ChatNoticeItem), "notice")]
[JsonDerivedType(typeof(ChatResultItem), "result")]
public abstract record ChatItem(string Id, long Seq)
{
    /// <summary>The <c>tool_use</c> id of the subagent call this item happened inside; null at the top level. Items nest under it.</summary>
    public string? ParentId { get; init; }

    /// <summary>The CLI's message uuid, the handle rewind and fork take; null for items that are not a message of their own.</summary>
    public string? Uuid { get; init; }
}

public sealed record ChatAttachment(string Name, string Path)
{
    /// <summary>For a chip drawn from the IDE (a selection or an opened file): the line range, when the CLI sent one.</summary>
    public int? StartLine { get; init; }
    public int? EndLine { get; init; }
    /// <summary>"image", "document", "selection", "file" or null for a mention.</summary>
    public string? Kind { get; init; }
    /// <summary>
    /// For an image or PDF the UI machine holds: its bytes, sent over the wire so a host on another machine needs no path. The host hands
    /// them to the CLI as a base64 <c>image</c> or <c>document</c> block and never keeps them in the transcript. At most <see cref="MaxDataBytes"/>.
    /// </summary>
    public byte[]? Data { get; init; }
    /// <summary>The media type of <see cref="Data"/>, such as <c>image/png</c> or <c>application/pdf</c>.</summary>
    public string? MediaType { get; init; }
    /// <summary>For a "selection" chip of text selected in a rendered preview, which maps to no source lines: the selected text. An agent that takes structured context gets it with the file.</summary>
    public string? Quote { get; init; }
    public const int MaxDataBytes = 8 * 1024 * 1024;
}

/// <summary>
/// The <c>@path</c> mentions of a prompt, shared by the composer's chips and by hosts that turn them into file references. Claude Code
/// reads <c>@path</c> and <c>@"…"</c> out of the prompt itself and expands <c>~</c> against the home of the computer it runs on (read
/// from its bundle, not run in a stream-json session).
/// </summary>
public static class ChatMentions
{
    /// <summary>A finished <c>@path</c>, <c>@"path with spaces"</c> or either followed by <c>#L10-20</c>.</summary>
    public static readonly System.Text.RegularExpressions.Regex Pattern = new(@"(?<=^|\s)@(?:""(?<q>[^""]*)""|(?<p>[^\s""]+))(?<r>#L\d+(?:-\d+)?)?(?=\s)", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The mentions in a text as (path, range text such as <c>#L3-5</c> or empty, the span in the text), the range split off an unquoted path.</summary>
    public static IReadOnlyList<(string Path, string Range, int Start, int Length)> Parse(string text)
    {
        var found = new List<(string, string, int, int)>();
        foreach (System.Text.RegularExpressions.Match match in Pattern.Matches(text))
        {
            var path = match.Groups["q"].Success ? match.Groups["q"].Value : match.Groups["p"].Value;
            var range = match.Groups["r"].Success ? match.Groups["r"].Value : "";
            if (range.Length == 0 && System.Text.RegularExpressions.Regex.Match(path, @"#L\d+(?:-\d+)?$") is { Success: true } tail) { range = tail.Value; path = path[..^range.Length]; }
            found.Add((path, range, match.Index, match.Length));
        }
        return found;
    }
}

/// <summary>Who a user-role frame came from, as the CLI says it (<c>origin</c>). Absent means a human typed it.</summary>
public sealed record ChatOrigin(string Kind)
{
    public string? Name { get; init; }
    public string? SenderTaskId { get; init; }
    public string? Subkind { get; init; }
}

public sealed record ChatUserItem(string Id, long Seq, string Text) : ChatItem(Id, Seq)
{
    public IReadOnlyList<ChatAttachment>? Attachments { get; init; }
    /// <summary>Waiting for the host to send it after the active turn ends.</summary>
    public bool Queued { get; init; }
    /// <summary>The prompt was injected while the turn ran and ran at once ("Ran at once, while Claude was working.").</summary>
    public bool RanAhead { get; init; }
    /// <summary>Not typed by a human (a channel, plugin or SDK prompt); null for a human prompt.</summary>
    public ChatOrigin? Origin { get; init; }
}

/// <summary>Markdown, growing while <see cref="Streaming"/>.</summary>
public sealed record ChatAssistantItem(string Id, long Seq, string Text) : ChatItem(Id, Seq)
{
    public bool Streaming { get; init; }
    /// <summary>A2UI 1.0 messages the reply carried as an <c>application/a2ui+json</c> block, as JSON Lines (<see cref="ChatA2ui"/>); drawn under the text.</summary>
    public string? A2ui { get; init; }
}

public sealed record ChatThinkingItem(string Id, long Seq, string Text) : ChatItem(Id, Seq)
{
    public bool Streaming { get; init; }
    /// <summary>The CLI's running token estimate while it streams (<c>thinking_tokens</c>).</summary>
    public long? Tokens { get; init; }
    /// <summary>How long the block took, from its first delta to its end; null for one read from a transcript. The view says "Thought for Ns".</summary>
    public long? DurationMs { get; init; }
}

/// <summary>A tool call and its result. Output beyond the wire limit is cut and fetched whole with <see cref="ChatContract.ItemDetail"/>.</summary>
public sealed record ChatToolItem(string Id, long Seq, string Name, JsonElement Input, ChatToolState State) : ChatItem(Id, Seq)
{
    /// <summary>One line the collapsed card shows: the command, the path, the pattern.</summary>
    public string? Summary { get; init; }
    public string? Output { get; init; }
    public bool OutputTruncated { get; init; }
    /// <summary>For an edit or write: the file the call changes, so the card can open the IDE diff.</summary>
    public string? FilePath { get; init; }
    /// <summary>The one-based line of the file where the call's change starts, or where it read, once the agent says; the card opens the file there.</summary>
    public int? FileLine { get; init; }
    /// <summary>The subagent, workflow or background task this call started, when it started one.</summary>
    public string? TaskId { get; init; }
    /// <summary>The started task's latest status, kept on the call so its card shows how a background workflow or monitor is doing.</summary>
    public ChatTaskStatus? TaskStatus { get; init; }
    /// <summary>The task's summary (its notification's, else the latest progress line).</summary>
    public string? TaskSummary { get; init; }
    /// <summary>The task's final result text from its completion notification.</summary>
    public string? TaskResult { get; init; }
    /// <summary>How long the task ran, once it ended and the agent said.</summary>
    public long? TaskDurationMs { get; init; }
    /// <summary>For a Workflow call: its phases in order, from the progress the CLI streams. Null when none arrived.</summary>
    public IReadOnlyList<string>? WorkflowPhases { get; init; }
    /// <summary>For a Workflow call: the agents its script has spawned so far, in spawn order. Null when no progress arrived.</summary>
    public IReadOnlyList<ChatWorkflowAgent>? WorkflowAgents { get; init; }
    /// <summary>A2UI 1.0 messages in the call's result (an <c>application/a2ui+json</c> resource, or output that is only A2UI messages), as JSON Lines; drawn under the card.</summary>
    public string? A2ui { get; init; }
    /// <summary>How the card draws: an ordinary tool card, a script card, or a quiet wait row. The agent's plugin sets it; a client that does not know it draws a tool card.</summary>
    public ChatToolDisplay Display { get; init; }
    /// <summary>For a script card: its output read into parts. Null until a result arrives or when the result had no shape the plugin knows.</summary>
    public ChatScriptOutput? Script { get; init; }
    /// <summary>For a wait row: the events its result delivered, in order.</summary>
    public IReadOnlyList<ChatScriptEvent>? Events { get; init; }
}

/// <summary>How a tool call is drawn. <see cref="Script"/> is a call that runs code the agent wrote (Claude Code's code mode REPL); <see cref="Wait"/> is a call that only waits for events (its Poll).</summary>
public enum ChatToolDisplay { Card, Script, Wait }

/// <summary>
/// What a script printed and returned, read out of the agent's own wrapper by its plugin. Every text is decoded for display. A script still running
/// after its call returned has <see cref="Dispatched"/> set and gets its parts once its result arrives as an event.
/// </summary>
public sealed record ChatScriptOutput
{
    /// <summary>The agent's number for this run of a script ("#3"), when it gave one.</summary>
    public int? Eval { get; init; }
    /// <summary>The call returned a receipt while the script kept running.</summary>
    public bool Dispatched { get; init; }
    /// <summary>A dispatched script's result has arrived; <see cref="SettledIn"/> names the row that delivered it.</summary>
    public bool Settled { get; init; }
    public string? SettledIn { get; init; }
    /// <summary>The lines the script logged, joined by newlines.</summary>
    public string? Logs { get; init; }
    /// <summary>How many lines <see cref="Logs"/> has in full when the wire cut it at <see cref="ChatContract.OutputLimit"/>; null when it is whole.</summary>
    public int? LogsLines { get; init; }
    /// <summary>The returned value as text; JSON is indented when <see cref="ValueIsJson"/> is set.</summary>
    public string? Value { get; init; }
    public bool ValueIsJson { get; init; }
    /// <summary>As <see cref="LogsLines"/>, for <see cref="Value"/>.</summary>
    public int? ValueLines { get; init; }
    /// <summary>The error the script threw, its first line first; the stack trace apart.</summary>
    public string? Error { get; init; }
    public string? Stack { get; init; }
    /// <summary>The tools the script called, by name, when the agent listed them.</summary>
    public IReadOnlyList<string>? Tools { get; init; }
    /// <summary>Anything else the result said (notes on refused calls, late output), as plain text.</summary>
    public string? Notes { get; init; }
}

/// <summary>One event a wait delivered: its kind as the agent names it, a short label for the row's one-line summary, and its text.</summary>
public sealed record ChatScriptEvent(string Kind, string Label)
{
    public string? Text { get; init; }
    /// <summary>For a script's result: the run's number, its parts and the call that started it, when that call is in the conversation.</summary>
    public int? Eval { get; init; }
    public ChatScriptOutput? Output { get; init; }
    public string? CallId { get; init; }
    /// <summary>The event carries a message the user sent, which is drawn as the user's and never as the assistant's.</summary>
    public bool FromUser { get; init; }
}

public enum ChatAgentState { Queued, Running, Done, Failed }

/// <summary>One agent a workflow spawned, from a <c>workflow_progress</c> entry.</summary>
public sealed record ChatWorkflowAgent(int Index, string Label, ChatAgentState State)
{
    public string? Phase { get; init; }
    /// <summary>What a running agent last did (its last tool and what it touched).</summary>
    public string? Activity { get; init; }
    /// <summary>A finished agent's result, cut short.</summary>
    public string? Result { get; init; }
    public string? Error { get; init; }
    /// <summary>How long the agent ran, once it finished and the CLI named both times.</summary>
    public long? DurationMs { get; init; }
}

/// <summary>The CLI asking whether a tool may run (a <c>can_use_tool</c> control request), and the answer once given.</summary>
public sealed record ChatPermissionItem(string Id, long Seq, string RequestId, string ToolName, JsonElement Input) : ChatItem(Id, Seq)
{
    public string? Title { get; init; }
    public string? Description { get; init; }
    /// <summary>The CLI's own "always allow" suggestions, echoed back when the user picks one.</summary>
    public JsonElement? Suggestions { get; init; }
    public ChatPermissionDecision Decision { get; init; }
    /// <summary>The card's question, as the extension words it for the tool ("Allow this bash command?", "Make this edit to a.cs?").</summary>
    public string? Prompt { get; init; }
    /// <summary>The label of the "don't ask again" answer without its destination ("Yes, allow Bash(ls)"); null when the CLI offered no suggestion.</summary>
    public string? AlwaysLabel { get; init; }
    /// <summary>Whether <see cref="AlwaysLabel"/> is followed by " for destination" (a rule or directory) or stands alone (a mode change).</summary>
    public bool AlwaysScoped { get; init; }
    /// <summary>The destination the CLI suggested, one of <see cref="ChatPermissionDestinations"/>.</summary>
    public string? DefaultDestination { get; init; }
    public IReadOnlyList<ChatDestination> Destinations { get; set; } = [];
    /// <summary>The agent's tool kind (ACP: read, edit, execute...); null for Claude Code.</summary>
    public string? ToolKind { get; init; }
    /// <summary>The files the agent says the call touches (ACP <c>locations</c>), with a line when it gave one ("a.cs:12").</summary>
    public IReadOnlyList<string> Locations { get; set; } = [];
    /// <summary>The file changes the call would make (ACP diff content); a new file has no <see cref="ChatPermissionDiff.OldText"/>.</summary>
    public IReadOnlyList<ChatPermissionDiff> Diffs { get; set; } = [];
    /// <summary>The answers the agent offered, in its order. When not empty the card shows exactly these, and <see cref="ChatAnswerParams.OptionId"/> names the chosen one, without a reason box: ACP cannot carry a reason.</summary>
    public IReadOnlyList<ChatPermissionOption> Options { get; set; } = [];
}

/// <summary>One answer of a permission request: the agent's id and label, and its kind (allow_once, allow_always, reject_once, reject_always).</summary>
public sealed record ChatPermissionOption(string Id, string Label, string Kind)
{
    /// <summary>A warning the agent attached to this answer (Antigravity's "allow always" for a risky tool), as plain text the card shows under it; empty for none.</summary>
    public string Warning { get; init; } = "";
}

public sealed record ChatPermissionDiff(string Path, string? OldText, string NewText);

public sealed record ChatDestination(string Key, string Label, string Tooltip);

public static class ChatPermissionDestinations
{
    public const string LocalSettings = "localSettings";
    public const string UserSettings = "userSettings";
    public const string ProjectSettings = "projectSettings";
    public const string Session = "session";
    public const string CliArg = "cliArg";
}

public sealed record ChatSection(string Label, string Text);

public sealed record ChatQuestionOption(string Label, string? Description = null)
{
    /// <summary>Markdown the question's side pane shows while the option is hovered; only single-select questions use it.</summary>
    public string? Preview { get; init; }
}

/// <summary>One question of an <c>AskUserQuestion</c> call: choose one option, or several when <see cref="MultiSelect"/>; "Other" is free text.</summary>
public sealed record ChatQuestion(string Question, IReadOnlyList<ChatQuestionOption> Options)
{
    public string? Header { get; init; }
    public bool MultiSelect { get; init; }
    /// <summary>For a question without options (an extension's input or editor dialog): the text box's hint, its starting text, and whether it takes several lines.</summary>
    public string? Placeholder { get; init; }
    public string? Prefill { get; init; }
    public bool Multiline { get; init; }
}

/// <summary>
/// The CLI asking the user questions (an <c>AskUserQuestion</c> <c>can_use_tool</c> request). It is answered with
/// <see cref="ChatContract.AnswerQuestion"/>, not <see cref="ChatContract.Answer"/>. <see cref="Decision"/> is Allowed once
/// answered (with <see cref="Answers"/>, keyed by question text, a multi-select answer being its labels joined by ", ") and
/// Denied when cancelled or superseded.
/// </summary>
public sealed record ChatQuestionItem(string Id, long Seq, string RequestId, IReadOnlyList<ChatQuestion> Questions) : ChatItem(Id, Seq)
{
    /// <summary>Once settled: "answered", "declined" (with <see cref="Reason"/>), "no-answer" or "session-ended"; null while pending.</summary>
    public string? Outcome { get; init; }
    public string? Reason { get; init; }
    public string? ToolUseId { get; init; }
    public ChatPermissionDecision Decision { get; init; }
    public IReadOnlyDictionary<string, string>? Answers { get; init; }
}

/// <summary>What a notice is about, so the view can draw the compaction line or the failure card instead of a plain line.</summary>
public static class ChatNoticeKinds
{
    /// <summary>The conversation was compacted; <see cref="ChatNoticeItem.Text"/> says why and how much.</summary>
    public const string Compaction = "compaction";
    /// <summary>A turn ended in an error; <see cref="ChatNoticeItem.Retryable"/> says whether sending the last prompt again may help.</summary>
    public const string Failure = "failure";
    /// <summary>The CLI is retrying a failed API request.</summary>
    public const string Retry = "retry";
    /// <summary>The CLI or tereditor restarted the child (an effort change, a rewind).</summary>
    public const string Restart = "restart";
    /// <summary>"Interrupted" or "Tool interrupted": the CLI's interrupt marker line.</summary>
    public const string Interrupt = "interrupt";
    /// <summary>A background task's notification: Text is its summary, the sections the details.</summary>
    public const string TaskNotification = "task-notification";
    /// <summary>A message from another session, agent, teammate or channel; collapsed row with the sender in Label.</summary>
    public const string Peer = "peer";
    /// <summary>A slash-command record: Text is "/cmd args", the sections its parts.</summary>
    public const string Command = "command";
    /// <summary>A slash command's local output; Level Error for stderr; Detail holds the whole text of a multi-line result.</summary>
    public const string CommandResult = "command-result";
    /// <summary>A terminal command's output with Output, Error output and Exit code sections.</summary>
    public const string BashOutput = "bash-output";
    /// <summary>A wrapped notice (command caveat, teammate message, tick, MCP update); Label names it, Detail has the body.</summary>
    public const string Wrapped = "wrapped";
    /// <summary>IDE diagnostics the CLI attached after a tool call.</summary>
    public const string Diagnostics = "diagnostics";
    /// <summary>The CLI fell back to another model after a refusal.</summary>
    public const string RefusalFallback = "refusal-fallback";
    /// <summary>A note that follows a prompt or action ("Ran at once, while Claude was working.", a rewind's skipped files).</summary>
    public const string Meta = "meta";
    /// <summary>Lines that could not be shown, coalesced into one notice.</summary>
    public const string Skipped = "skipped";
    /// <summary>
    /// A <c>/btw</c> side question: Label is the question, Text the answer (Markdown), Running while it is answered, Level Error when it failed.
    /// It is never part of the conversation: the agent does not see it, a revival does not bring it back, and <see cref="ChatContract.DismissSide"/> drops it.
    /// </summary>
    public const string SideAnswer = "side-answer";
    /// <summary>
    /// The agent's servers, one row each (<see cref="ChatNoticeItem.Servers"/>) with its state and buttons; Label is the title, Text a line under it.
    /// The host answers a command such as <c>/mcp</c> with it and keeps it current. It is never part of the conversation.
    /// </summary>
    public const string Servers = "servers";
}

public sealed record ChatNoticeItem(string Id, long Seq, ChatNoticeLevel Level, string Text) : ChatItem(Id, Seq)
{
    /// <summary>One of <see cref="ChatNoticeKinds"/>; null for a plain notice. (Not named Kind: that is the wire discriminator.)</summary>
    public string? Category { get; init; }
    /// <summary>For a failure: the result subtype that ended the turn (such as <c>error_during_execution</c>).</summary>
    public string? Subtype { get; init; }
    /// <summary>For a failure: whether resending the last prompt is a sensible recovery.</summary>
    public bool? Retryable { get; init; }
    /// <summary>The collapsed row's lead ("Message from @x", "Command caveat", "Sender not recorded").</summary>
    public string? Label { get; init; }
    /// <summary>The body shown when the row is opened: a peer message, a compaction summary, a multi-line command result.</summary>
    public string? Detail { get; init; }
    public IReadOnlyList<ChatSection> Sections { get; set; } = [];
    /// <summary>For a <see cref="ChatNoticeKinds.BashOutput"/> card: the command the user ran; null for output the CLI recorded without its input.</summary>
    public string? Command { get; init; }
    /// <summary>For a <see cref="ChatNoticeKinds.BashOutput"/> card: the command is still running, and <see cref="ChatContract.StopShell"/> ends it.</summary>
    public bool Running { get; init; }
    /// <summary>For a <see cref="ChatNoticeKinds.Failure"/> card: a button that opens a terminal running <see cref="ChatNoticeAction.Command"/> (a sign-in the user starts); null for none.</summary>
    public ChatNoticeAction? Action { get; init; }
    /// <summary>For a <see cref="ChatNoticeKinds.Failure"/> card: buttons that ask the plugin to do one thing (such as an agent's own sign-in) and then go on with the chat; empty for none.</summary>
    public IReadOnlyList<ChatNoticeRequest> Requests { get; set; } = [];
    /// <summary>For a <see cref="ChatNoticeKinds.Servers"/> card: its rows, in the agent's order.</summary>
    public IReadOnlyList<ChatServerRow> Servers { get; set; } = [];
}

/// <summary>The color of a server's state: green, yellow, red or muted.</summary>
public enum ChatServerTone { Quiet, Good, Warning, Bad }

/// <summary>One server of a <see cref="ChatNoticeKinds.Servers"/> card: its state in words, what went wrong if anything, and the buttons the plugin handles.</summary>
public sealed record ChatServerRow(string Name, string State, ChatServerTone Tone)
{
    public string? Message { get; init; }
    public IReadOnlyList<ChatNoticeRequest> Requests { get; set; } = [];
}

/// <summary>A button on a notice that runs one command line in a new terminal. The user sees the whole line before clicking; nothing is typed for them.</summary>
public sealed record ChatNoticeAction(string Label, string Command);

/// <summary>A button on a notice that hands <see cref="Request"/>, an opaque text only the plugin understands, back to the plugin. The host then goes on with the same chat through its own pushes; the view never opens the chat again for it, which would replace a sign-in still under way.</summary>
public sealed record ChatNoticeRequest(string Label, string Request);

/// <summary>Obsolete and never emitted: the extension draws nothing for a result; its numbers go to the header, a failure to a notice.</summary>
public sealed record ChatResultItem(string Id, long Seq, bool IsError) : ChatItem(Id, Seq)
{
    public string? Subtype { get; init; }
    public double? CostUsd { get; init; }
    public long? DurationMs { get; init; }
    public int? Turns { get; init; }
    public string? Text { get; init; }
}

/// <summary>A slash command, skill or agent the session offers; the composer's <c>/</c> menu is built from these.</summary>
public sealed record ChatCommand(string Name, string? Description = null, string? ArgumentHint = null)
{
    /// <summary>Where it comes from: built-in, a skill, a plugin or a project command; null when the CLI does not say.</summary>
    public string? Source { get; init; }
    /// <summary>The menu section: "Slash Commands" for everything the CLI reports; the view defines the built-in sections.</summary>
    public string Section { get; set; } = "Slash Commands";
}

public sealed record ChatModel(string Id, string Label)
{
    public string? Description { get; init; }
    /// <summary>The group the picker lists it under, such as "Anthropic".</summary>
    public string? Provider { get; init; }
    /// <summary>The model family (opus, sonnet, haiku), when it can be told from the id.</summary>
    public string? Family { get; init; }
    /// <summary>The effort levels this model accepts, as the CLI reports them; empty when it reports none (or the model has no effort).</summary>
    public IReadOnlyList<string> Efforts { get; set; } = [];
}

public sealed record ChatMcpServer(string Name, string Status);

public sealed record ChatBanner(string Key, string Text, ChatNoticeLevel Level);

/// <summary>A status an extension keeps in the footer (Pi's setStatus), shown as a chip; one per key.</summary>
public sealed record ChatExtensionStatus(string Key, string Text);

/// <summary>A block of text lines an extension keeps above or below the composer (Pi's setWidget); one per key.</summary>
public sealed record ChatWidget(string Key, IReadOnlyList<string> Lines, bool Below);

/// <summary>A session option the agent offers: a list of values to pick from (<see cref="Kind"/> select) or an on/off switch (boolean, <see cref="Current"/> "true" or "false").</summary>
public sealed record ChatOption(string Id, string Label, string Kind, string Current)
{
    public string? Description { get; init; }
    /// <summary>The agent's own category (thought_level, model_config, ...), when it gave one.</summary>
    public string? Category { get; init; }
    public IReadOnlyList<ChatOptionValue> Values { get; set; } = [];
}

public sealed record ChatOptionValue(string Value, string Label)
{
    public string? Description { get; init; }
    /// <summary>The group header the agent listed it under; null when ungrouped.</summary>
    public string? Group { get; init; }
}

public sealed record ChatMode(string Key, string Label, string Description)
{
    /// <summary>Skips permission checks: offered only while the session already runs in it, and drawn in the danger colour.</summary>
    public bool Dangerous { get; init; }
}

/// <summary>A background unit of work: a subagent, workflow run, monitor or shell.</summary>
public sealed record ChatTask(string TaskId, ChatTaskKind Kind, string Description, ChatTaskStatus Status)
{
    /// <summary>The tool call that started it, which the nested items hang from.</summary>
    public string? ToolUseId { get; init; }
    public string? Summary { get; init; }
    public string? LastTool { get; init; }
    public long? Tokens { get; init; }
    /// <summary>The CLI's task type as sent (<c>local_agent</c>) and its display name ("subagent", "workflow", "shell", "monitor", ...).</summary>
    public string? TaskType { get; init; }
    public string? TypeLabel { get; init; }
    public bool Background { get; init; }
    public string? Prompt { get; init; }
    public string? Error { get; init; }
    public string? OutputFile { get; init; }
    public int? ToolUses { get; init; }
    public long? DurationMs { get; init; }
    /// <summary>For a workflow: the name the agent gave the run, when it sent one.</summary>
    public string? WorkflowName { get; init; }
    /// <summary>For a workflow: how many of its agents are done, how many failed and how many it has started. Null before any progress.</summary>
    public int? AgentsDone { get; init; }
    public int? AgentsFailed { get; init; }
    public int? AgentsTotal { get; init; }
}

public sealed record ChatUsage
{
    public long Input { get; init; }
    public long Output { get; init; }
    public long CacheRead { get; init; }
    public long CacheWrite { get; init; }
    public long? ContextTokens { get; init; }
    public long? ContextWindow { get; init; }
    public long? MaxOutputTokens { get; init; }
    public double CostUsd { get; init; }
}

/// <summary>Everything about a chat that is not a conversation entry: the facts the chips show and the menus offer.</summary>
public sealed record ChatHeader(ChatStatus Status)
{
    public string? SessionId { get; init; }
    private readonly string? title;
    /// <summary>One line: whitespace and line breaks collapse to single spaces, whoever supplied the title.</summary>
    public string? Title { get => title; init => title = ChatTitles.OneLine(value); }
    public string? Cwd { get; init; }
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public string? PermissionMode { get; init; }
    public string? Version { get; init; }
    public string? Error { get; init; }
    /// <summary>For a failed or exited chat: what is known behind <see cref="Error"/> (the step, codes, the agent's own reason and error output), credentials hidden; null when nothing more is known.</summary>
    public string? ErrorDetail { get; init; }
    /// <summary>For a failed start that needs a runtime while Runtimes is off: what to offer to turn on; null otherwise.</summary>
    public ChatRuntimeOffer? RuntimeOffer { get; init; }
    /// <summary>A change that is under way and not yet in effect, such as <c>effort high</c> while the child restarts; null otherwise.</summary>
    public string? Pending { get; init; }
    /// <summary>What the CLI is doing besides a turn: "Compacting", "Running start-up hooks"; null otherwise.</summary>
    public string? Activity { get; init; }
    /// <summary>"on", "off" or "cooldown" as <c>fast_mode_state</c> says; null when unknown.</summary>
    public string? FastMode { get; init; }
    /// <summary>The rate-limit banner, or null; <see cref="ChatBanner.Key"/> is what a dismissal is remembered by.</summary>
    public ChatBanner? Banner { get; init; }
    /// <summary>The permission modes the session offers, in menu order, with the extension's labels. A host that lists exactly one gets no picker.</summary>
    public IReadOnlyList<ChatMode> PermissionModes { get; set; } = [];
    public IReadOnlyList<ChatCommand> Commands { get; set; } = [];
    public IReadOnlyList<ChatModel> Models { get; set; } = [];
    /// <summary>The agent's other session options (ACP config options that are not the model or the mode), each set by <see cref="ChatContract.SetOption"/>; empty for agents with none.</summary>
    public IReadOnlyList<ChatOption> Options { get; set; } = [];
    public IReadOnlyList<string> Agents { get; set; } = [];
    public IReadOnlyList<ChatMcpServer> McpServers { get; set; } = [];
    /// <summary>Status chips and widget blocks an extension set; empty for agents with none.</summary>
    public IReadOnlyList<ChatExtensionStatus> Statuses { get; set; } = [];
    public IReadOnlyList<ChatWidget> Widgets { get; set; } = [];
    public IReadOnlyList<ChatTask> Tasks { get; set; } = [];
    public ChatUsage Usage { get; set; } = new();
    /// <summary>Whether the child was launched with <c>--chrome</c>.</summary>
    public bool Chrome { get; init; }
    /// <summary>Whether the host serves <see cref="ChatContract.SendQueuedNow"/>; the view offers "Send now" on a queued message only then.</summary>
    public bool CanSendQueuedNow { get; init; }
    /// <summary>Whether the host serves <see cref="ChatContract.RunShell"/>; the composer offers bash mode (a leading <c>!</c>) only then.</summary>
    public bool CanRunShell { get; init; }
    /// <summary>Whether the host keeps a debug log of this chat's raw traffic (<see cref="ChatContract.DebugLog"/>); the view offers the log only then.</summary>
    public bool DebugLog { get; init; }
    /// <summary>Whether the agent can resume no earlier conversation at all; the view then offers no past conversations. False for hosts that do not say.</summary>
    public bool NoResume { get; init; }
}

/// <summary>The runtime a failed start is missing: <paramref name="Kind"/> as the Runtimes page names it (<c>bun</c>, <c>uv</c>) and <paramref name="Name"/> for the user.</summary>
public sealed record ChatRuntimeOffer(string Kind, string Name);

/// <summary>One push on a chat's channel. Every payload carries the key fields the channel is scoped by.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(ChatItemPush), "item")]
[JsonDerivedType(typeof(ChatHeaderPush), "header")]
[JsonDerivedType(typeof(ChatResetPush), "reset")]
[JsonDerivedType(typeof(ChatRemovePush), "remove")]
[JsonDerivedType(typeof(ChatDraftPush), "draft")]
[JsonDerivedType(typeof(ChatDebugPush), "debug")]
public abstract record ChatPush(string WorkspaceId, string ChatId);

/// <summary>An item was added, or replaced in place (same id).</summary>
public sealed record ChatItemPush(string WorkspaceId, string ChatId, ChatItem Item) : ChatPush(WorkspaceId, ChatId);

public sealed record ChatHeaderPush(string WorkspaceId, string ChatId, ChatHeader Header) : ChatPush(WorkspaceId, ChatId);

/// <summary>The item list is being rebuilt from the transcript (a revival or rewind): drop what was shown.</summary>
public sealed record ChatResetPush(string WorkspaceId, string ChatId) : ChatPush(WorkspaceId, ChatId);

/// <summary>An item is gone (a queued message that was cancelled): drop it from the list.</summary>
public sealed record ChatRemovePush(string WorkspaceId, string ChatId, string ItemId) : ChatPush(WorkspaceId, ChatId);

/// <summary>
/// The chat's shared composer draft: the whole text at a monotonic <see cref="Revision"/> (0 when the host never stored one). A client ignores
/// a revision that is not newer than the highest it knows, so a clear takes a new revision too.
/// </summary>
public sealed record ChatDraft(string Text, long Revision)
{
    /// <summary>Reserved: path-only attachments. Null today; the text is all that is shared, since an attachment may be bytes only one client holds.</summary>
    public IReadOnlyList<ChatAttachment>? Attachments { get; init; }
    /// <summary>The client id of the write (or send) that made this revision; null for a draft stored before this host started.</summary>
    public string? Origin { get; init; }
}

/// <summary>The draft changed (written by a client, or cleared by a send); the snapshot starts with the current one.</summary>
public sealed record ChatDraftPush(string WorkspaceId, string ChatId, ChatDraft Draft) : ChatPush(WorkspaceId, ChatId);

/// <summary>Which way a debug-log line went.</summary>
public enum ChatDebugDirection { ToAgent, FromAgent, Stderr }

/// <summary>
/// One line of the raw traffic between tereditor and the agent process, as the debug log shows it: when, which way, how big it was
/// (before hiding credentials), its type and a one-line summary, and its text with credentials hidden (pretty-printed when it is JSON). The host hides them, so a remote
/// client never receives one. <see cref="Seq"/> only grows, also after a clear: the view drops a line whose number it already holds.
/// </summary>
public sealed record ChatDebugEntry(long Seq, long TimeMs, ChatDebugDirection Direction, int Size, string Type, string Summary, string Text);

/// <summary>New debug-log lines, in order. Only a chat whose host keeps a debug log sends these; they are not part of the snapshot (see <see cref="ChatContract.DebugLog"/>).</summary>
public sealed record ChatDebugPush(string WorkspaceId, string ChatId, IReadOnlyList<ChatDebugEntry> Entries) : ChatPush(WorkspaceId, ChatId);

/// <summary>The debug log a host holds for one chat, oldest first.</summary>
public sealed record ChatDebugLogResult(IReadOnlyList<ChatDebugEntry> Entries);

/// <summary>The bounds of a debug log, on the host and in the view: whichever comes first drops the oldest lines.</summary>
public static class ChatDebugLimits
{
    public const int MaxEntries = 2000;
    public const int MaxChars = 8 * 1024 * 1024;
    /// <summary>A line longer than this is listed with its size and without its text.</summary>
    public const int MaxEntryChars = 1024 * 1024;
}

/// <summary>Replaces the draft's text. Last-writer-wins today; <paramref name="BaseRevision"/> is the revision the client's text was made against (reserved for host-ordered edits).</summary>
public sealed record ChatSetDraftParams(string WorkspaceId, string ChatId, long BaseRevision, string Text, string ClientId);

public sealed record ChatKey(string WorkspaceId, string ChatId);

public sealed record ChatSnapshot(IReadOnlyList<ChatItem> Items, ChatHeader Header);

public sealed record ChatOpenParams(string WorkspaceId, string ChatId)
{
    /// <summary>Resume this session instead of starting a new one.</summary>
    public string? ResumeSessionId { get; init; }
    /// <summary>ACP: the agent a chat without one talks to, for a chat opened to resume a session of that agent.</summary>
    public string? AgentId { get; init; }
    /// <summary>With <see cref="ResumeSessionId"/>: continue under a new session id.</summary>
    public bool? Fork { get; init; }
    public string? Model { get; init; }
    public string? PermissionMode { get; init; }
    public string? Effort { get; init; }
    /// <summary>Claude Code only: Chrome tools for this chat; null follows the setting.</summary>
    public bool? Chrome { get; init; }
    /// <summary>Claude Code only: starts this new chat in code mode whatever the setting says; null follows the setting. A chat that resumes a session keeps that session's mode.</summary>
    public bool? CodeMode { get; init; }
}

public sealed record ChatSendParams(string WorkspaceId, string ChatId, string Text)
{
    /// <summary>The draft revision this text was sent from; null for a send that is not the composer's draft (it then neither checks nor clears the draft).
    /// The Claude Code host claims it in one step, so of two clients sending the same draft one gets <see cref="ChatContract.AlreadySent"/>.</summary>
    public long? DraftRevision { get; init; }
    /// <summary>The sender's client id, echoed as the <see cref="ChatDraft.Origin"/> of the clearing draft.</summary>
    public string? ClientId { get; init; }
    public IReadOnlyList<ChatAttachment>? Attachments { get; init; }
    /// <summary>Deliver while a turn runs instead of queueing behind it: a host that takes input mid-turn steers it; one that cannot stops the turn and runs this message first, with the other queued messages after it.</summary>
    public bool Now { get; init; }
}

/// <summary>Runs a shell command in the chat's working directory (bash mode). The card streams over the channel; the command and its output ride the next send.</summary>
public sealed record ChatShellParams(string WorkspaceId, string ChatId, string Command);

public sealed record ChatSetParams(string WorkspaceId, string ChatId, string Value);

public sealed record ChatSetOptionParams(string WorkspaceId, string ChatId, string OptionId, string Value);

public sealed record ChatAnswerParams(string WorkspaceId, string ChatId, string RequestId, bool Allow)
{
    public string? Message { get; init; }
    /// <summary>The input to run with when the user edited it; null keeps the request's.</summary>
    public JsonElement? UpdatedInput { get; init; }
    /// <summary>Echoes the request's suggestions, which makes the CLI remember the rule.</summary>
    public bool? Remember { get; init; }
    /// <summary>With <see cref="Remember"/>: where to save it, one of <see cref="ChatPermissionDestinations"/>; null keeps the suggestion's own.</summary>
    public string? Destination { get; init; }
    /// <summary>With a denial: what to tell Claude instead. Empty gives the extension's plain rejection (or the plan-mode one for ExitPlanMode).</summary>
    public string? Reason { get; init; }
    /// <summary>For ExitPlanMode approval: the mode to continue in ("acceptEdits", "default" or "auto"); null changes nothing.</summary>
    public string? PlanMode { get; init; }
    /// <summary>For ExitPlanMode kept planning: comments on selected plan text, sent as feedback.</summary>
    public IReadOnlyList<ChatPlanComment>? PlanComments { get; init; }
    /// <summary>For a request with <see cref="ChatPermissionItem.Options"/>: the id of the answer chosen; it decides, <see cref="Allow"/> only repeats its meaning.</summary>
    public string? OptionId { get; init; }
}

public sealed record ChatPlanComment(string Quote, string Comment);

public sealed record ChatAnswerQuestionParams(string WorkspaceId, string ChatId, string RequestId)
{
    /// <summary>The answer to each question by question text (a multi-select answer is its labels joined by ", "; "Other" is the typed text); ignored when <see cref="Cancelled"/>.</summary>
    public IReadOnlyDictionary<string, string>? Answers { get; init; }
    public bool? Cancelled { get; init; }
}

public sealed record ChatQueuedParams(string WorkspaceId, string ChatId, string ItemId);

/// <summary>A <see cref="ChatNoticeKinds.SideAnswer"/> bubble to dismiss.</summary>
public sealed record ChatSideParams(string WorkspaceId, string ChatId, string ItemId);

public sealed record ChatEditQueuedParams(string WorkspaceId, string ChatId, string ItemId, string Text);

public sealed record ChatRewindParams(string WorkspaceId, string ChatId, string Uuid)
{
    /// <summary>Restore the files too, not only the conversation.</summary>
    public bool? Files { get; init; }
}

public sealed record ChatTaskParams(string WorkspaceId, string ChatId, string TaskId);

public sealed record ChatDetailParams(string WorkspaceId, string ChatId, string ItemId)
{
    /// <summary>Asks for one part of a script's output (<see cref="ChatContract.LogsPart"/>, <see cref="ChatContract.ValuePart"/>) instead of the item's whole text.</summary>
    public string? Part { get; init; }
    /// <summary>The script's number, for a row that waited for several.</summary>
    public int? Eval { get; init; }
}

public sealed record ChatDetail(string Text);

public sealed record ChatForked(string ChatId)
{
    /// <summary>The prompt text to seed the new conversation's composer with.</summary>
    public string? PromptText { get; init; }
}

/// <summary>What rewinding the code to a prompt would change, for the confirm dialog.</summary>
public sealed record ChatRewindPreview(bool CanRewind)
{
    public string? Error { get; init; }
    public IReadOnlyList<string> FilesChanged { get; set; } = [];
    public int? Insertions { get; init; }
    public int? Deletions { get; init; }
}

public sealed record ChatSessionsParams(string WorkspaceId)
{
    /// <summary>The chat that asks, for a host whose sessions depend on the chat's agent (ACP); other hosts ignore it.</summary>
    public string? ChatId { get; init; }
    /// <summary>The agent to list, for a launcher that has no chat yet (ACP); other hosts ignore it.</summary>
    public string? AgentId { get; init; }
}

/// <summary>Titles reach tabs, lists and tooltips; a title never holds a line break.</summary>
public static class ChatTitles
{
    public static string? OneLine(string? title) => title is null ? null : System.Text.RegularExpressions.Regex.Replace(title, @"\s+", " ").Trim();
}

public sealed record ChatSessionInfo(string SessionId, string Title, string LastModified)
{
    private readonly string title = ChatTitles.OneLine(Title) ?? "";
    /// <summary>One line, like every chat title.</summary>
    public string Title { get => title; init => title = ChatTitles.OneLine(value) ?? ""; }
    public int? Messages { get; init; }
    /// <summary>The chat of this workspace that is running this session right now, so a second one is never started on it; null when none is.</summary>
    public string? ChatId { get; init; }
    /// <summary>"chat" when a tereditor chat started the session (the host has its record); null when the host cannot say, as for a terminal session.</summary>
    public string? StartedIn { get; init; }
    /// <summary>ACP: the agent that owns the session; the chat that resumes it opens with this agent (<see cref="ChatOpenParams.AgentId"/>).</summary>
    public string? AgentId { get; init; }
}

public sealed record ChatSessionList(IReadOnlyList<ChatSessionInfo> Sessions);

public sealed record ChatFilesParams(string WorkspaceId, string Query);

public sealed record ChatFileList(IReadOnlyList<string> Paths);

/// <summary>Completes a path typed after <c>@</c>: <paramref name="Prefix"/> is the text as typed (<c>/abs/dir/na</c>, <c>~/</c>, <c>../x/</c>, <c>C:\</c>); the host lists the part before the last separator and filters by the rest.</summary>
public sealed record ChatPathParams(string WorkspaceId, string ChatId, string Prefix);

public sealed record ChatPathEntry(string Name, bool IsDirectory);

/// <summary>The entries (directories first) of the directory a <see cref="ChatPathParams.Prefix"/> names; empty when it is missing or unreadable.</summary>
public sealed record ChatPathList(IReadOnlyList<ChatPathEntry> Entries);

/// <summary>Scopes the activity of one workspace's chats.</summary>
public sealed record ChatActivityParams(string WorkspaceId);

/// <summary>What one chat is doing now.</summary>
public sealed record ChatActivityPush(string WorkspaceId, string ChatId, ChatActivity Activity);

/// <summary>
/// The host half's record of what each chat is doing, fed with the pushes the host sends anyway. A header push that changes the
/// activity yields one <see cref="ChatActivityPush"/> to publish on <see cref="ChatContract.Activity"/>.
/// </summary>
public sealed class ChatActivityBoard
{
    private readonly Lock gate = new();
    private readonly Dictionary<(string, string), ChatActivity> held = [];

    /// <summary>What a header means for a tab: a running turn or other work counts as working, a pending permission or question as attention.</summary>
    public static ChatActivity Of(ChatHeader header) => header.Status switch
    {
        ChatStatus.AwaitingPermission => ChatActivity.Attention,
        ChatStatus.Running => ChatActivity.Working,
        ChatStatus.Starting or ChatStatus.Idle => header.Activity is { Length: > 0 } ? ChatActivity.Working : ChatActivity.Idle,
        _ => ChatActivity.Idle
    };

    /// <summary>The push to publish when this push moved a chat's activity; null for anything else.</summary>
    public ChatActivityPush? Observe(ChatPush push) => push is ChatHeaderPush header ? Set(push.WorkspaceId, push.ChatId, Of(header.Header)) : null;

    /// <summary>Records a chat's activity; the push to publish when it changed.</summary>
    public ChatActivityPush? Set(string workspaceId, string chatId, ChatActivity activity)
    {
        lock (gate)
        {
            if (held.TryGetValue((workspaceId, chatId), out var before) ? before == activity : activity == ChatActivity.Idle) return null;
            held[(workspaceId, chatId)] = activity;
        }
        return new ChatActivityPush(workspaceId, chatId, activity);
    }

    public IReadOnlyList<ChatActivityPush> Snapshot(string workspaceId)
    {
        lock (gate) return [.. held.Where(pair => pair.Key.Item1 == workspaceId).Select(pair => new ChatActivityPush(workspaceId, pair.Key.Item2, pair.Value))];
    }
}

/// <summary>
/// The chat wire contract. It is declared apart from any plugin's contract; each agent plugin merges it into its own (Claude Code's is <c>ClaudeCodeContract</c>).
/// A host answers a method it cannot serve with an error, and never sends the item, id or header flag that makes the view offer it: without a
/// <see cref="ChatItem.Uuid"/> there is no rewind or fork, for one.
/// </summary>
public static class ChatContract
{
    /// <summary>Starts, resumes or reattaches the chat and returns its header. Idempotent per chat id.</summary>
    public static readonly PluginMethod<ChatOpenParams, ChatHeader> Open = new("chatOpen");
    /// <summary>The conversation so far and the header: what a view that just mounted starts from.</summary>
    public static readonly PluginMethod<ChatKey, IReadOnlyList<ChatPush>> Snapshot = new("chatSnapshot");
    public static readonly PluginMethod<ChatSendParams, Ack> Send = new("chatSend");
    public static readonly PluginMethod<ChatKey, Ack> Interrupt = new("chatInterrupt");
    /// <summary>Ends the child process; the chat's transcript stays on disk and a later <see cref="Open"/> resumes it.</summary>
    public static readonly PluginMethod<ChatKey, Ack> Close = new("chatClose");
    /// <summary>Switches the model of the running session. The header changes only once the CLI has confirmed it.</summary>
    public static readonly PluginMethod<ChatSetParams, ChatHeader> SetModel = new("chatSetModel");
    public static readonly PluginMethod<ChatSetParams, ChatHeader> SetPermissionMode = new("chatSetPermissionMode");
    public static readonly PluginMethod<ChatSetParams, ChatHeader> SetEffort = new("chatSetEffort");
    /// <summary>Sets one of <see cref="ChatHeader.Options"/>. Not in <see cref="Methods"/>: only a host that offers such options (ACP) serves it.</summary>
    public static readonly PluginMethod<ChatSetOptionParams, ChatHeader> SetOption = new("chatSetOption");
    /// <summary>Names the chat (the value, trimmed and non-empty); the host keeps the name with the chat and shows it as the header's title.</summary>
    public static readonly PluginMethod<ChatSetParams, Ack> SetTitle = new("chatSetTitle");
    public static readonly PluginMethod<ChatAnswerParams, Ack> Answer = new("chatAnswer");
    /// <summary>Answers an <see cref="ChatQuestionItem"/>; the CLI receives the answers as the tool's updated input.</summary>
    public static readonly PluginMethod<ChatAnswerQuestionParams, Ack> AnswerQuestion = new("chatAnswerQuestion");
    /// <summary>Cancels a queued user message before the CLI takes it up (removing it with a <see cref="ChatRemovePush"/>); fails when the CLI already has.</summary>
    public static readonly PluginMethod<ChatQueuedParams, Ack> Dequeue = new("chatDequeue");
    /// <summary>Replaces a queued message's text: cancels it and sends the new text as a queued message, as one step; fails when the CLI already took the old one up.</summary>
    public static readonly PluginMethod<ChatEditQueuedParams, Ack> EditQueued = new("chatEditQueued");
    /// <summary>Interrupts the running turn (when there is one) and sends this queued message next, ahead of the other queued ones, which keep their order; fails when the CLI already took the message up.</summary>
    public static readonly PluginMethod<ChatQueuedParams, Ack> SendQueuedNow = new("chatSendQueuedNow");
    /// <summary>Starts a bash-mode command and returns at once; the host streams a <see cref="ChatNoticeKinds.BashOutput"/> notice (Running while it runs) and prepends the finished one to the next send. Fails while another shell command of the chat runs.</summary>
    public static readonly PluginMethod<ChatShellParams, Ack> RunShell = new("chatRunShell");
    /// <summary>Ends the chat's running bash-mode command (its whole process group); the card settles with what it printed.</summary>
    public static readonly PluginMethod<ChatKey, Ack> StopShell = new("chatStopShell");
    /// <summary>Drops a <see cref="ChatNoticeKinds.SideAnswer"/> bubble and cancels its question when it is still being answered.</summary>
    public static readonly PluginMethod<ChatSideParams, Ack> DismissSide = new("chatDismissSide");
    public static readonly PluginMethod<ChatRewindParams, Ack> Rewind = new("chatRewind");
    /// <summary>A dry run of the code rewind to a prompt (<c>rewind_files</c> with <c>dry_run</c>): what would change.</summary>
    public static readonly PluginMethod<ChatRewindParams, ChatRewindPreview> RewindPreview = new("chatRewindPreview");
    public static readonly PluginMethod<ChatRewindParams, ChatForked> Fork = new("chatFork");
    public static readonly PluginMethod<ChatTaskParams, Ack> StopTask = new("chatStopTask");
    public static readonly PluginMethod<ChatDetailParams, ChatDetail> ItemDetail = new("chatItemDetail");
    public static readonly PluginMethod<ChatSessionsParams, ChatSessionList> Sessions = new("chatSessions");
    public static readonly PluginMethod<ChatFilesParams, ChatFileList> Files = new("chatFiles");
    /// <summary>Lists one host directory for <c>@</c> path completion, resolved against the chat's working directory (<c>~</c> against the host user's home).</summary>
    public static readonly PluginMethod<ChatPathParams, ChatPathList> CompletePath = new("chatCompletePath");

    /// <summary>The chats of a workspace and what each is doing, for tabs whose chat view is not open. Not in <see cref="Methods"/>: a host lists it next to <see cref="Activity"/>.</summary>
    public static readonly PluginMethod<ChatActivityParams, IReadOnlyList<ChatActivityPush>> ActivitySnapshot = new("chatActivitySnapshot");
    /// <summary>A workspace's chat activity, scoped by workspace: one small push whenever a chat starts, stops or waits for the user. The snapshot lists every chat the host has seen, idle ones included, so a stale state is replaced.</summary>
    public static readonly PluginChannel<ChatActivityPush> Activity = PluginChannel<ChatActivityPush>.State("chatActivity", ActivitySnapshot, "workspaceId");

    /// <summary>The chat's debug log. Not in <see cref="Methods"/>: only a host that keeps one (Claude Code, with Debug mode on) serves it.</summary>
    public static readonly PluginMethod<ChatKey, ChatDebugLogResult> DebugLog = new("chatDebugLog");
    /// <summary>Empties the chat's debug log on the host. Not in <see cref="Methods"/>, like <see cref="DebugLog"/>.</summary>
    public static readonly PluginMethod<ChatKey, Ack> DebugClear = new("chatDebugClear");

    /// <summary>A chat's pushes, scoped by workspace and chat id; the snapshot is the same list a late subscriber replays.</summary>
    public static readonly PluginChannel<ChatPush> Updates = PluginChannel<ChatPush>.State("chatUpdates", Snapshot, "workspaceId", "chatId");

    /// <summary>Replaces the chat's shared draft text and returns the new record; fails on a host that does not share drafts.</summary>
    public static readonly PluginMethod<ChatSetDraftParams, ChatDraft> SetDraft = new("chatSetDraft");

    /// <summary>The error text of a send whose draft revision an earlier send already consumed.</summary>
    public const string AlreadySent = "That draft was already sent from another device.";
    /// <summary>The longest draft text the host stores.</summary>
    public const int DraftLimit = 100_000;

    /// <summary>The wire cut for a tool's output and a notice's text; the rest is fetched with <see cref="ItemDetail"/>.</summary>
    public const int OutputLimit = 16 * 1024;

    /// <summary>The parts of a script's output that <see cref="ItemDetail"/> gives whole.</summary>
    public const string LogsPart = "logs", ValuePart = "value";

    /// <summary>The question of a <c>/btw</c> side question (empty when none was typed); null when the text is not one.</summary>
    public static string? SideQuestion(string text)
    {
        var trimmed = text.TrimStart();
        if (!trimmed.StartsWith("/btw", StringComparison.Ordinal) || trimmed.Length > 4 && !char.IsWhiteSpace(trimmed[4])) return null;
        return trimmed[4..].Trim();
    }

    public static readonly IReadOnlyList<PluginMethodSpec> Methods =
        [Open, Snapshot, Send, Interrupt, Close, SetModel, SetPermissionMode, SetEffort, SetTitle, Answer, AnswerQuestion, Dequeue, EditQueued, SendQueuedNow, RunShell, StopShell, DismissSide, Rewind, RewindPreview, Fork, StopTask, ItemDetail, Sessions, Files, CompletePath, SetDraft];

    /// <summary>The JSON metadata of every type above; a plugin merging these methods combines it into its own contract's context.</summary>
    public static IJsonTypeInfoResolver Json => ChatJson.Default;
}

[JsonSourceGenerationOptions(Converters = [typeof(PluginJson.EnumConverter<ChatStatus>), typeof(PluginJson.EnumConverter<ChatToolState>), typeof(PluginJson.EnumConverter<ChatNoticeLevel>), typeof(PluginJson.EnumConverter<ChatServerTone>), typeof(PluginJson.EnumConverter<ChatTaskKind>), typeof(PluginJson.EnumConverter<ChatTaskStatus>), typeof(PluginJson.EnumConverter<ChatPermissionDecision>), typeof(PluginJson.EnumConverter<ChatAgentState>), typeof(PluginJson.EnumConverter<ChatDebugDirection>), typeof(PluginJson.EnumConverter<ChatActivity>), typeof(PluginJson.EnumConverter<ChatToolDisplay>)])]
[JsonSerializable(typeof(ChatOpenParams))]
[JsonSerializable(typeof(ChatHeader))]
[JsonSerializable(typeof(ChatKey))]
[JsonSerializable(typeof(IReadOnlyList<ChatPush>))]
[JsonSerializable(typeof(ChatPush))]
[JsonSerializable(typeof(Ack))]
[JsonSerializable(typeof(ChatSendParams))]
[JsonSerializable(typeof(ChatSetParams))]
[JsonSerializable(typeof(ChatSetOptionParams))]
[JsonSerializable(typeof(ChatAnswerParams))]
[JsonSerializable(typeof(ChatAnswerQuestionParams))]
[JsonSerializable(typeof(ChatQueuedParams))]
[JsonSerializable(typeof(ChatSideParams))]
[JsonSerializable(typeof(ChatEditQueuedParams))]
[JsonSerializable(typeof(ChatShellParams))]
[JsonSerializable(typeof(ChatRewindParams))]
[JsonSerializable(typeof(ChatRewindPreview))]
[JsonSerializable(typeof(ChatForked))]
[JsonSerializable(typeof(ChatTaskParams))]
[JsonSerializable(typeof(ChatDetailParams))]
[JsonSerializable(typeof(ChatDetail))]
[JsonSerializable(typeof(ChatSessionsParams))]
[JsonSerializable(typeof(ChatSessionList))]
[JsonSerializable(typeof(ChatFilesParams))]
[JsonSerializable(typeof(ChatFileList))]
[JsonSerializable(typeof(ChatPathParams))]
[JsonSerializable(typeof(ChatPathList))]
[JsonSerializable(typeof(ChatSetDraftParams))]
[JsonSerializable(typeof(ChatDraft))]
[JsonSerializable(typeof(ChatDebugLogResult))]
[JsonSerializable(typeof(ChatActivityParams))]
[JsonSerializable(typeof(ChatActivityPush))]
[JsonSerializable(typeof(IReadOnlyList<ChatActivityPush>))]
[JsonSerializable(typeof(ChatSnapshot))]
[JsonSerializable(typeof(ChatItem))]
internal sealed partial class ChatJson : JsonSerializerContext;