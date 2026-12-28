using System.Xml.Linq;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace Tereditor.Plugins.UI.Kit;

public static partial class Ui
{
    public static readonly LinearGradientBrush FadeFromElevated = Fade();
    public static readonly LinearGradientBrush FadeToElevated = Fade();
    /// <summary>Resource key for the selected-text foreground; null when the theme keeps the native foreground.</summary>
    public const string SelectionForegroundKey = "ThemeSelectionForeground";
    public static readonly FontFamily InterfaceFont = new("avares://Tereditor.Plugins.UI.Kit/Assets/Fonts#Geist");
    public const FontWeight InterfaceWeight = (FontWeight)370;
    public static readonly FontFamily CodeFont = new("avares://Tereditor.Plugins.UI.Kit/Assets/Fonts#JetBrains Mono");
    private static readonly Dictionary<string, IBrush> Icons = [];

    /// <summary>The applied manifest. Consumers that paint outside these brushes rebuild on <see cref="ThemeChanged"/>: subscribe on attach and
    /// unsubscribe on detach, because the event is static and keeps its subscribers alive. Outside brand marks no color is written as a
    /// literal: it would stop following themes, and nothing reports that. The kit has no default: the app applies one before anything reads it.</summary>
    public static ThemeManifest Theme { get; private set; } = null!;

    /// <summary>Raised after every brush of a new theme has been written, so no consumer observes half a palette.</summary>
    public static event Action? ThemeChanged;

    /// <summary>Whether agent icons with a brand colour of their own (see <see cref="AgentColor"/>) are drawn in it; off, the default, draws every agent icon plain. The host's shared setting, applied by the app.</summary>
    public static bool ColoredAgentIcons { get; private set; }

    /// <summary>Raised after <see cref="ColoredAgentIcons"/> changes, so every open <see cref="SvgAsset"/> with an agent redraws.</summary>
    public static event Action? AgentIconsChanged;

    public static void ApplyAgentIcons(bool colored)
    {
        if (ColoredAgentIcons == colored) return;
        ColoredAgentIcons = colored;
        AgentIconsChanged?.Invoke();
    }

    /// <summary>
    /// A single brand colour for a one-colour mark, only where the agent has one: Claude's orange, and the Agent Client Protocol's white on a dark theme
    /// (its canonical colour; a light theme keeps the text colour, because white would vanish there). Codex, OpenAI and Air Gateway ship no brand colour,
    /// so they stay plain. Pi has three (see <see cref="AgentPalette"/>) and omp a gradient (see <see cref="AgentDrawing"/>).
    /// </summary>
    public static Color? AgentColor(string agent) => agent switch
    {
        "claude" => Color.FromRgb(0xD9, 0x77, 0x57),
        "acp" when !Theme.IsLight => Colors.White,
        _ => null
    };

    /// <summary>
    /// The brand colours of a mark drawn in several, in the order the mark's `currentColor` paths appear: Pi's salmon top bar, yellow foot and blue stem,
    /// measured from the logo on pi.dev (no light-theme variants: the reference has none). Documented in `pi-color.svg`.
    /// </summary>
    public static Color[]? AgentPalette(string agent) => agent == "pi" ? [Color.FromRgb(0xE3, 0x95, 0x86), Color.FromRgb(0xE9, 0xC0, 0x69), Color.FromRgb(0x61, 0x98, 0xBB)] : null;

    /// <summary>
    /// The whole colored SVG of a mark whose colors are no flat fill, drawn in place of the plain mark: omp's mark in its pink, violet and cyan gradient,
    /// from the oh-my-pi repository, one for every theme. Documented in `omp-color.svg`.
    /// </summary>
    public static string? AgentDrawing(string agent) => agent == "omp"
        ? """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#f84fcc"/><stop offset=".5" stop-color="#9362f4"/><stop offset="1" stop-color="#00dbe4"/></linearGradient></defs><path fill="url(#g)" d="M10 14h44v9H43v33h-9V23h-9v22h-9V23H10z"/></svg>"""
        : null;

    /// <summary>The fill of every chip: the terminal background nudged towards the text colour, so a chip floats on it in any theme (contrast with the background 1.2 or more).</summary>
    public static readonly SolidColorBrush ChipFill = new();

    /// <summary>The corner radius of every chip, header pill, avatar badge and tooltip bubble.</summary>
    public static readonly CornerRadius ChipRadius = new(4);

    /// <summary>The inner padding of a tooltip bubble, so its text clears the rounded edge.</summary>
    public static readonly Thickness TooltipPadding = new(8);

