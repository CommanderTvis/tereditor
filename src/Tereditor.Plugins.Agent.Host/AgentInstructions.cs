namespace Tereditor.Plugins.Agent.Host;

/// <summary>The text that tells an agent it runs in tereditor, as Codex, ACP agents and Antigravity get it.</summary>
internal static class AgentInstructions
{
    private const string ToolsIntro = "Prefer available tereditor MCP tools; disabled plugins may hide tools:\n\n";

    /// <summary>
    /// The header, each enabled plugin's tool guidance as list items, and the sections the host and the plugins contribute after it. They come
    /// from <c>IPluginHostContext.PromptTexts</c>, so a disabled plugin, a feature that is off or a section the project turns off leaves nothing.
    /// </summary>
    /// <param name="place">What the session runs in: <c>terminal</c> or <c>chat</c>.</param>
    public static string Compose(string place, IReadOnlyList<string> tools, IReadOnlyList<string> sections) =>
        $"# You are running inside tereditor\n\nThis is a tereditor workspace {place}, not a bare shell; the user sees your files, editor, diff and terminals.\n"
        + (tools.Count == 0 ? "" : "\n" + ToolsIntro + string.Concat(tools.Select(item => "- " + item + "\n")))
        + string.Concat(sections.Select(section => "\n" + section.TrimEnd('\n') + "\n"));
}
