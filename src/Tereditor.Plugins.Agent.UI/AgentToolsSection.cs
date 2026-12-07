using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>One tool of tereditor's MCP server, as an agent's Capabilities tab lists it.</summary>
public sealed record AgentTool(string Name, string Description);

/// <summary>The tools one source contributes: tereditor's own group or an enabled plugin, by the name the Plugins page shows.</summary>
public sealed record AgentToolGroup(string Source, IReadOnlyList<AgentTool> Tools);

/// <summary>
/// The part of an agent pane's Capabilities tab that lists the tools tereditor gives the agent: a heading, then the tools grouped by the
/// plugin that contributes them, each with its name and a one-line description; or one plain note when there is nothing to list (the agent
/// cannot take MCP servers, the list is still loading or could not be read). Control names come from a prefix, as <see cref="AgentCapabilities"/>
/// does: <c>{prefix}Heading</c>, <c>{prefix}Group</c> (tagged with the source), <c>{prefix}Tool</c> (tagged with the name), <c>{prefix}ToolName</c>,
/// <c>{prefix}ToolText</c> and <c>{prefix}Note</c>.
/// </summary>
public static class AgentToolsSection
{
    /// <summary>The longest description a row shows; the server's text is longer for the agent, which reads all of it.</summary>
    public const int ShortLength = 110;

    // A period after these does not end the sentence.
    private static readonly string[] Abbreviations = ["e.g", "i.e", "vs", "etc"];

    /// <summary>The first sentence of a tool's description, cut at a word and ended with an ellipsis when it is still long.</summary>
    public static string ShortDescription(string description)
    {
        var text = string.Join(' ', description.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        for (var at = 0; at < text.Length - 1; at++)
            if (text[at] is '.' or '!' or '?' && text[at + 1] == ' ' && !Abbreviations.Any(word => text[..at].EndsWith(word, StringComparison.OrdinalIgnoreCase))) { text = text[..(at + 1)]; break; }
        if (text.Length <= ShortLength) return text;
        var cut = text.LastIndexOf(' ', ShortLength - 1);
        return text[..(cut > 40 ? cut : ShortLength - 1)].TrimEnd(',', ';', ':', '.') + "…";
    }

    /// <summary>The section with the tools listed; a source with no tool is left out.</summary>
    public static Control Create(IReadOnlyList<AgentToolGroup> groups, string prefix, string title = "TEREDITOR TOOLS")
    {
        var section = new StackPanel { Name = prefix + "Section", Spacing = 6 };
        var count = groups.Sum(group => group.Tools.Count);
        var heading = AgentCapabilities.Heading(count > 0 ? $"{title} ({count})" : title);
        heading.Name = prefix + "Heading";
        section.Children.Add(heading);
        foreach (var group in groups.Where(group => group.Tools.Count > 0))
        {
            var box = new StackPanel { Name = prefix + "Group", Tag = group.Source, Spacing = 2, Margin = new Thickness(0, 2, 0, 4) };
            var label = Ui.Text(group.Source, Ui.Muted, 12);
            label.Name = prefix + "GroupName";
            box.Children.Add(label);
            foreach (var tool in group.Tools) box.Children.Add(Row(tool, prefix));
            section.Children.Add(box);
        }
        return section;
    }

    /// <summary>The section as one plain note under the heading, for an agent that cannot take the tools or a list that is not there.</summary>
    public static Control Note(string text, string prefix, string title = "TEREDITOR TOOLS")
    {
        var section = new StackPanel { Name = prefix + "Section", Spacing = 6 };
        var heading = AgentCapabilities.Heading(title);
        heading.Name = prefix + "Heading";
        section.Children.Add(heading);
        var note = Ui.Note(text, Ui.Muted, 13);
        note.Name = prefix + "Note";
        section.Children.Add(note);
        return section;
    }

    private static Control Row(AgentTool tool, string prefix)
    {
        var row = new StackPanel { Name = prefix + "Tool", Tag = tool.Name, Spacing = 1, Margin = new Thickness(8, 0, 0, 0) };
        var name = Ui.Text(tool.Name, Ui.TextBrush, 12);
        name.FontFamily = Ui.CodeFont;
        name.Name = prefix + "ToolName";
        name.TextWrapping = TextWrapping.Wrap;
        row.Children.Add(name);
        if (ShortDescription(tool.Description) is { Length: > 0 } text)
        {
            var line = Ui.Note(text, Ui.Hint, 12);
            line.Name = prefix + "ToolText";
            row.Children.Add(line);
        }
        return row;
    }
}