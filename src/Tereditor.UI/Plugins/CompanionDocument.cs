using Avalonia.Controls;
using Avalonia.Layout;

using Tereditor.Plugins.Api.UI;

namespace Tereditor.UI.Plugins;

/// <summary>
/// The body of a plugin document that hosts companions (a chat tab): the document and its companion in the arrangement a
/// terminal's body has (<see cref="CompanionSplit"/>), with the plugin accessories in a strip below the document. The name
/// keeps the plugin-mount prefix so a plugin that goes away takes the body with it.
/// </summary>
internal sealed class CompanionDocument : ContentControl
{
    private readonly CompanionSplit split;

    public CompanionDocument(string pluginId, CompanionHost host, Control content)
    {
        Name = "PluginMount_" + pluginId;
        Host = host;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        Accessories = new StackPanel { Name = "DocumentAccessories" };
        Grid.SetRow(Accessories, 1);
        Content = split = new CompanionSplit
        {
            Prefix = "Document",
            Body = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Children = { content, Accessories } }
        };
    }

    public CompanionHost Host { get; }

    /// <summary>Holds the row that stands for the document's companions; empty when it has none.</summary>
    public StackPanel Strips => split.Strips;

    /// <summary>The strip below the document that holds the companion chips.</summary>
    public StackPanel Accessories { get; }

    /// <inheritdoc cref="CompanionSplit.Stacked"/>
    public bool Stacked => split.Stacked;

    /// <inheritdoc cref="CompanionSplit.WidthChanged"/>
    public event Action<double>? WidthChanged { add => split.WidthChanged += value; remove => split.WidthChanged -= value; }

    /// <inheritdoc cref="CompanionSplit.CompanionWidth"/>
    public double? CompanionWidth { get => split.CompanionWidth; set => split.CompanionWidth = value; }

    /// <inheritdoc cref="CompanionSplit.Companion"/>
    public Control? Companion { get => split.Companion; set => split.Companion = value; }
}