    /// <summary>The gap between a tooltip bubble and the element it describes.</summary>
    public const double TooltipGap = 6;

    /// <summary>A colour moved <paramref name="percent"/> of the way from <paramref name="from"/> towards <paramref name="toward"/>.</summary>
    public static Color Blend(Color from, Color toward, int percent)
    {
        byte Mix(byte a, byte b) => (byte)Math.Round(a + (b - a) * percent / 100.0);
        return Color.FromRgb(Mix(from.R, toward.R), Mix(from.G, toward.G), Mix(from.B, toward.B));
    }

    public static void Apply(ThemeManifest theme)
    {
        if (ReferenceEquals(theme, Theme)) return;
        Theme = theme;
        ApplyRoles(theme);
        ChipFill.Color = Blend(Terminal.Color, TextBrush.Color, 10);
        FadeFromElevated.GradientStops[0].Color = FadeToElevated.GradientStops[1].Color = Elevated.Color;
        FadeFromElevated.GradientStops[1].Color = FadeToElevated.GradientStops[0].Color = Alpha(Elevated.Color, 0);
        if (Application.Current is { } app) ApplyResources(app);
        ThemeChanged?.Invoke();
    }

    /// <summary>Writes the theme values that application styles read as resources rather than through these brushes.</summary>
    public static void ApplyResources(Application app)
    {
        app.Resources[SelectionForegroundKey] = SelectionText is { } foreground ? new SolidColorBrush(foreground) : null;
        if (!app.Styles.OfType<ControlStyles>().Any())
            app.Styles.Add(new ControlStyles());
        // High contrast keeps a 2px resting hairline thumb; other themes hide it until the viewer shows intent.
        app.Resources["QuietScrollThumbRest"] = Theme.IsHighContrast ? Hint : Brushes.Transparent;
        app.Resources["QuietScrollThumbInset"] = new Thickness(Theme.IsHighContrast ? 2 : 0);
        QuietScroll.Install();
        foreach (var state in new[] { "", "PointerOver", "Pressed", "Disabled" })
        {
            var disabled = state == "Disabled";
            app.Resources["ButtonBackground" + state] = disabled ? ControlDisabledFill : state == "" ? ControlFill : Hover;
            app.Resources["ButtonForeground" + state] = disabled ? ControlDisabledText : TextBrush;
            app.Resources["ButtonBorderBrush" + state] = disabled ? ControlDisabledBorder : ControlBorder;
            app.Resources["RepeatButtonBackground" + state] = disabled || state == "" ? Brushes.Transparent : Hover;
            app.Resources["RepeatButtonForeground" + state] = disabled ? ControlDisabledText : state == "" ? Muted : TextBrush;
            app.Resources["ToggleButtonBackground" + state] = disabled ? ControlDisabledFill : state == "" ? ControlFill : Hover;
            app.Resources["ToggleButtonForeground" + state] = disabled ? ControlDisabledText : TextBrush;
            app.Resources["ToggleButtonBorderBrush" + state] = disabled ? ControlDisabledBorder : ControlBorder;
            app.Resources["ToggleButtonBackgroundChecked" + state] = disabled ? ControlDisabledFill : PrimaryMuted;
            app.Resources["ToggleButtonForegroundChecked" + state] = disabled ? ControlDisabledText : TextBrush;
            app.Resources["ToggleButtonBorderBrushChecked" + state] = disabled ? ControlDisabledBorder : Accent;
            // A checked radio button reads like a checked box: the accent fill with the readable on-accent dot, never Fluent's fixed white.
            app.Resources["RadioButtonOuterEllipseCheckedFill" + state] = disabled ? ControlDisabledFill : state == "" ? PrimaryFill : PrimaryFillHover;
            app.Resources["RadioButtonOuterEllipseCheckedStroke" + state] = disabled ? ControlDisabledBorder : PrimaryFill;
            app.Resources["RadioButtonCheckGlyphFill" + state] = disabled ? ControlDisabledText : OnPrimary;
            app.Resources["RadioButtonCheckGlyphStroke" + state] = disabled ? ControlDisabledText : OnPrimary;
            foreach (var value in new[] { "Unchecked", "Checked", "Indeterminate" })
            {
                var selected = value != "Unchecked";
                var suffix = value + state;
                app.Resources["CheckBoxForeground" + suffix] = disabled ? ControlDisabledText : TextBrush;
                app.Resources["CheckBoxCheckBackgroundFill" + suffix] = disabled ? ControlDisabledFill : selected ? (state == "" ? PrimaryFill : PrimaryFillHover) : ControlFill;
                app.Resources["CheckBoxCheckBackgroundStroke" + suffix] = disabled ? ControlDisabledBorder : selected ? PrimaryFill : ControlBorder;
                app.Resources["CheckBoxCheckGlyphForeground" + suffix] = disabled ? ControlDisabledText : OnPrimary;
            }
        }
        foreach (var fluent in app.Styles.OfType<FluentTheme>())
            if (fluent.Palettes.TryGetValue(Theme.IsLight ? ThemeVariant.Light : ThemeVariant.Dark, out var palette))
                palette.Accent = Accent.Color;
    }

