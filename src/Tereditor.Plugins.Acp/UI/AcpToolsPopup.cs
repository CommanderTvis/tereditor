using Avalonia.Controls;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>The popup the Capabilities tab's tools line opens: tereditor's tools grouped by plugin, each with its name and a short description.</summary>
internal static class AcpToolsPopup
{
    public const string Tag = "AcpToolsDialog";

    /// <summary>The popup's content, for the dialog and for checks: the shared tools section in a scroller.</summary>
    public static Control Content(IReadOnlyList<AgentToolGroup> groups) =>
        new ScrollViewer { Name = "AcpToolsScroll", MaxHeight = 460, Content = AgentToolsSection.Create(groups, AcpCapabilitiesView.Prefix), HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };

    public static async Task ShowAsync(Window owner, string agentName, IReadOnlyList<AgentToolGroup> groups)
    {
        var dialog = DialogWindow.Create("tereditor tools", 520);
        dialog.Tag = Tag;
        dialog.FindControl<TextBlock>("DialogExplanation")!.Text = $"tereditor offers these tools to every {agentName} chat, through its own MCP server.";
        dialog.FindControl<StackPanel>("DialogFields")!.Children.Add(Content(groups));
        var close = Ui.Button("Close", () => dialog.Close());
        close.Name = "AcpToolsClose";
        dialog.FindControl<StackPanel>("DialogActions")!.Children.Add(close);
        dialog.Opened += (_, _) => close.Focus();
        await dialog.ShowDialog(owner);
    }
}