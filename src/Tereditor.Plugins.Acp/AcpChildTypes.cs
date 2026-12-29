namespace Tereditor.Plugins.Acp;

/// <summary>
/// What a child plugin tells ACP about the agent it serves: which agents it matches and where that agent reads and writes the
/// few things ACP's wire does not cover. Sent with <see cref="AcpContract.ChildRegister"/> when the child activates; names and paths only, never a value.
/// A path is dotted (<c>_meta.vendor.systemPrompt.append</c>): each part is one JSON property name.
/// </summary>
/// <param name="PluginId">The child plugin's id; a second register from the same id replaces the first.</param>
/// <param name="Label">The child's name as the Plugins page shows it.</param>
public sealed record AcpChildProfile(string PluginId, string Label)
{
    /// <summary>
    /// Why the program behind the child's own agents (<see cref="AgentIds"/>) is neither downloaded nor on PATH, so no chat of them opens;
    /// empty when it is there or not yet known. For a child whose configured command is its own script, which exists either way.
    /// </summary>
    public string Missing { get; init; } = "";
    /// <summary>Registry ids the child serves: an installed registry agent with one of these ids matches.</summary>
    public IReadOnlyList<string> AgentIds { get; init; } = [];
    /// <summary><c>agentInfo.name</c> values the child serves (compared without case): a custom agent that answers with one matches after its first start.</summary>
    public IReadOnlyList<string> AgentNames { get; init; } = [];
    /// <summary>Launch variables the child must see to find the agent's files (names only); ACP sends their values in each ask.</summary>
    public IReadOnlyList<string> LaunchVariables { get; init; } = [];
    /// <summary>Variables that hold a credential (names only): ACP tells the child which of them are set, never their values.</summary>
    public IReadOnlyList<string> CredentialVariables { get; init; } = [];
    /// <summary>Where the agent's <c>initialize</c> answer says it takes appended instructions (a true value), for an agent without the standard <c>systemPrompt</c>.</summary>
    public string InstructionsAdvertised { get; init; } = "";
    /// <summary>Where in <c>session/new</c>, <c>load</c> and <c>resume</c> the appended instructions go, as a string.</summary>
    public string InstructionsPath { get; init; } = "";
    /// <summary>
    /// The agent refuses a whole <c>session/new</c>, <c>load</c> or <c>resume</c> when an MCP server's name has anything but ASCII letters, digits,
    /// <c>_</c> and <c>-</c>. ACP then passes such a server under a name of that form; the user's own name stays everywhere else.
    /// </summary>
    public bool PlainMcpNames { get; init; }
    /// <summary>Where a session answer carries the name of the user's plan.</summary>
    public string PlanPath { get; init; } = "";
    /// <summary>
    /// A property name under a permission option's <c>_meta</c> where the agent puts a warning about that answer (an object with <c>title</c> and
    /// <c>message</c>). The card shows it as plain text under the answer. Empty for none.
    /// </summary>
    public string OptionWarningKey { get; init; } = "";
    /// <summary>Workspace folder and file names that control the agent (hooks, rules, settings, ignore files): a write the agent makes there through the client asks first.</summary>
    public IReadOnlyList<string> ProtectedFolders { get; init; } = [];
    /// <summary>Why a write to <see cref="ProtectedFolders"/> asks, as one plain sentence.</summary>
    public string ProtectedWhy { get; init; } = "";
    /// <summary>
    /// For an agent that reads tereditor's server from its own configuration: ACP sets this launch variable to the chat's MCP address and leaves
    /// tereditor's own entry out of <c>mcpServers</c> (an agent that refuses a session server named like one of its own needs this). It is set when
    /// the process starts, from the child that serves the agent then. Empty for none.
    /// </summary>
    public string McpVariable { get; init; } = "";
    /// <summary>
    /// For an agent that takes no instructions on the wire: ACP sets this launch variable to the instruction text, and the agent's own setup (a hook
    /// the child installs) reads it. Empty for none.
    /// </summary>
    public string InstructionsVariable { get; init; } = "";
    /// <summary>
    /// Arguments that make the agent's own program print the account's usage (for example <c>usage --json</c>); empty for none. ACP runs the
    /// program with them while an Account tab shows the usage, never for a pane nobody opened, and hands the output to the child. They must start no
    /// model turn, spend nothing and need no terminal.
    /// </summary>
    public IReadOnlyList<string> UsageArgs { get; init; } = [];
    /// <summary>
    /// The first launch argument the configured agent's program must have to be asked for usage (the program that serves ACP as a subcommand); empty
    /// for any. Another program (a wrapper, another server) is never run with <see cref="UsageArgs"/>.
    /// </summary>
    public string UsageFirstArg { get; init; } = "";
    /// <summary>
    /// Names of installed programs that take <see cref="UsageArgs"/>, asked after the configured agent's own program: found on the host's PATH, else
    /// in the usual install folders.
    /// </summary>
    public IReadOnlyList<string> UsagePrograms { get; init; } = [];
    /// <summary>What the Account tab says when no program to ask is found: how to install one.</summary>
    public string UsageMissing { get; init; } = "";
    /// <summary>Variables set for the usage run only (for example one that stops the program updating itself); a value the entry sets wins.</summary>
    public IReadOnlyDictionary<string, string> UsageVariables { get; init; } = new Dictionary<string, string>();
    /// <summary>The agent's own terminal program, while the child runs it in terminal tabs and it is installed; null for a child that serves chats only.</summary>
    public AcpChildTerminal? Terminal { get; init; }
    /// <summary>
    /// Arguments that make the agent's own program approve every tool without asking; empty for none. ACP adds them to a chat's launch only when
    /// the user picked <see cref="AcpPermissions.Bypass"/> for it, and offers that mode only for an entry <see cref="SkipsPermissions"/> accepts.
    /// </summary>
    public IReadOnlyList<string> SkipPermissionsArgs { get; init; } = [];
    /// <summary>The first launch argument the program must have to take <see cref="SkipPermissionsArgs"/>; a wrapper or another server never gets them.</summary>
    public string SkipPermissionsFirstArg { get; init; } = "";

