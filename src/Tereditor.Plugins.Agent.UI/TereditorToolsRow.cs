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
/// The one row every agent's Capabilities tab uses for the tools tereditor itself provides: the header with its status word, the tool names in
/// code type, and the line that says where they come from. It is drawn like an MCP server row (name, colored status word, muted detail), so
/// Claude Code, Codex, Pi, omp and ACP agents (with their child plugins) show it identically. An agent supplies only the state and, when it
/// has them, the tool names and a details action; the words and layout live here.
/// </summary>
public static class TereditorToolsRow
{
    /// <summary>The control's name, for checks and for finding it on any agent's page.</summary>
    public const string ControlName = "TereditorTools";

    /// <summary>The class every row carries, so a check can tell the shared row from a copy.</summary>
    public const string RowClass = "tereditor-tools-row";

    /// <summary>The tools every session gets when an agent does not list its own: the language tools.</summary>
    public static readonly IReadOnlyList<string> DefaultTools = ["lsp_navigate", "lsp_diagnostics", "lsp_status"];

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
    /// <param name="tools">The tool names; null lists <see cref="DefaultTools"/>. An empty list shows no tool line.</param>
    /// <param name="reason">Words that replace the provenance line (why it is off, or that the list is still loading); empty uses the stock words.</param>
    /// <param name="details">An optional button (named by the caller) under the tool line, such as ACP's list with descriptions.</param>
    public static Control Create(TereditorToolsState state, IReadOnlyList<string>? tools = null, string reason = "", Control? details = null)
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
        var names = tools ?? DefaultTools;
        if (names.Count > 0)
        {
            var list = Ui.Text(string.Join(" · ", names), Ui.TextBrush, 12);
            list.Name = ControlName + "List";
            list.FontFamily = Ui.CodeFont;
            list.TextWrapping = TextWrapping.Wrap;
            column.Children.Add(list);
        }
        if (details is not null) column.Children.Add(details);
        var provenance = Ui.Note(Provenance(state, reason), Ui.Muted, 12);
        provenance.Name = ControlName + "Provenance";
        column.Children.Add(provenance);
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