using Avalonia.Controls;
using Avalonia.Controls.Primitives;

using Tereditor.Plugins.UI.Kit;
using Tereditor.Plugins.UI.Kit.Editor;

namespace Tereditor.UI.Editor;

internal sealed partial class CodeDocumentView
{
    private Button languageButton = null!;

    /// <summary>Raised when the user picks a syntax from the strip under the editor: a grammar scope, <c>plain</c>, or null for automatic.</summary>
    internal Action<string?>? LanguageChosen { get; set; }

    /// <summary>The syntax the user picked for this file, or null for automatic. Set it before the editor shows, or any time to change it.</summary>
    internal string? LanguageChoice
    {
        get => frame.LanguageOverride;
        set { frame.LanguageOverride = value; UpdateLanguageLabel(); }
    }

    private void WireSyntaxPicker()
    {
        var strip = this.FindControl<Border>("LanguageStrip")!;
        strip.BorderBrush = Ui.BorderBrush;
        languageButton = this.FindControl<Button>("LanguageButton")!;
        languageButton.Foreground = Ui.Muted;
        languageButton.Click += (_, _) => OpenLanguageMenu();
        frame.LanguageDetected += (_, _) => UpdateLanguageLabel();
        UpdateLanguageLabel();
    }

    // The label follows the pass that colored the text, so it never waits for sniffing on the UI thread.
    private void UpdateLanguageLabel()
    {
        if (languageButton is null) return;
        var name = SyntaxDetection.DisplayName(frame.DetectedLanguage, CustomHighlighting.Current);
        languageButton.Content = frame.LanguageOverride is null ? name : name + " (chosen)";
    }

    private void OpenLanguageMenu()
    {
        var menu = new ContextMenu { Placement = PlacementMode.TopEdgeAlignedRight };
        void Pick(string? scope) { LanguageChoice = scope; LanguageChosen?.Invoke(scope); }
        MenuItem Item(string label, string? scope, bool selected)
        {
            var item = Ui.Menu(label, () => Pick(scope));
            if (selected) item.Icon = new TextBlock { Text = "✓" };
            return item;
        }
        var choice = frame.LanguageOverride;
        menu.Items.Add(Item("Detect automatically", null, choice is null));
        menu.Items.Add(Item("Plain text", TextMateHighlighter.PlainText, choice == TextMateHighlighter.PlainText));
        menu.Items.Add(new Separator());
        foreach (var definition in CustomHighlighting.Current.GroupBy(item => item.Scope).Select(group => group.Last()))
            menu.Items.Add(Item(definition.Name, definition.Scope, choice == definition.Scope));
        foreach (var (name, scope) in SyntaxDetection.Languages)
            menu.Items.Add(Item(name, scope, choice == scope));
        menu.Open(languageButton);
    }
}