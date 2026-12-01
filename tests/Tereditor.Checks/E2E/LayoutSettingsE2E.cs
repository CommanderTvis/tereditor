using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;

using Tereditor.UI.Docking;
using Tereditor.UI.Panels;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks.E2E;

internal static class LayoutSettingsE2E
{
    internal static void Run(string root)
    {
        DefaultWindow(root);
        GroupLimitInput(root);
        ContainerWidths(root);
        GrandfatheredLimit(root);
        GroupLimitStaysLocal(root);
    }

    private static SettingsView Open(E2eWorkspace app)
    {
        app.OpenSettings();
        Until(() => app.Window.OpenSettingsViews.Any());
        var settings = app.Window.OpenSettingsViews.Single();
        app.Click(settings.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "Settings_Layout"));
        return settings;
    }

    private static bool Label(Button button, string label) => button.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text == label);

    private static void DefaultWindow(string root)
    {
        using var app = new E2eWorkspace(Path.Combine(root, "layout-settings-default"), openFiles: false, defaultLayout: true);
        var layout = app.Window.Layout.State;
        var right = layout.Groups.Single(group => group.Region == "right");
        Require(right.Tools.Select(tab => tab.Id).SequenceEqual(["files", DockState.SpecsTool, DockState.ReviewTool, "agent", "forge"]) &&
            app.Window.Layout.Selected(right.Id)?.Id == "files", "A new window shows one right pane, on Files.");
        Require(layout.Groups.Single(group => group.Region == "left").Tools.Select(tab => tab.Id).SequenceEqual(["projects"]) &&
            layout.Groups.Select(group => group.Region).Order().SequenceEqual(["center", "left", "right"]) && layout.LeftVisible && layout.RightVisible,
            "A new window shows Projects on the left, the center and one right pane, with no bottom area.");
        NoCenterSeparator(app);
        // TEREDITOR_WINDOW_SHOTS names a folder to save the new window's render in, to look at the default layout in light and dark.
        if (Environment.GetEnvironmentVariable("TEREDITOR_WINDOW_SHOTS") is { Length: > 0 } shots)
        {
            Directory.CreateDirectory(shots);
            foreach (var (name, variant) in new[] { ("light", Avalonia.Styling.ThemeVariant.Light), ("dark", Avalonia.Styling.ThemeVariant.Dark) })
            {
                Avalonia.Application.Current!.RequestedThemeVariant = variant;
                Until(() => app.Window.ActualThemeVariant == variant);
                using var frame = app.Window.CaptureRenderedFrame()!;
                frame.Save(Path.Combine(shots, $"default-window-{name}.png"), PngBitmapEncoderOptions.Default);
            }
            Avalonia.Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Default;
        }
        var settings = Open(app);
        Require(!settings.GetLogicalDescendants().OfType<Button>().Any(button => new[] { "Reset frame", "Set default", "Apply now…", "Save current" }.Any(label => Label(button, label))),
            "Layout settings offer no layout to choose, save or reset.");
        settings.Close();
        Console.WriteLine("PASS layout settings: a new window starts with the default layout, and Settings offers no other layout or reset");
    }

    private static void GroupLimitInput(string root)
    {
        using var app = new E2eWorkspace(Path.Combine(root, "layout-settings-limit"));
        Require(app.Window.Layout.State.Groups.All(group => group.Region != "bottom"), "The workspace has no bottom zone.");
        var settings = Open(app);
        var limit = settings.GetLogicalDescendants().OfType<NumericUpDown>().Single(input => input.Name == "GroupLimit_side");
        settings.UpdateLayout();
        var steps = limit.GetVisualDescendants().OfType<RepeatButton>().ToArray();
        var digits = limit.GetVisualDescendants().OfType<TextBox>().Single();
        Require(steps.Length == 2 && steps.All(step => step.Bounds.Width == 22) && digits.Bounds.Width >= 36,
            $"A group limit leaves its digits room beside two narrow steppers ({digits.Bounds.Width} beside {string.Join(", ", steps.Select(step => step.Bounds.Width))}).");
        var spinner = limit.GetVisualDescendants().OfType<ButtonSpinner>().Single();
        var outline = spinner.GetVisualDescendants().OfType<Border>().First(border => border.BorderThickness == limit.BorderThickness);
        var outlineOrigin = outline.TranslatePoint(default, limit)!.Value;
        Require(outlineOrigin.Y >= 0 && outlineOrigin.Y + outline.Bounds.Height <= limit.Bounds.Height && digits.Bounds.Height <= limit.Bounds.Height,
            $"A compact number input must contain its complete outline and digits (input {limit.Bounds.Height}, outline {outlineOrigin.Y} + {outline.Bounds.Height}, digits {digits.Bounds.Height}).");
        var increase = steps.Single(step => step.Name == "PART_IncreaseButton");
        var decrease = steps.Single(step => step.Name == "PART_DecreaseButton");
        var original = limit.Value;
        app.Click(increase);
        Require(limit.Value == original + 1, "The compact increase stepper must remain clickable.");
        app.Click(decrease);
        Require(limit.Value == original, "The compact decrease stepper must remain clickable.");
        limit.Value = limit.Minimum; Settle();
        Require(!decrease.IsEnabled && increase.IsEnabled, "The minimum disables only the decrease stepper.");
        limit.Value = limit.Maximum; Settle();
        Require(!increase.IsEnabled && decrease.IsEnabled, "The maximum disables only the increase stepper.");
        limit.Value = original;
        var ink = (digits.Foreground as Avalonia.Media.ISolidColorBrush)?.Color ?? default;
        Require(settings.ActualThemeVariant == app.Window.ActualThemeVariant &&
            (settings.ActualThemeVariant != Avalonia.Styling.ThemeVariant.Dark || ink.R + ink.G + ink.B > 3 * 160),
            $"Settings takes its window's theme variant, so Fluent inputs stay legible ({settings.ActualThemeVariant} beside {app.Window.ActualThemeVariant}, {ink}).");
        settings.Close();
        Console.WriteLine("PASS layout settings: the group limit input keeps its digits and compact steppers");
    }

    private static void ContainerWidths(string root)
    {
        using var app = new E2eWorkspace(Path.Combine(root, "layout-settings-widths"));
        var settings = Open(app);
        settings.Width = 1200; Settle();
        var limits = settings.GetLogicalDescendants().OfType<StackPanel>().Single(panel => panel.Name == "GroupLimits");
        Require(limits.MaxWidth == 384 && limits.Bounds.Width <= 384,
            "Layout settings controls must retain their reference container widths even when Settings has extra space.");
        settings.Close();
        Console.WriteLine("PASS upstream layout.spec.ts: Layout settings controls keep their container-preset max-widths");
    }

    private static void GrandfatheredLimit(string root)
    {
        var source = Environment.GetEnvironmentVariable("TEREDITOR_TEST_GIT_SOURCE");
        if (string.IsNullOrEmpty(source)) { Console.WriteLine("SKIP upstream side-group overage: set TEREDITOR_TEST_GIT_SOURCE."); return; }
        var directory = WorkspaceTabsE2E.Repository(root, "layout-side-overage", source);
        using (var app = new E2eWorkspace(directory))
        {
            void SaveLimit(int value)
            {
                var settings = Open(app);
                var spin = settings.GetLogicalDescendants().OfType<NumericUpDown>().Single(input => input.Name == "GroupLimit_side");
                var original = app.Window.Layout.State.SideLimit;
                var text = spin.GetVisualDescendants().OfType<TextBox>().Single();
                app.Click(text);
                var gesture = Application.Current!.PlatformSettings!.HotkeyConfiguration.SelectAll.First();
                var command = gesture.KeyModifiers.HasFlag(KeyModifiers.Meta) ? RawInputModifiers.Meta : RawInputModifiers.Control;
                settings.KeyPress(Key.A, command, PhysicalKey.A, null);
                settings.KeyRelease(Key.A, command, PhysicalKey.A, null);
                settings.KeyTextInput(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Require(text.Text == value.ToString(System.Globalization.CultureInfo.InvariantCulture), "Select-all and typing must replace the displayed numeric draft.");
                settings.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null); Settle();
                var save = settings.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "SaveGroupLimit_side");
                Until(() => save.IsEnabled);
                Require(app.Window.Layout.State.SideLimit == original, "Editing a group limit must remain a draft until Save.");
                app.Click(save);
                Until(() => app.Window.Layout.State.SideLimit == value);
                settings.Close();
            }
            SaveLimit(3);
            app.Window.Layout.NewTerminal(app.Center);
            var id = app.Window.Layout.Tabs(app.Center).Single(tab => tab.Kind == "terminal").Id;
            app.SplitAction(app.Find<Button>("Tab_" + id.Replace(':', '_')), "Right");
            Require(app.Window.Layout.State.Groups.Count(group => group.Region == "right") == 3, "The saved limit must permit the third right group.");
            WorkspaceTabsE2E.CreateWorkspace(app, "workspace-1");
            SaveLimit(2);
            WorkspaceTabsE2E.Switch(app, directory);
            Require(app.Window.Layout.State.Groups.Count(group => group.Region == "right") == 3, "A lowered limit must retain existing groups across workspace switches.");
            foreach (var name in new[] { "Tab_files", "Tab_" + id.Replace(':', '_') })
            {
                var tab = app.Find<Button>(name);
                app.Click(tab, mouseButton: MouseButton.Right); Until(() => tab.ContextMenu!.IsOpen);
                var choice = app.SplitItem(tab, "Right");
                Require(!choice.IsEnabled && ((string)choice.Header!).EndsWith(" — limited to 2", StringComparison.Ordinal),
                    "An accepted overage must disable the region split command and explain the new limit.");
                tab.ContextMenu!.Close();
            }
            Require(app.Window.Layout.State.Groups.Count(group => group.Region == "right") == 3, "Inspecting disabled commands must preserve the accepted overage.");
        }
        using (var app = new E2eWorkspace(directory, openFiles: false))
            Require(app.Window.Layout.State.SideLimit == 2 && app.Window.Layout.State.Groups.Count(group => group.Region == "right") == 3,
                "Reload must preserve the saved limit and the grandfathered groups.");
        Console.WriteLine("PASS upstream layout.spec.ts: an accepted side-group overage is grandfathered without allowing further growth");
    }

    private static void GroupLimitStaysLocal(string root)
    {
        using var app = new E2eWorkspace(Path.Combine(root, "layout-settings-local"));
        var settings = Open(app);
        NumericUpDown Limit(SettingsView view) => view.GetLogicalDescendants().OfType<NumericUpDown>().Single(input => input.Name == "GroupLimit_side");
        Button SaveButton() => settings.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "SaveGroupLimit_side");
        Limit(settings).Value = 7;
        app.Click(SaveButton());
        Until(() => Limit(settings).Value == 7 && !SaveButton().IsEnabled);
        settings.Close();
        using var peer = app.NewWindow();
        var peerSettings = Open(peer);
        Require(app.Window.Layout.State.SideLimit == 7 && Limit(peerSettings).Value == 6, "Group limits stay window-local.");
        peerSettings.Close();
        Console.WriteLine("PASS upstream layout.spec.ts: group limits remain window-local");
    }

    private static void NoCenterSeparator(E2eWorkspace app) =>
        Require(!app.Window.GetLogicalDescendants().OfType<ResizeHandle>().Any(handle => handle.Name!.StartsWith("CenterSeparator_", StringComparison.Ordinal)),
            "The main column must have no split separator.");
}