    private static Color ReadableForeground(Color preferred, params Color[] backgrounds)
    {
        static double Luminance(Color color)
        {
            static double Linear(byte channel)
            {
                var value = channel / 255.0;
                return value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
            }
            return .2126 * Linear(color.R) + .7152 * Linear(color.G) + .0722 * Linear(color.B);
        }
        double Contrast(Color foreground) => backgrounds.Min(background =>
        {
            var a = Luminance(foreground);
            var b = Luminance(background);
            return (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);
        });
        if (Contrast(preferred) >= 4.5) return preferred;
        return Contrast(Colors.Black) >= Contrast(Colors.White) ? Colors.Black : Colors.White;
    }

    private static LinearGradientBrush Fade() => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
        GradientStops = [new GradientStop { Offset = 0 }, new GradientStop { Offset = 1 }]
    };

    /// <summary>The reference's alpha scale: a percentage of the colour's own alpha.</summary>
    public static Color Alpha(Color color, int percent) =>
        Color.FromArgb((byte)Math.Round(color.A * percent / 100.0, MidpointRounding.AwayFromZero), color.R, color.G, color.B);

    /// <summary>A translucent colour composited over an opaque background, for native surfaces without alpha.</summary>
    public static Color Over(Color color, Color background)
    {
        byte Mix(byte top, byte bottom) => (byte)Math.Round((top * color.A + bottom * (255 - color.A)) / 255.0);
        return Color.FromRgb(Mix(color.R, background.R), Mix(color.G, background.G), Mix(color.B, background.B));
    }

    /// <param name="name">A core icon name, or <c>file-type:&lt;name&gt;</c> for a single-colour file-type icon such as <c>file-type:python</c>.</param>
    /// <param name="color">The tint; ignored for <c>brand</c>, the app's logo, which shows in its own colours.</param>
    public static Control Icon(string name, IBrush? color = null, double size = 16)
    {
        // A core file-type icon (the single-colour set): its pale accent keeps the reduced alpha, the rest takes the tint.
        if (name.StartsWith("file-type:", StringComparison.Ordinal) && FileTypeIcons.Resolve(name["file-type:".Length..]).Bytes is { } artwork)
            return new SvgAsset(artwork, size, color ?? TextBrush);
        if (!Icons.TryGetValue(name, out var mask))
        {
            using var stream = AssetLoader.Open(new Uri($"avares://Tereditor.Plugins.UI.Kit/Assets/Icons/{name}.{(name == "brand" ? "png" : "svg")}"));
            if (name == "brand") mask = new ImageBrush(new Bitmap(stream)) { Stretch = Stretch.Uniform };
            else
            {
                var svg = XDocument.Load(stream).Root!;
                var drawing = new DrawingGroup();
                drawing.Children.Add(new GeometryDrawing { Brush = Brushes.Transparent, Geometry = new RectangleGeometry(new Rect(0, 0, 24, 24)) });
                foreach (var path in svg.Elements().Where(element => element.Name.LocalName == "path"))
                    drawing.Children.Add(new GeometryDrawing { Brush = Brushes.White, Geometry = Geometry.Parse("F1 " + path.Attribute("d")!.Value) });
                mask = new DrawingBrush { Drawing = drawing, Stretch = Stretch.Fill };
            }
            Icons[name] = mask;
        }
        if (name == "brand") return new Border { Width = size, Height = size, Background = mask, VerticalAlignment = VerticalAlignment.Center };
        return new Border
        {
            Width = size,
            Height = size,
            Background = color ?? Muted,
            OpacityMask = mask,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    internal static IBrush SyntaxBrush(string role) => new SolidColorBrush(Theme.Syntax.GetValueOrDefault(role, TextBrush.Color));

    public static double FontSize { get; set; } = 14;
    public static TextBlock Text(string text, IBrush? color = null, double? size = null) => new()
    {
        Text = text,
        Foreground = color ?? Muted,
        FontSize = size ?? FontSize,
        FontWeight = InterfaceWeight,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    /// <summary>
    /// <see cref="Text"/> that can be selected with the pointer and copied (Ctrl/Cmd+C, or Copy in the right-click menu). It looks the same
    /// as <see cref="Text"/>; use it for text a person may want to copy, such as a title.
    /// </summary>
    public static SelectableTextBlock SelectableText(string text, IBrush? color = null, double? size = null) => new()
    {
        Text = text,
        Foreground = color ?? Muted,
        FontSize = size ?? FontSize,
        FontWeight = InterfaceWeight,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    /// <summary>A note in a pane's scrolling body (loading, empty, a hint): it sits under what is above it, wraps and is never cut off.</summary>
    public static TextBlock Note(string text, IBrush? color = null, double? size = null)
    {
        var note = Text(text, color, size);
        note.VerticalAlignment = VerticalAlignment.Top; note.TextWrapping = TextWrapping.Wrap; note.TextTrimming = TextTrimming.None;
        return note;
    }

    /// <summary>A status line (loading, empty, failed) that sits in the middle of the space it is given, both ways.</summary>
    public static TextBlock Status(string text, IBrush? color = null, double? size = null)
    {
        var status = Text(text, color, size);
        status.HorizontalAlignment = HorizontalAlignment.Center; status.VerticalAlignment = VerticalAlignment.Center;
        status.TextAlignment = TextAlignment.Center; status.TextWrapping = TextWrapping.Wrap; status.TextTrimming = TextTrimming.None;
        status.Margin = new Thickness(24);
        return status;
    }

    public static StackPanel Row(string icon, string text, IBrush? color = null)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        row.Children.Add(Icon(icon, color)); row.Children.Add(Text(text, color));
        return row;
    }

    /// <summary>
    /// A control that only opens a web page: the link style (accent text, no border, a hand cursor) with ↗ after the label.
    /// It stays a focusable button, so Tab reaches it and Enter or Space opens it. Anything that acts in the app is a <see cref="Button(string, Action, string?)"/>.
    /// </summary>
    public static Button WebLink(string label, Action open)
    {
        var link = new Button { Content = label + " ↗", HorizontalAlignment = HorizontalAlignment.Left };
        link.Classes.Add("link");
        link.Click += (_, _) => open();
        return link;
    }

    public static Button Button(string label, Action action, string? icon = null)
    {
        var button = new Button
        {
            Content = icon is null ? Text(label) : Row(icon, label),
            Padding = new Thickness(12, 4),
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new(4)
        };
        foreach (var text in ((Control)button.Content!).GetLogicalDescendants().Prepend((Control)button.Content!).OfType<TextBlock>())
            text.Bind(TextBlock.ForegroundProperty, button.GetObservable(TemplatedControl.ForegroundProperty));
        foreach (var glyph in ((Control)button.Content!).GetLogicalDescendants().Prepend((Control)button.Content!).OfType<Border>())
            glyph.Bind(Border.BackgroundProperty, button.GetObservable(TemplatedControl.ForegroundProperty));
        button.Click += (_, _) => action();
        FollowEnabled(button);
        return button;
    }

    /// <summary>
    /// Labels and icons built by <see cref="Text"/> and <see cref="Icon"/> carry their own colour, so a disabled
    /// button repaints them from the disabled role and restores what they wore when it is enabled again.
    /// </summary>
    public static void FollowEnabled(Button button)
    {
        (Control Part, IBrush? Brush)[]? resting = null;
        static IBrush? Read(Control part) => part is TextBlock label ? label.Foreground : ((Border)part).Background;
        static void Write(Control part, IBrush? brush)
        {
            if (part is TextBlock label) label.Foreground = brush; else ((Border)part).Background = brush;
        }
        button.PropertyChanged += (_, e) =>
        {
            if (e.Property != InputElement.IsEffectivelyEnabledProperty) return;
            if (!button.IsEffectivelyEnabled)
            {
                // Owners replace the content after construction, so the parts are read when the state changes.
                IEnumerable<Control> parts = button.Content is Panel panel ? panel.Children : button.Content is Control single ? [single] : [];
                resting ??= [.. parts.Where(part => part is TextBlock or Border).Select(part => (part, Read(part)))];
                foreach (var (part, _) in resting) Write(part, button.Classes.Contains("primary") ? PrimaryDisabledText : ControlDisabledText);
            }
            else if (resting is not null)
            {
                foreach (var (part, brush) in resting) Write(part, brush);
                resting = null;
            }
        };
    }

    /// <summary>
    /// Gives an icon-only button the app's one highlight: hover, pressed and keyboard focus paint a <see cref="ChipRadius"/> rounded rectangle
    /// inset <see cref="IconButtonInset"/> from the button's edges (the "icon-button" style in App.axaml), so it never touches an edge or divider.
    /// </summary>
    public static void AsIconButton(Button button)
    {
        button.Classes.Add("icon-button");
        button.CornerRadius = ChipRadius;
        // The focus highlight is the rounded one the style paints; the theme's square focus rectangle would touch the edges.
        button.FocusAdorner = null;
    }

    /// <summary>The gap between an icon button's highlight and the button's own edges.</summary>
    public const double IconButtonInset = 2;

    public static Button IconButton(string icon, string tooltip, Action action)
    {
        var button = new Button
        {
            Content = Icon(icon),
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new(0)
        };
        AsIconButton(button);
        ((Border)button.Content!).Bind(Border.BackgroundProperty, button.GetObservable(TemplatedControl.ForegroundProperty));
        ToolTip.SetTip(button, tooltip);
        AutomationProperties.SetName(button, tooltip);
        button.Click += (_, _) => action();
        FollowEnabled(button);
        return button;
    }

    public static Border Frame(Control child, IBrush? background = null) => new()
    {
        Child = child,
        Background = background ?? Sidebar,
        BorderBrush = BorderBrush,
        BorderThickness = new Thickness(0, 0, 1, 1)
    };

    /// <summary>
    /// A bordered box with rounded corners whose content may fill it to the edges (a header fill, a row's hover): use it instead of one
    /// Border with ClipToBounds, which clips at the outer edge and so lets a square fill paint over the border's curve.
    /// </summary>
    public static Border RoundedFrame(Control child, double radius = 6) => new()
    {
        BorderBrush = BorderBrush,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(radius),
        // Avalonia strokes the border along its middle at the given radius, so the inner edge's radius is half a border smaller.
        Child = new Border { CornerRadius = new CornerRadius(radius - 0.5), ClipToBounds = true, Child = child }
    };

    public static void Place(Grid grid, Control child, int row = 0, int column = 0)
    {
        Grid.SetRow(child, row); Grid.SetColumn(child, column); grid.Children.Add(child);
    }

    /// <summary>How long ago <paramref name="time"/> was, measured against the given now rather than the clock.</summary>
    public static string RelativeTime(DateTimeOffset time, DateTimeOffset now)
    {
        var elapsed = now - time;
        if (elapsed < TimeSpan.FromMinutes(1)) return "just now";
        if (elapsed < TimeSpan.FromHours(1)) return $"{(int)elapsed.TotalMinutes}m ago";
        if (elapsed < TimeSpan.FromDays(1)) return $"{(int)elapsed.TotalHours}h ago";
        return $"{(int)elapsed.TotalDays}d ago";
    }

    public static MenuItem Menu(string label, Action action, bool enabled = true)
    {
        var item = new MenuItem { Header = label, IsEnabled = enabled };
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>A menu item with the registry's icon for its meaning; items of one menu share the icon column.</summary>
    public static MenuItem IconMenu(string label, Action action, ActionIcon icon, bool enabled = true)
    {
        var item = Menu(label, action, enabled);
        item.Icon = ActionIcons.Create(icon);
        return item;
    }

    /// <summary>One option of a segmented toggle: shared hover feedback and an accent outline when selected. Use it instead of plain toggle
    /// buttons, which a second click leaves with nothing selected.</summary>
    public static ToggleButton Segment(string name, string label)
    {
        var button = new SegmentToggle
        {
            Name = name,
            Content = label,
            Height = 20,
            Padding = new Thickness(8, 0),
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Center,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Background = Brushes.Transparent,
            Foreground = Muted
        };
        AutomationProperties.SetName(button, label);
        return button;
    }

    /// <summary>A view-mode button of a header bar (Preview, Source): the look of the Markdown view's. Show its state with <see cref="PaintMode"/>.</summary>
    public static Button ModeButton(string name, string label)
    {
        var button = new Button
        {
            Name = name,
            Content = label,
            FontSize = 12,
            MinHeight = 0,
            Padding = new Thickness(8, 2),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(button, label);
        PaintMode(button, false);
        return button;
    }

    /// <summary>Marks a mode button as the shown one or not: the hover fill and the text color.</summary>
    public static void PaintMode(Button button, bool active)
    {
        button.Background = active ? Hover : Brushes.Transparent;
        button.Foreground = active ? TextBrush : Muted;
    }

    /// <summary>The elevated, rounded chip that holds a path or a list value.</summary>
    public static Border Chip(Control child, Thickness? padding = null) => new()
    {
        Background = Elevated,
        CornerRadius = new CornerRadius(4),
        Padding = padding ?? new Thickness(8, 2),
        Child = child
    };
}