    /// <summary>Whether a chat of this entry can run without permission questions.</summary>
    public bool SkipsPermissions(AcpAgentEntry entry) => SkipPermissionsArgs.Count > 0 && entry.LaunchArgs().FirstOrDefault() == SkipPermissionsFirstArg;
}

/// <summary>
/// The mode tereditor adds to the agent's own for a chat that may skip permission questions, in Claude Code's words. No agent lists it: it is a
/// launch argument, so turning it on or off starts the agent again.
/// </summary>
public static class AcpPermissions
{
    public const string Bypass = "bypassPermissions";
    public const string Label = "Bypass permissions";
}

/// <summary>
/// An agent the child also runs in terminal tabs. The Agent pane shows such a tab what it shows the agent's chat: the configured agent the child
/// serves, or, when none is set up, an entry of its own made from this record, which starts no chat and is stored nowhere.
/// </summary>
/// <param name="Kind">The kind the child writes in a terminal's agent record.</param>
/// <param name="Command">The program, for the pane and for its usage.</param>
public sealed record AcpChildTerminal(string Kind, string Command)
{
    /// <summary>The program's version; null when it did not say.</summary>
    public string? Version { get; init; }
    /// <summary>What tereditor gives a terminal session: "both" or "none".</summary>
    public string TereditorSupport { get; init; } = "none";
}

/// <summary>An active child plugin as settings views need it: its plugin id, its label and the registry agent ids it serves.</summary>
public sealed record AcpChildRegistration(string PluginId, string Label, IReadOnlyList<string> AgentIds);

