using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Forge.UI;

/// <summary>
/// The Write and Preview pair: the two buttons above a multi-line box that turns into the rendered Markdown. The comment box and the
/// new issue form both hold one, so they look and behave the same. It never sends anything.
/// </summary>
internal sealed class ForgeMarkdownEditor : StackPanel
{
    private readonly ForgeLinker? linker;
    private readonly Border preview;

    public ForgeMarkdownEditor(string boxName, string placeholder, double minHeight, ForgeLinker? linker)
    {
        this.linker = linker;
        Spacing = 8;
        Box = new TextBox { Name = boxName, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap, MinHeight = minHeight, PlaceholderText = placeholder };
        preview = new Border { MinHeight = minHeight, Padding = new Thickness(8), IsVisible = false };
        var write = Ui.Button("Write", () => Show(false)); write.Name = "ForgeWriteTab";
        var view = Ui.Button("Preview", () => Show(true)); view.Name = "ForgePreviewTab";
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        tabs.Children.Add(write); tabs.Children.Add(view);
        Children.Add(tabs); Children.Add(Box); Children.Add(preview);
    }

    /// <summary>The text box, for the owner's key handling and focus.</summary>
    public TextBox Box { get; }

    public string Text
    {
        get => Box.Text ?? "";
        set => Box.Text = value;
    }

    public bool IsEmpty => Text.Trim().Length == 0;

    public void Show(bool previewing)
    {
        Box.IsVisible = !previewing; preview.IsVisible = previewing;
        if (previewing) preview.Child = IsEmpty ? Ui.Text("Nothing to preview") : ForgeMarkdown.Render(Text, linker);
    }
}