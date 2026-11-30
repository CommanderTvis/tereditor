using System.Runtime.InteropServices;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Panels;

namespace Tereditor.Checks;

/// <summary>
/// Number boxes under the application's real styles centre their value vertically and inset it like a text box, and
/// fields with attached buttons keep their whole rounded outline.
/// </summary>
internal static class NumberBoxCenteringChecks
{
    internal static void RunUi()
    {
        var app = Application.Current!;
        var previous = app.RequestedThemeVariant;
        try
        {
            foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                app.RequestedThemeVariant = variant;
                // A stock number box (plugin settings), one built like a Settings row, one like a group limit at a
                // fixed height, and a text box and a combo box for the inset and the height.
                var plain = new NumericUpDown { Value = 13, Minimum = 0, Maximum = 99 };
                var row = new NumericUpDown { Value = 13, Minimum = 10, Maximum = 24, Increment = 1 };
                SettingsView.CompactSteppers(row, 24); SettingsView.FitDigits(row, 24);
                var limit = new NumericUpDown { Value = 4, Minimum = 1, Maximum = 32, Height = 28, MinHeight = 28, FontSize = 13 };
                SettingsView.CompactSteppers(limit, 22); SettingsView.FitDigits(limit, 22);
                var text = new TextBox { Text = "13" };
                var combo = new ComboBox { ItemsSource = new[] { "One" }, SelectedIndex = 0 };
                var window = new Window { Width = 360, Height = 300, FontFamily = Ui.InterfaceFont, Content = new StackPanel { Spacing = 8, Children = { plain, row, limit, text, combo } } };
                window.Show();
                try
                {
                    window.UpdateLayout();
                    var textInset = Value(text).TranslatePoint(default, text)!.Value.X;
                    foreach (var (name, box) in new[] { ("stock", plain), ("settings row", row), ("fixed-height", limit) })
                    {
                        var presenter = Value(box);
                        var origin = presenter.TranslatePoint(default, box)!.Value;
                        // The presenter draws its line at its top, so the line's centre is half its desired height down.
                        var offset = Math.Abs(origin.Y + presenter.DesiredSize.Height / 2 - box.Bounds.Height / 2);
                        Require(offset <= 1, $"{variant} {name} number box: the value's center is {offset:0.0}px from the field's center (value top {origin.Y:0.0}, line {presenter.DesiredSize.Height:0.0}, field {box.Bounds.Height:0.0}).");
                        Require(Math.Abs(origin.X - textInset) <= 0.5, $"{variant} {name} number box: the value starts {origin.X:0.0}px in, a text box's {textInset:0.0}px.");
                        var scroll = box.GetVisualDescendants().OfType<ScrollViewer>().First();
                        Require(scroll.Extent.Height <= scroll.Viewport.Height + 0.5, $"{variant} {name} number box scrolls its value ({scroll.Extent.Height:0.0} in {scroll.Viewport.Height:0.0}px).");
                        Require(presenter.Bounds.Width >= presenter.DesiredSize.Width, $"{variant} {name} number box clips its digits ({presenter.Bounds.Width:0.0} of {presenter.DesiredSize.Width:0.0}px).");
                        foreach (var step in box.GetVisualDescendants().OfType<RepeatButton>().Where(step => step.Name is "PART_IncreaseButton" or "PART_DecreaseButton"))
                        {
                            var top = step.TranslatePoint(default, box)!.Value.Y;
                            Require(top >= -0.5 && top + step.Bounds.Height <= box.Bounds.Height + 0.5, $"{variant} {name}: a spinner button sticks out of its {box.Bounds.Height:0.0}px number box ({top:0.0}+{step.Bounds.Height:0.0}).");
                        }
                    }
                    Require(Math.Abs(limit.Bounds.Height - 28) <= 0.5, $"{variant}: a 28px number box laid out {limit.Bounds.Height:0.0}px high.");
                    foreach (var box in new[] { plain, row })
                        Require(Math.Abs(box.Bounds.Height - text.Bounds.Height) <= 0.5 && Math.Abs(box.Bounds.Height - combo.Bounds.Height) <= 0.5,
                            $"{variant}: a number box is {box.Bounds.Height:0.0}px high, a text box {text.Bounds.Height:0.0}px and a combo box {combo.Bounds.Height:0.0}px.");
                }
                finally { window.Close(); }
            }
        }
        finally { app.RequestedThemeVariant = previous; }
        Console.WriteLine("PASS Number box centering: number boxes center their value and inset it like a text box in light and dark");
        Outlines();
    }

    // A field with attached buttons shows its whole outline: its corners match a plain border of the same size, radius,
    // thickness and brushes. TEREDITOR_FIELD_SHOTS names a folder to save each render in, the field beside that border.
    private static void Outlines()
    {
        var shots = Environment.GetEnvironmentVariable("TEREDITOR_FIELD_SHOTS");
        if (shots is not null) Directory.CreateDirectory(shots);
        var app = Application.Current!;
        var previous = app.RequestedThemeVariant;
        var theme = Ui.Theme;
        var failures = new List<string>();
        try
        {
            foreach (var name in new[] { "dark", "light" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(name));
                app.RequestedThemeVariant = name == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
                foreach (var scale in new[] { 1, 2 }) Outlines($"{name}-{scale}x", scale, shots, failures);
            }
        }
        finally { Ui.Apply(theme); app.RequestedThemeVariant = previous; }
        Require(failures.Count == 0, "Broken field outlines:\n" + string.Join("\n", failures));
        Console.WriteLine("PASS Field outlines: number boxes, an editable combo box and a text box with a button keep their rounded corners at rest, under the pointer and focused, at 1x and 2x in light and dark");
    }

    private static void Outlines(string run, int scale, string? shots, List<string> failures)
    {
        var stock = new NumericUpDown { Value = 6, Width = 140 };
        var row = new NumericUpDown { Value = 13, Minimum = 10, Maximum = 24 };
        SettingsView.CompactSteppers(row, 24); SettingsView.FitDigits(row, 24);
        // Built like a Settings group limit.
        var limit = new NumericUpDown
        {
            Value = 6,
            Minimum = 1,
            Maximum = 32,
            Height = 28,
            MinHeight = 28,
            FontSize = 13,
            Background = Ui.Elevated,
            BorderBrush = Ui.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4)
        };
        SettingsView.CompactSteppers(limit, 22); SettingsView.FitDigits(limit, 22);
        var off = new NumericUpDown { Value = 6, Width = 140, IsEnabled = false };
        var combo = new ComboBox { IsEditable = true, Width = 140, ItemsSource = new[] { "Mono" }, Text = "Mono" };
        var search = new TextBox { Text = "runs", Width = 140, InnerRightContent = Ui.IconButton("close", "Clear", () => { }) };
        var fields = new (string Name, TemplatedControl Field)[] { ("stock", stock), ("settings-row", row), ("group-limit", limit), ("disabled", off), ("combo", combo), ("text-button", search) };
        var canvas = new Canvas();
        for (var i = 0; i < fields.Length; i++)
        {
            Canvas.SetLeft(fields[i].Field, 12); Canvas.SetTop(fields[i].Field, 12 + i * 48);
            canvas.Children.Add(fields[i].Field);
        }
        var elsewhere = new Button { Content = "Elsewhere" };
        Canvas.SetLeft(elsewhere, 12); Canvas.SetTop(elsewhere, 12 + fields.Length * 48);
        canvas.Children.Add(elsewhere);
        var window = new Window { Width = 400, Height = 360, Background = Ui.Surface, FontFamily = Ui.InterfaceFont, Content = canvas };
        window.Show();
        try
        {
            window.SetRenderScaling(scale);
            var away = new Point(390, 350);
            foreach (var (name, field) in fields)
            {
                void Rest() { window.MouseMove(away); elsewhere.Focus(); Settle(window); }
                void Compare(string state, bool wholeCorner = true) => Corners(window, canvas, field, scale, $"{run}-{name}-{state}", wholeCorner, shots, failures);
                Point Center(Visual part, double x) => part.TranslatePoint(new Point(x, part.Bounds.Height / 2), window)!.Value;
                Rest();
                Compare("rest");
                if (!field.IsEnabled)
                {
                    var frame = Outline(field);
                    if (!ReferenceEquals(frame.Background, Ui.ControlDisabledFill) || !ReferenceEquals(frame.BorderBrush, Ui.ControlDisabledBorder))
                        failures.Add($"{run}-{name}: a disabled number box does not show the disabled fill and outline.");
                    continue;
                }
                window.MouseMove(Center(field, 14)); Settle(window);
                Require(field.IsPointerOver, $"{run}-{name}: the pointer did not reach the field.");
                Compare("hover");
                window.MouseMove(away);
                ((Control?)field.GetVisualDescendants().OfType<TextBox>().FirstOrDefault() ?? field).Focus(); Settle(window);
                Require(field.IsKeyboardFocusWithin, $"{run}-{name}: the field did not take focus.");
                Compare("focus");
                if (field is NumericUpDown)
                {
                    if (!ReferenceEquals(Outline(field).BorderBrush, Ui.ControlBorderActive)) failures.Add($"{run}-{name}: a focused number box does not strengthen its outline.");
                    Rest();
                    var step = field.GetVisualDescendants().OfType<RepeatButton>().Single(button => button.Name == "PART_DecreaseButton");
                    window.MouseMove(Center(step, step.Bounds.Width / 2)); Settle(window);
                    Require(step.IsPointerOver, $"{run}-{name}: the pointer did not reach the stepper.");
                    // The stepper's hover fill belongs inside the outline, so only the outline's own curve is compared.
                    Compare("stepper-hover", wholeCorner: false);
                }
                Rest();
            }
        }
        finally { window.Close(); }
    }

    // The border that draws a field's outline.
    private static Border Outline(TemplatedControl field)
    {
        TemplatedControl owner = field is NumericUpDown ? field.GetVisualDescendants().OfType<ButtonSpinner>().Single() : field;
        var borders = owner.GetVisualDescendants().OfType<Border>().Where(border => border.TemplatedParent == owner);
        return field switch
        {
            ComboBox => borders.Single(border => border.Name == "Background"),
            TextBox => borders.Single(border => border.Name == "PART_BorderElement"),
            _ => borders.First()
        };
    }

    private static void Corners(Window window, Canvas canvas, TemplatedControl field, int scale, string label, bool wholeCorner, string? shots, List<string> failures)
    {
        const int Aside = 200;
        var outline = Outline(field);
        var at = outline.TranslatePoint(default, canvas)!.Value;
        var reference = new Border
        {
            Width = outline.Bounds.Width,
            Height = outline.Bounds.Height,
            Background = outline.Background,
            BorderBrush = outline.BorderBrush,
            BorderThickness = outline.BorderThickness,
            CornerRadius = outline.CornerRadius
        };
        Canvas.SetLeft(reference, at.X + Aside); Canvas.SetTop(reference, at.Y);
        canvas.Children.Add(reference);
        try
        {
            Settle(window);
            using var frame = window.CaptureRenderedFrame()!;
            if (shots is not null) frame.Save(Path.Combine(shots, label + ".png"), PngBitmapEncoderOptions.Default);
            using var buffer = frame.Lock();
            int Pixel(int x, int y) => Marshal.ReadInt32(buffer.Address + y * buffer.RowBytes + x * 4);
            int left = (int)Math.Round(at.X * scale), top = (int)Math.Round(at.Y * scale), shift = Aside * scale;
            int width = (int)Math.Round(outline.Bounds.Width * scale), height = (int)Math.Round(outline.Bounds.Height * scale);
            var radius = outline.CornerRadius.TopLeft;
            foreach (var (corner, onRight, onBottom) in new[] { ("top left", false, false), ("top right", true, false), ("bottom left", false, true), ("bottom right", true, true) })
            {
                // Offsets from the corner: every pixel of a patch around it, or points along the middle of the outline's curve.
                var side = (int)Math.Ceiling((radius + 3) * scale);
                var offsets = wholeCorner
                    ? Enumerable.Range(0, side * side).Select(i => (X: i % side, Y: i / side))
                    : new[] { 15, 30, 45, 60, 75 }.Select(degrees => degrees * Math.PI / 180)
                        .Select(angle => (X: (int)((0.5 + radius * (1 - Math.Cos(angle))) * scale), Y: (int)((0.5 + radius * (1 - Math.Sin(angle))) * scale)));
                // Fluent's own combo box outline blends the curve's outermost pixel a few levels apart from a plain border at 2x.
                var tolerance = !wholeCorner ? 24 : field is ComboBox ? 6 : 2;
                var wrong = offsets.Count(offset =>
                {
                    var x = left + (onRight ? width - 1 - offset.X : offset.X);
                    var y = top + (onBottom ? height - 1 - offset.Y : offset.Y);
                    int drawn = Pixel(x, y), expected = Pixel(x + shift, y);
                    return Enumerable.Range(0, 4).Any(channel => Math.Abs(((drawn >> (channel * 8)) & 255) - ((expected >> (channel * 8)) & 255)) > tolerance);
                });
                if (wrong > 0) failures.Add($"{label}: {wrong} pixels of the {corner} corner differ from a plain border.");
            }
        }
        finally { canvas.Children.Remove(reference); }
    }

    private static void Settle(Window window)
    {
        for (var i = 0; i < 2; i++)
        {
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private static TextPresenter Value(Control field) =>
        field.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault() ?? throw new InvalidOperationException("The field has no text presenter.");

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}