/// <summary>Removes a child's profile: the child stopped. Its agents go back to what ACP gives every agent.</summary>
public sealed record AcpChildWithdraw(string PluginId);
/// <summary>
/// ACP asks a child about one agent's files, over a channel because ACP cannot call a plugin that depends on it: the agent, its working
/// folder and the launch variables the child named, with their values. Only the child named by <see cref="PluginId"/> answers, with <see cref="AcpContract.ChildAnswer"/> and the same <see cref="QueryId"/>.
/// </summary>
public sealed record AcpChildAsk(string QueryId, string PluginId, string AgentId, string WorkspaceId, string Folder, IReadOnlyDictionary<string, string> Variables)
{
    /// <summary>The workspace's root folder (the agent's <see cref="Folder"/> can be another one the user set).</summary>
    public string WorkspaceRoot { get; init; } = "";
    /// <summary>Which of the profile's credential variables are set and not empty in the agent's environment: names only.</summary>
    public IReadOnlyList<string> SetVariables { get; init; } = [];
    /// <summary>Set when ACP reads the usage: what the agent's program printed for the profile's usage arguments. The child answers with <see cref="AcpChildAnswer.Usage"/> only.</summary>
    public AcpChildUsageOutput? UsageOutput { get; init; }
}

/// <summary>What the agent's program printed for its usage arguments: its exit code and both streams, each cut at <see cref="Limit"/> characters.</summary>
public sealed record AcpChildUsageOutput(int ExitCode, string Output, string Error)
{
    public const int Limit = 64 * 1024;
}

/// <summary>
/// One quota on the Account tab. <see cref="PercentUsed"/> draws a bar (0 to 100); without it the row shows <see cref="Value"/> (a count left, or
/// that the agent has no number). <see cref="ResetsAt"/> is when the quota refills, when the agent said. Rows next to each other with the same
/// <see cref="Group"/> sit under it as a heading, with <see cref="GroupNote"/> (what the group covers).
/// </summary>
public sealed record AcpChildUsageWindow(string Label)
{
    public double? PercentUsed { get; init; }
    public string Value { get; init; } = "";
    public DateTimeOffset? ResetsAt { get; init; }
    public string Group { get; init; } = "";
    public string GroupNote { get; init; } = "";
}

/// <summary>
/// The account's usage as the child read it from the program's output: the quotas, or the output as plain text when it could not read numbers,
/// or a <see cref="Problem"/> in one sentence. ACP stamps <see cref="FetchedAt"/> and keeps the last reading in memory for this run of the app.
/// </summary>
public sealed record AcpChildUsage
{
    public IReadOnlyList<AcpChildUsageWindow> Windows { get; init; } = [];
    public string Text { get; init; } = "";
    public string Problem { get; init; } = "";
    public DateTimeOffset FetchedAt { get; init; }
    /// <summary>The program that answered, for the pane's note; ACP sets it (a path, with <c>~</c> for the home folder).</summary>
    public string Program { get; init; } = "";
}

/// <summary>One file the agent reads as instructions: <see cref="Scope"/> is <c>user</c> or <c>project</c>; <see cref="Note"/> says what the agent does with it, or is empty.</summary>
public sealed record AcpChildFile(string Label, string Path, string Scope, long Size)
{
    public string Note { get; init; } = "";
}

/// <summary>A file the agent would read but that does not exist: the pane offers to create it empty and open it.</summary>
public sealed record AcpChildOffer(string Title, string Description, string Path);

/// <summary>What the agent cannot do that the Claude Code plugin can, or what is not confirmed, for one tab (<c>context</c>, <c>capabilities</c>, <c>settings</c>, <c>account</c>).</summary>
public sealed record AcpChildNote(string Tab, string Text);

/// <summary>
/// One thing the agent can use, listed on the Capabilities tab: <see cref="Kind"/> is <c>skill</c>, <c>hook</c>, <c>mcp</c> or <c>plugin</c>; <see cref="Path"/>
/// is the file that defines it (the row opens it); <see cref="Detail"/> lines say what it is (a description, a hook's event, matcher and program, a
/// server's program or address and the names of its variables). Never an argument list, a variable's value, a header's value or a URL's query.
/// </summary>
public sealed record AcpChildItem(string Kind, string Name, string Path, string Scope)
{
    public IReadOnlyList<string> Detail { get; init; } = [];
    /// <summary>A short mark after the name: <c>off</c>, <c>not loaded</c>, <c>not confirmed</c>; empty for none.</summary>
    public string Mark { get; init; } = "";
}

