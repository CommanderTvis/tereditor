using Avalonia.Controls;
using Avalonia.Controls.Primitives;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>The popup the shared tereditor tools row opens: the tools grouped by source, each with its name and a short description.</summary>
public static class TereditorToolsPopup
{
    /// <summary>The dialog's tag, for checks.</summary>
    public const string Tag = "TereditorToolsDialog";

    /// <summary>The prefix of the control names inside the popup (see <see cref="AgentToolsSection"/>).</summary>
    public const string Prefix = "TereditorTool";

    /// <summary>The popup's content, for the dialog and for checks: the tools section in a scroller.</summary>
    public static Control Content(IReadOnlyList<AgentToolGroup> groups) =>
        new ScrollViewer { Name = Prefix + "sScroll", MaxHeight = 460, Content = AgentToolsSection.Create(groups, Prefix), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

    /// <summary>Opens the popup over <paramref name="owner"/> and returns when it closes.</summary>
    public static async Task ShowAsync(Window owner, string agentName, IReadOnlyList<AgentToolGroup> groups)
    {
        var dialog = DialogWindow.Create("tereditor tools", 520);
        dialog.Tag = Tag;
        var who = agentName.Length > 0 ? $"every {agentName} chat" : "every chat";
        dialog.FindControl<TextBlock>("DialogExplanation")!.Text = $"tereditor offers {TereditorToolsRow.CountLine(groups)} to {who}, through its own MCP server.";
        dialog.FindControl<StackPanel>("DialogFields")!.Children.Add(Content(groups));
        var close = Ui.Button("Close", () => dialog.Close());
        close.Name = Prefix + "sClose";
        dialog.FindControl<StackPanel>("DialogActions")!.Children.Add(close);
        dialog.Opened += (_, _) => close.Focus();
        await dialog.ShowDialog(owner);
    }
}