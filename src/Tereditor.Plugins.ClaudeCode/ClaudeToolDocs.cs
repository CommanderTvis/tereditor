namespace Tereditor.Plugins.ClaudeCode;

// Where the tools reference documents each built-in tool (https://code.claude.com/docs/en/tools-reference). The value is the
// heading id of the tool's own section, a shared section for a family, or empty for a tool the page lists only in its table.
public static class ClaudeToolDocs
{
    public const string DocsUrl = "https://code.claude.com/docs/en/tools-reference";

    public static readonly IReadOnlyDictionary<string, string> Anchors = new Dictionary<string, string>
    {
        ["Agent"] = "agent-tool-behavior",
        ["AskUserQuestion"] = "askuserquestion-tool-behavior",
        ["Bash"] = "bash-tool-behavior",
        ["CronCreate"] = "",
        ["CronDelete"] = "",
        ["CronList"] = "",
        ["Edit"] = "edit-tool-behavior",
        ["EndConversation"] = "endconversation-tool-behavior",
        ["EnterPlanMode"] = "",
        ["EnterWorktree"] = "enterworktree-tool-behavior",
        ["ExitWorktree"] = "enterworktree-tool-behavior",
        ["Glob"] = "glob-tool-behavior",
        ["Grep"] = "grep-tool-behavior",
        ["ListMcpResourcesTool"] = "",
        ["LSP"] = "lsp-tool-behavior",
        ["Monitor"] = "monitor-tool",
        ["NotebookEdit"] = "notebookedit-tool-behavior",
        ["PowerShell"] = "powershell-tool",
        ["Read"] = "read-tool-behavior",
        ["ReadMcpResourceTool"] = "",
        ["SendFeedback"] = "sendfeedback-tool-behavior",
        ["Skill"] = "",
        ["TaskCreate"] = "task-tool-availability",
        ["TaskGet"] = "task-tool-availability",
        ["TaskList"] = "task-tool-availability",
        ["TaskStop"] = "task-tool-availability",
        ["TaskUpdate"] = "task-tool-availability",
        ["TodoWrite"] = "task-tool-availability",
        ["WebFetch"] = "webfetch-tool-behavior",
        ["WebSearch"] = "websearch-tool-behavior",
        ["Workflow"] = "",
        ["Write"] = "write-tool-behavior"
    };

    /// <summary>The docs URL of a known built-in tool, or null for any other (an MCP tool, an unknown name).</summary>
    public static string? Url(string tool) =>
        Anchors.TryGetValue(tool, out var anchor) ? anchor.Length == 0 ? DocsUrl : DocsUrl + "#" + anchor : null;
}

// Where the docs describe Claude Code's bundled skills (the ones with no file on disk). A skill with a page or section of its own maps
// there. The others have only a row in the commands reference's table (https://code.claude.com/docs/en/commands#all-commands), so
// they map to a text fragment that scrolls to that row: ":~:text=" plus the command as the table writes it, percent-encoded (a "-"
// is written %2D, which the fragment syntax needs). A name with no arguments adds ",-Skill." (the next cell) so "/run" does not
// match "/run-skill-generator". A skill the docs list nowhere has no entry, and its row shows no link.
public static class ClaudeSkillDocs
{
    public const string SkillsUrl = "https://code.claude.com/docs/en/skills";
    public const string ListUrl = "https://code.claude.com/docs/en/commands#all-commands";
    public const string ChromeUrl = "https://code.claude.com/docs/en/chrome";
    public const string CodeReviewUrl = "https://code.claude.com/docs/en/code-review-local";
    public const string RunAndVerifyUrl = SkillsUrl + "#run-and-verify-your-app";
    public const string TextFragment = ":~:text=";

    private static string Row(string text) => ListUrl + TextFragment + text;

    public static readonly IReadOnlyDictionary<string, string> Urls = new Dictionary<string, string>
    {
        ["artifact-capabilities"] = Row("%2Fartifact%2Dcapabilities,-Skill."),
        ["artifact-diagramming"] = Row("%2Fartifact%2Ddiagramming,-Skill."),
        ["batch"] = Row("%2Fbatch%20%3Cinstruction%3E"),
        ["claude-api"] = SkillsUrl + "#work-on-claude-api-projects",
        ["claude-approvals"] = Row("%2Fclaude%2Dapprovals%20%5Bwhat"),
        ["claude-in-chrome"] = ChromeUrl,
        ["code-review"] = CodeReviewUrl,
        ["dataviz"] = Row("%2Fdataviz%20%5Brequest%5D"),
        ["debug"] = Row("%2Fdebug%20%5Bdescription%5D"),
        ["design"] = Row("%2Fdesign%20%5Bbrief%5D"),
        ["design-sync"] = Row("%2Fdesign%2Dsync%20%5Bhint%5D"),
        ["doctor"] = SkillsUrl + "#check-your-setup-with-/doctor",
        ["fewer-permission-prompts"] = Row("%2Ffewer%2Dpermission%2Dprompts,-Skill."),
        ["init"] = Row("%2Finit,-Initialize"),
        ["loop"] = Row("%2Floop%20%5Binterval%5D"),
        ["motion"] = Row("%2Fmotion%20%5Bbrief%5D"),
        ["review"] = CodeReviewUrl,
        ["run"] = RunAndVerifyUrl,
        ["run-skill-generator"] = RunAndVerifyUrl,
        ["security-review"] = Row("%2Fsecurity%2Dreview,-Analyze"),
        ["ship"] = Row("%2Fship%20%5Blevel%5D"),
        ["simplify"] = Row("%2Fsimplify%20%5Btarget%5D"),
        ["slides"] = Row("%2Fslides%20%5Bbrief%5D"),
        ["steward"] = Row("%2Fsteward%20%5Bpr%5D"),
        ["update-config"] = Row("%2Fupdate%2Dconfig%20%5Brequest%5D"),
        ["verify"] = RunAndVerifyUrl,
        ["whiteboard"] = Row("%2Fwhiteboard%20%5Bbrief%5D"),
        ["workflow-authoring"] = Row("%2Fworkflow%2Dauthoring,-Skill.")
    };

    /// <summary>The docs URL of a known bundled skill, or null for any other (a user, project or plugin skill, an unknown name).</summary>
    public static string? Url(string skill) => Urls.GetValueOrDefault(skill);

    /// <summary>
    /// The URI a launcher opens for a docs link. The URL is already escaped, so <c>OriginalString</c> is the URL byte for byte. .NET's
    /// <c>AbsoluteUri</c> turns <c>%2D</c> back into <c>-</c>; that is safe here because no fragment text starts or ends with a hyphen.
    /// </summary>
    public static Uri ToUri(string url) => new(url, UriKind.Absolute);
}