/// <summary>What an <see cref="AcpChildValue"/> of the Account tab says about signing in.</summary>
public enum AcpSignInState
{
    /// <summary>A plain fact, such as the model provider: always a row.</summary>
    None,
    /// <summary>A way the user is signed in: a row at the top of the section.</summary>
    SignedIn,
    /// <summary>A login or variable that is not there: folded under "Other ways to sign in".</summary>
    Absent,
    /// <summary>The child could not tell: a row, and the section does not claim that there is no sign-in.</summary>
    Unknown
}

/// <summary>
/// One fact on the Settings or Account tab (<see cref="Tab"/>): a label and its value as the agent's files say it, and the file it comes from.
/// <see cref="Open"/> false shows the path as text only (a login file is never opened). An empty <see cref="Path"/> shows none.
/// </summary>
public sealed record AcpChildValue(string Tab, string Label, string Value)
{
    public string Path { get; init; } = "";
    public bool Open { get; init; } = true;
    public string Note { get; init; } = "";
    /// <summary>Account tab only. There the path and the note are the row's tooltip, not lines of their own.</summary>
    public AcpSignInState SignIn { get; init; }
}

/// <summary>A child's answer: paths, names, descriptions and values only, never a secret or a token's content.</summary>
public sealed record AcpChildAnswer(string QueryId)
{
    public IReadOnlyList<AcpChildFile> Files { get; init; } = [];
    public IReadOnlyList<AcpChildItem> Items { get; init; } = [];
    public IReadOnlyList<AcpChildValue> Values { get; init; } = [];
    public IReadOnlyList<AcpChildOffer> Offers { get; init; } = [];
    public IReadOnlyList<AcpChildNote> Notes { get; init; } = [];
    /// <summary>The usage read from <see cref="AcpChildAsk.UsageOutput"/>; null for an ordinary ask.</summary>
    public AcpChildUsage? Usage { get; init; }
}

/// <summary>The pane asks for what an agent's child says about it in a workspace.</summary>
public sealed record AcpChildParams(string WorkspaceId, string AgentId);

/// <summary>
/// What ACP shows for an agent's child: its label (empty when no child serves the agent), its answer, or a plain sentence when it did not
/// answer. The pane draws it; nothing here is written by the child's own UI.
/// </summary>
public sealed record AcpChildInfo(string Label, AcpChildAnswer? Answer, string Error = "")
{
    /// <summary>Whether the Account tab has a usage section: the child names usage arguments. Which program answers is found at the read.</summary>
    public bool HasUsage { get; init; }
    /// <summary>The last usage reading of this run of the app, or null before the first.</summary>
    public AcpChildUsage? Usage { get; init; }
}

/// <summary>Why a pane asks for usage: whether a read is due follows from it, by the rules of Claude Code's usage.</summary>
public enum AcpUsageAsk
{
    /// <summary>The usage came on screen: a read is due when the last one is over a minute old.</summary>
    Opened,
    /// <summary>It is still on screen: a read is due every 15 minutes, less often after failures.</summary>
    Tick,
    /// <summary>The refresh button: a read at once.</summary>
    Refresh
}

/// <summary>A pane that shows an agent's usage asks for it.</summary>
public sealed record AcpChildUsageParams(string WorkspaceId, string AgentId, AcpUsageAsk Ask);

/// <summary>The last usage reading, or null when there is none yet.</summary>
public sealed record AcpChildUsageInfo(AcpChildUsage? Usage);

/// <summary>Creates a file the agent's child offered (an empty instructions file), inside the workspace only.</summary>
public sealed record AcpChildCreateParams(string WorkspaceId, string AgentId, string Path);