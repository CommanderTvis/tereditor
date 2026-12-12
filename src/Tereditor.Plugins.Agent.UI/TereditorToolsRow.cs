using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>Whether tereditor's own MCP server reaches an agent's sessions.</summary>
public enum TereditorToolsState
{
    /// <summary>Every session tereditor starts gets the server.</summary>
    Provided,
    /// <summary>The user turned it off for this agent.</summary>
    Off,
    /// <summary>This agent or this system cannot take it.</summary>
    Unavailable,
    /// <summary>Not known yet; ACP agents are known after their first chat.</summary>
    Unconfirmed
}

/// <summary>
/// The one row every agent's Capabilities tab uses for the tools tereditor itself provides: the header with its status word, the line that says
/// where they come from, and one button with the tool count ("29 tools…") that opens a popup (<see cref="TereditorToolsPopup"/>) listing the
/// tools by source. No tool name is ever drawn in the tab. It is drawn like an MCP server row (name, colored status word, muted detail), so
/// Claude Code, Codex, Pi, omp and ACP agents (with their child plugins) show it identically. An agent supplies only the state and, when it
/// has them, the tool groups; the words and layout live here.
/// </summary>
public static class TereditorToolsRow
{
    /// <summary>The control's name, for checks and for finding it on any agent's page.</summary>
    public const string ControlName = "TereditorTools";

    /// <summary>The class every row carries, so a check can tell the shared row from a copy.</summary>
    public const string RowClass = "tereditor-tools-row";

    /// <summary>The tools every session gets when an agent does not list its own: the language tools.</summary>
    public static readonly IReadOnlyList<AgentToolGroup> DefaultGroups =
    [
        new("Code intelligence (LSP)",
        [
            new("lsp_navigate", "Jumps to a definition, finds references or lists symbols through the project's language server."),
            new("lsp_diagnostics", "Reads the errors and warnings the language server reports for a file."),
            new("lsp_status", "Shows which language servers run for the project and how they are doing.")
        ])
    ];

    /// <summary>The name of the button that opens the tool list.</summary>
    public const string OpenName = ControlName + "Open";

    /// <summary>The button's words: how many tools, then an ellipsis because it opens a popup.</summary>
    public static string CountLabel(IReadOnlyList<AgentToolGroup> groups)
    {
        var tools = groups.Sum(group => group.Tools.Count);
        return $"{tools} {(tools == 1 ? "tool" : "tools")}…";
    }

    /// <summary>The words that say how many tools come from how many sources, for the button's tip and the popup.</summary>
    public static string CountLine(IReadOnlyList<AgentToolGroup> groups)
    {
        var tools = groups.Sum(group => group.Tools.Count);
        var sources = groups.Count(group => group.Tools.Count > 0);
        return $"{tools} {(tools == 1 ? "tool" : "tools")} from {sources} {(sources == 1 ? "source" : "sources")}";
    }

    /// <summary>The header every agent shows.</summary>
    public const string Title = "tereditor tools · MCP";

    /// <summary>The provenance line for a state; <paramref name="reason"/> replaces the stock words.</summary>
    public static string Provenance(TereditorToolsState state, string reason = "") => reason.Length > 0 ? reason : state switch
    {
        TereditorToolsState.Provided => "Provided by tereditor in every session it starts.",
        TereditorToolsState.Unconfirmed => "tereditor offers these to every chat. Whether the agent takes them is known after its first chat.",
        TereditorToolsState.Off => "Turned off for new sessions in this agent's settings.",
        _ => "This agent cannot take tereditor's tools."
    };

    private static (string Text, IBrush Brush) Status(TereditorToolsState state) => state switch
    {
        TereditorToolsState.Provided => ("Provided", Ui.Success),
        TereditorToolsState.Off => ("Off", Ui.Muted),
        TereditorToolsState.Unavailable => ("Unavailable", Ui.Warning),
        _ => ("Not confirmed", Ui.Muted)
    };

    /// <param name="state">Whether the sessions get the server.</param>
    /// <param name="groups">The tools by source; null lists <see cref="DefaultGroups"/>. An empty list shows no button.</param>
    /// <param name="reason">Words that replace the provenance line (why it is off, or that the list is still loading); empty uses the stock words.</param>
    /// <param name="agentName">The agent's name, for the popup's first line; empty says "every chat".</param>
    public static Control Create(TereditorToolsState state, IReadOnlyList<AgentToolGroup>? groups = null, string reason = "", string agentName = "")
    {
        var column = new StackPanel { Spacing = 2 };
        var title = new WrapPanel { ItemSpacing = 6 };
        var name = Ui.Text(Title, state == TereditorToolsState.Provided ? Ui.TextBrush : Ui.Muted, 13);
        name.Name = ControlName + "Name";
        title.Children.Add(name);
        var (word, brush) = Status(state);
        var badge = Ui.Text(word, brush, 10);
        badge.Name = ControlName + "Status";
        badge.Tag = state;
        badge.VerticalAlignment = VerticalAlignment.Center;
        title.Children.Add(badge);
        column.Children.Add(title);
        var provenance = Ui.Note(Provenance(state, reason), Ui.Muted, 12);
        provenance.Name = ControlName + "Provenance";
        column.Children.Add(provenance);
        var shown = groups ?? DefaultGroups;
        if (shown.Any(group => group.Tools.Count > 0))
        {
            var open = Ui.Button(CountLabel(shown), () => { });
            open.Name = OpenName;
            open.HorizontalAlignment = HorizontalAlignment.Left;
            open.Margin = new Thickness(0, 2, 0, 0);
            ToolTip.SetTip(open, $"Show {CountLine(shown)}, and what each does");
            Avalonia.Automation.AutomationProperties.SetName(open, CountLabel(shown));
            open.Click += (_, _) =>
            {
                if (TopLevel.GetTopLevel(open) is Window owner) _ = TereditorToolsPopup.ShowAsync(owner, agentName, shown);
            };
            column.Children.Add(open);
        }
        var row = new Border
        {
            Name = ControlName,
            Tag = state,
            Padding = new Thickness(8, 4),
            BorderBrush = Ui.BorderBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = column
        };
        row.Classes.Add(RowClass);
        return row;
    }
}