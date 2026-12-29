using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.VisualTree;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

// A page that fills the settings body (SettingsBody.FillHeight) as SettingsView shows it: a padded scroller, the section heading, then the page.
// The card is at least 440 high, which leaves the body 395.5 under its border and header.
internal static class SettingsCardLayout
{
    private const double MinimumCardBody = 395.5, ShortBody = 250;

    internal static void Check(string name, Control page, string buttonName, string railName, Action settle)
    {
        var heading = new TextBlock { Text = "Section", FontSize = 12, Margin = new Thickness(0, 8, 0, 0) };
        var body = new ScrollViewer { Padding = new Thickness(16), Content = new ContentControl { Content = new StackPanel { Spacing = 8, Children = { heading, new ContentControl { Content = page } } } } };
        // The narrowest card (560) less its navigation pane, where the text above the list wraps the most.
        var window = new Window { Width = 334, Height = 516, Content = body };
        window.Show();
        void Layout()
        {
            for (var pass = 0; pass < 3; pass++) { window.UpdateLayout(); settle(); }
        }
        void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(name + " at a settings body of " + window.Height + ": " + message + " (page " + page.Bounds.Height + ", extent " + body.Extent.Height + ", viewport " + body.Viewport.Height + ")");
        }
        void Verify(double height, bool expectFitWithoutScroll)
        {
            window.Height = height;
            body.Offset = default;
            Layout();
            var button = page.GetVisualDescendants().OfType<Button>().First(candidate => candidate.Name == buttonName || candidate.Content is TextBlock { Text: var text } && text == buttonName);
            var presenter = body.GetVisualDescendants().OfType<ScrollContentPresenter>().First();
            bool Shown() => button.TranslatePoint(default, presenter) is { } at && at.Y >= -0.5 && at.Y + button.Bounds.Height <= presenter.Bounds.Height + 0.5;
            Require(button.IsEffectivelyEnabled && button.Opacity == 1, "the button under the list is enabled");
            var rail = page.GetVisualDescendants().OfType<ListBox>().First(list => list.Name == railName);
            Require(rail.Bounds.Height >= 60, "the list keeps room for a row, got " + rail.Bounds.Height);
            if (!expectFitWithoutScroll || body.Extent.Height > body.Viewport.Height + 1)
            {
                if (expectFitWithoutScroll) Require(false, "the heading and the page fit without an outer scroll bar");
                body.ScrollToEnd();
                Layout();
                Require(Shown(), "scrolling to the end shows the whole button under the list");
            }
            else
                Require(Shown(), "the button under the list is whole without scrolling");
        }
        try
        {
            foreach (var height in new[] { 516, MinimumCardBody, 516, ShortBody })
                Verify(height, expectFitWithoutScroll: height != ShortBody);
            // A wider font (like Linux's DejaVu Sans) wraps the prose above the list onto extra lines; the list still keeps room
            // for a row and scrolling to the end still reaches the whole button under it.
            window.FontFamily = Ui.CodeFont;
            foreach (var height in new[] { ShortBody, MinimumCardBody, 516 })
                Verify(height, expectFitWithoutScroll: height == 516);
        }
        finally
        {
            window.Close();
            ((ContentControl)((StackPanel)((ContentControl)body.Content!).Content!).Children[1]).Content = null;
        }
    }
}