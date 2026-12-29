using System.Globalization;
using System.Text.Json.Nodes;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit;
using Tereditor.Plugins.UI.Kit.Markdown;
using Tereditor.Plugins.UI.Kit.Visualization;

namespace Tereditor.A2ui.Avalonia;

public sealed partial class A2uiSurfaceView
{
    private static TextBlock Caption(string @class) => new() { Classes = { @class }, TextWrapping = TextWrapping.Wrap, IsVisible = false };

    private Entry Create(string type, string key)
    {
        switch (type)
        {
            case "#placeholder":
                return new Entry(type, new TextBlock { Classes = { "a2ui-placeholder", "a2ui-leaf" }, TextWrapping = TextWrapping.Wrap });
            case "Text":
                {
                    // The host stays the entry's control while the text changes between prose and tables.
                    return new Entry(type, new StackPanel { Classes = { "a2ui-text-host", "a2ui-leaf" } }) { State = new List<(string Signature, Control Control)>() };
                }
            case "Image":
                {
                    var media = new MediaState(this);
                    return new Entry(type, media.Root) { Media = media };
                }
            case "Icon":
                return new Entry(type, new A2uiGlyph { Classes = { "a2ui-icon", "a2ui-leaf" }, Width = 24, Height = 24 });
            case "Video":
            case "AudioPlayer":
                {
                    var open = new Button { Classes = { "a2ui-button" }, Content = "Open", VerticalAlignment = VerticalAlignment.Center };
                    var title = new TextBlock { Classes = { "a2ui-media-title" }, TextWrapping = TextWrapping.Wrap };
                    var address = new TextBlock { Classes = { "a2ui-address" }, TextTrimming = TextTrimming.CharacterEllipsis };
                    var glyph = new A2uiGlyph { Geometry = A2uiIcons.Get(type == "Video" ? "play" : "volumeUp"), Width = 24, Height = 24, VerticalAlignment = VerticalAlignment.Center };
                    var text = new StackPanel { Children = { title, address }, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0) };
                    var row = new DockPanel { LastChildFill = true };
                    DockPanel.SetDock(glyph, Dock.Left);
                    DockPanel.SetDock(open, Dock.Right);
                    row.Children.Add(glyph);
                    row.Children.Add(open);
                    row.Children.Add(text);
                    var poster = type == "Video" ? new MediaState(this) : null;
                    var body = new StackPanel();
                    if (poster is not null) body.Children.Add(poster.Root);
                    body.Children.Add(row);
                    var card = new Border { Classes = { "a2ui-media-card", "a2ui-leaf" }, Child = body };
                    var entry = new Entry(type, card) { Label = title, Message = address, Media = poster, Focus = open };
                    open.Click += (_, _) =>
                    {
                        if (entry.Text is { } url) host.OpenMedia(SurfaceId, url);
                    };
                    return entry;
                }
            case "Row":
            case "Column":
                {
                    var panel = new A2uiFlexPanel { Classes = { "a2ui-" + type.ToLowerInvariant() } };
                    return new Entry(type, panel) { Items = panel };
                }
            case "List":
                {
                    var panel = new A2uiFlexPanel { Classes = { "a2ui-list" } };
                    var viewer = new ScrollViewer { Content = panel, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
                    return new Entry(type, viewer) { Items = panel };
                }
            case "Card":
                return new Entry(type, new Border { Classes = { "a2ui-card", "a2ui-leaf" } });
            case "Tabs":
                return new Entry(type, new TabControl { Classes = { "a2ui-tabs", "a2ui-leaf" } });
            case "Modal":
                {
                    // The background makes the whole trigger answer a press, also between and beside its words.
                    var trigger = new Border { Classes = { "a2ui-modal-trigger" }, Background = Brushes.Transparent };
                    var entry = new Entry(type, trigger);
                    trigger.AddHandler(Button.ClickEvent, (_, args) => { OpenModal(entry); args.Handled = true; }, RoutingStrategies.Bubble);
                    trigger.Tapped += (_, args) =>
                    {
                        // A button in the trigger answers with its own Click, and a disabled one with nothing.
                        if (args.Handled || OnButton(trigger, args)) return;
                        OpenModal(entry);
                        args.Handled = true;
                    };
                    return entry;
                }
            case "Divider":
                return new Entry(type, new Border { Classes = { "a2ui-divider" } });
            case "Button":
                {
                    var button = new Button { Classes = { "a2ui-button", "a2ui-leaf" } };
                    var entry = new Entry(type, button);
                    button.Click += (_, _) => Act(entry);
                    button.AddHandler(ContextRequestedEvent, (_, args) => OfferLinkMenu(button, entry, args), RoutingStrategies.Tunnel);
                    return entry;
                }
            case "TextField":
                {
                    var label = Words("a2ui-label");
                    var box = new TextBox { Classes = { "a2ui-input" } };
                    var message = Caption("a2ui-message");
                    var entry = new Entry(type, new StackPanel { Classes = { "a2ui-field", "a2ui-leaf" }, Children = { label, box, message } }) { Label = label, Message = message, Focus = box };
                    box.TextChanged += (_, _) => Write(entry, "value", JsonValue.Create(box.Text ?? ""));
                    return entry;
                }
            case "CheckBox":
                {
                    var label = Words();
                    var check = new CheckBox { Classes = { "a2ui-check" }, Content = label };
                    var message = Caption("a2ui-message");
                    var entry = new Entry(type, new StackPanel { Classes = { "a2ui-leaf" }, Children = { check, message } }) { Label = label, Message = message, Focus = check };
                    check.IsCheckedChanged += (_, _) => Write(entry, "value", JsonValue.Create(check.IsChecked == true));
                    return entry;
                }
            case "ChoicePicker":
                {
                    var label = Words("a2ui-label");
                    var filter = new TextBox { Classes = { "a2ui-input" }, PlaceholderText = "Filter", IsVisible = false };
                    var options = new StackPanel { Classes = { "a2ui-options" } };
                    var message = Caption("a2ui-message");
                    var entry = new Entry(type, new StackPanel { Classes = { "a2ui-field", "a2ui-leaf" }, Children = { label, filter, options, message } })
                    { Label = label, Message = message, Items = options, State = new ChoiceState(filter) };
                    filter.TextChanged += (_, _) => FilterChoices(entry);
                    return entry;
                }
            case "Slider":
                {
                    var label = Words("a2ui-label");
                    var value = new TextBlock { Classes = { "a2ui-slider-value" }, HorizontalAlignment = HorizontalAlignment.Right };
                    var header = new DockPanel();
                    DockPanel.SetDock(value, Dock.Right);
                    header.Children.Add(value);
                    header.Children.Add(label);
                    var slider = new Slider { Classes = { "a2ui-slider" } };
                    var message = Caption("a2ui-message");
                    var entry = new Entry(type, new StackPanel { Classes = { "a2ui-field", "a2ui-leaf" }, Children = { header, slider, message } }) { Label = label, Message = message, Focus = slider, State = value };
                    slider.ValueChanged += (_, _) =>
                    {
                        value.Text = Shown(slider.Value);
                        Write(entry, "value", JsonValue.Create(Math.Round(slider.Value, 6)));
                    };
                    return entry;
                }
            case "DateTimeInput":
                {
                    var label = Words("a2ui-label");
                    var date = new CalendarDatePicker { Classes = { "a2ui-date" } };
                    var time = new TimePicker { Classes = { "a2ui-time" } };
                    var message = Caption("a2ui-message");
                    var pickers = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { date, time } };
                    var entry = new Entry(type, new StackPanel { Classes = { "a2ui-field", "a2ui-leaf" }, Children = { label, pickers, message } }) { Label = label, Message = message, Focus = date, State = (date, time) };
                    date.SelectedDateChanged += (_, _) => WriteDate(entry);
                    time.SelectedTimeChanged += (_, _) => WriteDate(entry);
                    return entry;
                }
            default:
                return new Entry(type, new TextBlock { Classes = { "a2ui-placeholder", "a2ui-leaf" }, Text = $"Unknown component {type}" });
        }
    }

    /// <summary>
    /// The words of an input: a label or an option. They wrap in a narrow pane, and a find bar can mark a match in them; they take no
    /// pointer input and no focus, so a click still reaches the control.
    /// </summary>
    private static SelectableTextBlock Words(string? style = null)
    {
        var block = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, IsHitTestVisible = false, Focusable = false };
        if (style is not null) block.Classes.Add(style);
        return block;
    }

    private string Text(A2uiNode node, string property) => session.Evaluator.String(node[property], node.Context);

    private static string Enum(A2uiNode node, string property, string fallback) => node[property] is JsonValue value && value.TryGetValue<string>(out var text) ? text : fallback;

    private static void Set(TextBlock block, string? text)
    {
        if (block.Text != text) block.Text = text;
        var visible = !string.IsNullOrEmpty(text);
        if (block.IsVisible != visible) block.IsVisible = visible;
    }

    private static void Classify(StyledElement element, string prefix, string value)
    {
        foreach (var stale in element.Classes.Where(name => name.StartsWith(prefix, StringComparison.Ordinal) && name != prefix + value).ToArray()) element.Classes.Remove(stale);
        if (!element.Classes.Contains(prefix + value)) element.Classes.Add(prefix + value);
    }

    private static string Shown(double value) => value.ToString(Math.Abs(value % 1) < 1e-9 ? "0" : "0.##", CultureInfo.InvariantCulture);

    /// <summary>The first failing check's message under an input, colored by severity; returns whether no error-severity check fails.</summary>
    private bool ShowChecks(Entry entry)
    {
        var results = A2uiTree.Checks(session, entry.Node);
        var failing = results.FirstOrDefault(result => result["valid"]?.GetValue<bool>() == false);
        if (entry.Message is { } message)
        {
            var severity = failing?["severity"]?.GetValue<string>() ?? "error";
            Set(message, failing?["message"]?.GetValue<string>() ?? (failing is null ? null : "This value is not valid."));
            Classify(message, "a2ui-severity-", severity);
        }
        return A2uiTree.IsValid(results);
    }

    private void Update(Entry entry, A2uiNode node)
    {
        switch (entry.Type)
        {
            case "Text":
                {
                    var text = Text(node, "text");
                    var host = (StackPanel)entry.Root;
                    // Selectable words take the press, so inside a clickable control they leave the pointer to it.
                    if (host.IsHitTestVisible != (clickable == 0)) host.IsHitTestVisible = clickable == 0;
                    if (entry.Text != text)
                    {
                        entry.Text = text;
                        entry.DefaultName = FillText(host, (List<(string Signature, Control Control)>)entry.State!, text);
                    }
                    var variant = Enum(node, "variant", "body");
                    foreach (var block in host.Children.OfType<SelectableTextBlock>()) Classify(block, "a2ui-text-", variant);
                    break;
                }
            case "Image":
                {
                    var description = Text(node, "description");
                    entry.DefaultName = description.Length > 0 ? description : "Image";
                    entry.Media!.Show(Text(node, "url"), Enum(node, "fit", "fill"), Enum(node, "variant", "mediumFeature"), "image", description, interactive: clickable == 0);
                    break;
                }
            case "Icon":
                {
                    var glyph = (A2uiGlyph)entry.Root;
                    var name = node["name"];
                    Geometry? geometry = null;
                    string? label = null;
                    if (name is JsonObject custom && custom.ContainsKey("svgPath")) geometry = A2uiIcons.Custom(session.Evaluator.String(custom["svgPath"], node.Context));
                    else
                    {
                        label = session.Evaluator.String(name, node.Context);
                        geometry = A2uiIcons.Get(label);
                    }
                    glyph.Geometry = geometry ?? A2uiIcons.Get("help");
                    entry.DefaultName = label;
                    break;
                }
            case "Video":
            case "AudioPlayer":
                {
                    var url = Text(node, "url");
                    var checkedUrl = A2uiUrls.Media(url);
                    entry.Text = checkedUrl?.Url;
                    var description = entry.Type == "AudioPlayer" ? Text(node, "description") : "";
                    var title = description.Length > 0 ? description : entry.Type == "Video" ? "Video" : "Audio";
                    Set(entry.Label!, title);
                    Set(entry.Message!, checkedUrl is null ? "This address is not allowed." : checkedUrl.Url);
                    if (entry.Focus is Button open)
                    {
                        open.IsEnabled = checkedUrl is not null;
                        AutomationProperties.SetName(open, "Open " + title.ToLowerInvariant());
                        ToolTip.SetTip(open, checkedUrl?.Url);
                    }
                    entry.DefaultName = title;
                    if (entry.Media is { } poster)
                    {
                        var posterUrl = Text(node, "posterUrl");
                        poster.Root.IsVisible = posterUrl.Length > 0;
                        if (posterUrl.Length > 0) poster.Show(posterUrl, "cover", "mediumFeature", "poster");
                    }
                    break;
                }
            case "Row":
            case "Column":
            case "List":
                {
                    var panel = (A2uiFlexPanel)entry.Items!;
                    var horizontal = entry.Type == "Row" || (entry.Type == "List" && Enum(node, "direction", "vertical") == "horizontal");
                    panel.Orientation = horizontal ? Orientation.Horizontal : Orientation.Vertical;
                    panel.Justify = Enum(node, "justify", "start");
                    panel.Align = Enum(node, "align", "stretch");
                    if (entry.Root is ScrollViewer viewer) viewer.HorizontalScrollBarVisibility = horizontal ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
                    SetChildren(panel, node.Children.Select(Render).ToArray());
                    break;
                }
            case "Card":
                Single((Border)entry.Root, node.Slots.TryGetValue("child", out var cardChild) ? Render(cardChild) : null);
                break;
            case "Tabs":
                UpdateTabs(entry, node);
                break;
            case "Modal":
                Single((Border)entry.Root, node.Slots.TryGetValue("trigger", out var trigger) ? RenderClickable(trigger) : null);
                break;
            case "Divider":
                Classify(entry.Root, "a2ui-divider-", Enum(node, "axis", "horizontal"));
                break;
            case "Button":
                {
                    var button = (Button)entry.Root;
                    Control? child = node.Slots.TryGetValue("child", out var buttonChild) ? RenderClickable(buttonChild) : null;
                    Single(button, child);
                    Classify(button, "a2ui-variant-", Enum(node, "variant", "default"));
                    var valid = ShowChecks(entry);
                    if (button.IsEnabled != valid) button.IsEnabled = valid;
                    entry.DefaultName = buttonChild is { State: A2uiNodeState.Ok, Type: "Text" } ? A2uiFormat.Stringify(A2uiTree.Resolve(session, buttonChild)["text"]) : null;
                    break;
                }
            case "TextField":
                {
                    var box = (TextBox)entry.Focus!;
                    var label = Text(node, "label");
                    Set(entry.Label!, label);
                    entry.DefaultName = label;
                    var placeholder = Text(node, "placeholder");
                    if (box.PlaceholderText != placeholder) box.PlaceholderText = placeholder;
                    var variant = Enum(node, "variant", "shortText");
                    box.AcceptsReturn = variant == "longText";
                    box.TextWrapping = variant == "longText" ? TextWrapping.Wrap : TextWrapping.NoWrap;
                    box.MinHeight = variant == "longText" ? 72 : 0;
                    box.PasswordChar = variant == "obscured" ? '•' : default;
                    var text = Text(node, "value");
                    if ((box.Text ?? "") != text) box.Text = text;
                    ShowChecks(entry);
                    break;
                }
            case "CheckBox":
                {
                    var check = (CheckBox)entry.Focus!;
                    var label = Text(node, "label");
                    entry.Label!.Text = label;
                    entry.DefaultName = label;
                    var value = session.Evaluator.Boolean(node["value"], node.Context);
                    if (check.IsChecked != value) check.IsChecked = value;
                    ShowChecks(entry);
                    break;
                }
            case "ChoicePicker":
                UpdateChoices(entry, node);
                ShowChecks(entry);
                break;
            case "Slider":
                {
                    var slider = (Slider)entry.Focus!;
                    var label = Text(node, "label");
                    Set(entry.Label!, label);
                    entry.DefaultName = label.Length > 0 ? label : "Slider";
                    var min = session.Evaluator.Number(node["min"], node.Context) ?? 0;
                    var max = Math.Max(min, session.Evaluator.Number(node["max"], node.Context) ?? 100);
                    if (slider.Minimum != min) slider.Minimum = min;
                    if (slider.Maximum != max) slider.Maximum = max;
                    var steps = session.Evaluator.Number(node["steps"], node.Context);
                    slider.IsSnapToTickEnabled = steps is > 0;
                    slider.TickFrequency = steps is > 0 ? (max - min) / steps.Value : 0;
                    var value = Math.Clamp(session.Evaluator.Number(node["value"], node.Context) ?? min, min, max);
                    if (slider.Value != value) slider.Value = value;
                    ((TextBlock)entry.State!).Text = Shown(value);
                    ShowChecks(entry);
                    break;
                }
            case "DateTimeInput":
                UpdateDate(entry, node);
                ShowChecks(entry);
                break;
        }
    }

    /// <summary>
    /// Shows a text as prose blocks and tables in the host. A part whose kind and text did not change keeps its control, so a
    /// selection in it survives a patch that touched another part. Returns the plain text for the accessible name.
    /// </summary>
    private string FillText(StackPanel host, List<(string Signature, Control Control)> shown, string text)
    {
        var parts = A2uiText.Parts(text);
        var plain = new List<string>();
        for (var index = 0; index < parts.Count; index++)
        {
            var part = parts[index];
            var signature = part switch
            {
                A2uiText.Table table => "t" + string.Join('\u001f', table.Header.Concat(table.Rows.SelectMany(row => row)).Append(string.Concat(table.Alignments.Select(a => (int)a)))),
                A2uiText.Prose prose => "p" + prose.Text,
                A2uiText.Code code => "c" + code.Language + '\u001f' + code.Text,
                _ => ""
            };
            if (index < shown.Count && shown[index].Signature == signature)
            {
                plain.Add(PlainOf(part, shown[index].Control));
                continue;
            }
            string tablePlain;
            var control = part switch
            {
                A2uiText.Table grid => TextTable(grid, out tablePlain),
                A2uiText.Code { Language: "mermaid" } diagram => TextDiagram(diagram, out tablePlain),
                A2uiText.Code code => TextCode(code, out tablePlain),
                _ => TextProse((A2uiText.Prose)part, out tablePlain)
            };
            plain.Add(tablePlain);
            if (index < shown.Count)
            {
                host.Children[index] = control;
                shown[index] = (signature, control);
            }
            else
            {
                host.Children.Add(control);
                shown.Add((signature, control));
            }
        }
        while (shown.Count > parts.Count)
        {
            host.Children.RemoveAt(shown.Count - 1);
            shown.RemoveAt(shown.Count - 1);
        }
        return string.Join('\n', plain).TrimEnd();
    }

    private static string PlainOf(A2uiText.Part part, Control control) => part switch
    {
        A2uiText.Table table => string.Join('\n', new[] { table.Header }.Concat(table.Rows).Select(row => string.Join(" | ", row))),
        A2uiText.Code code => code.Text,
        _ => ((SelectableTextBlock)control).Inlines?.Text ?? ""
    };

    private SelectableTextBlock TextProse(A2uiText.Prose prose, out string plain)
    {
        var block = new FilledTextBlock { Classes = { "a2ui-text" }, TextWrapping = TextWrapping.Wrap };
        WireTextLinks(block);
        plain = A2uiText.Fill(block, prose.Text);
        return block;
    }

    /// <summary>
    /// A fenced code block: the Markdown preview's code text (code font, its lines kept, no wrapping) in a framed box that scrolls
    /// sideways, so a narrow pane never reflows it. The text is selectable.
    /// </summary>
    /// <summary>
    /// A ```mermaid block: the diagram drawn locally (<see cref="MermaidBlock"/>: theme colors, zoom, pan, full screen, a narrow pane
    /// fits it to its width), or, when it does not render, why and its source as code. Its plain text is the source.
    /// </summary>
    private static Control TextDiagram(A2uiText.Code code, out string plain)
    {
        plain = code.Text;
        return new MermaidBlock(code.Text, text => TextCode(code with { Text = text }, out _)) { Margin = new Thickness(0, 4) };
    }

    private static Control TextCode(A2uiText.Code code, out string plain)
    {
        plain = code.Text;
        var text = MarkdownPreview.Code(code.Text);
        // a2ui-text: the code joins the selection the agent reads; the local code font and size win over the class style.
        text.Classes.Add("a2ui-text");
        text.Classes.Add("a2ui-code");
        var frame = new Border
        {
            Name = "A2uiCode",
            Classes = { "a2ui-code-block" },
            Background = Ui.Elevated,
            BorderBrush = Ui.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 8),
            Margin = new Thickness(0, 4),
            Child = new ScrollViewer
            {
                Content = text,
                HorizontalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
            }
        };
        AutomationProperties.SetName(frame, code.Language.Length > 0 ? code.Language + " code" : "Code");
        return frame;
    }

    private Control TextTable(A2uiText.Table table, out string plain)
    {
        var rows = new List<IReadOnlyList<Control>>();
        foreach (var cells in new[] { table.Header }.Concat(table.Rows).Select((row, line) => (row, header: line == 0)))
        {
            var controls = new List<Control>();
            for (var column = 0; column < cells.row.Count; column++)
            {
                var block = new FilledTextBlock { Classes = { "a2ui-text", "a2ui-table-cell" }, TextWrapping = TextWrapping.Wrap, TextAlignment = table.Alignments[column] };
                WireTextLinks(block);
                A2uiText.Fill(block, cells.row[column], cells.header ? FontWeight.SemiBold : null);
                controls.Add(block);
            }
            rows.Add(controls);
        }
        plain = PlainOf(table, null!);
        var view = MarkdownTables.Create(rows);
        view.Margin = new Thickness(0, 4);
        AutomationProperties.SetName(view, "Table");
        return view;
    }

    private void UpdateTabs(Entry entry, A2uiNode node)
    {
        var tabs = (TabControl)entry.Root;
        var titles = node["tabs"] as JsonArray ?? [];
        while (tabs.Items.Count > titles.Count) tabs.Items.RemoveAt(tabs.Items.Count - 1);
        for (var index = 0; index < titles.Count; index++)
        {
            if (index >= tabs.Items.Count) tabs.Items.Add(new TabItem { Header = new TextBlock(), Classes = { "a2ui-tab" } });
            var item = (TabItem)tabs.Items[index]!;
            var title = session.Evaluator.String(titles[index]?["title"], node.Context);
            var header = (TextBlock)item.Header!;
            if (header.Text != title) header.Text = title;
            AutomationProperties.SetName(item, title);
            // Only the selected tab's child is built; the others are made when chosen.
            if (index == Math.Max(0, tabs.SelectedIndex) && node.Slots.TryGetValue("tab" + index.ToString(CultureInfo.InvariantCulture), out var child))
                Single(item, Render(child));
            else if (item.Content is not null && index != tabs.SelectedIndex) item.Content = null;
        }
        if (tabs.SelectedIndex < 0 && tabs.Items.Count > 0) tabs.SelectedIndex = 0;
        if (entry.State is null)
        {
            entry.State = true;
            tabs.SelectionChanged += (_, _) =>
            {
                if (!entry.Updating) Refresh();
            };
        }
    }

    private sealed class ChoiceState(TextBox filter)
    {
        public TextBox Filter { get; } = filter;
        public string Signature { get; set; } = "";
        public List<(string Value, string Label, ToggleButton Control)> Options { get; } = [];
    }

    private void UpdateChoices(Entry entry, A2uiNode node)
    {
        var state = (ChoiceState)entry.State!;
        var label = Text(node, "label");
        Set(entry.Label!, label);
        entry.DefaultName = label;
        var exclusive = Enum(node, "variant", "mutuallyExclusive") == "mutuallyExclusive";
        var chips = Enum(node, "displayStyle", "checkbox") == "chips";
        state.Filter.IsVisible = node["filterable"] is JsonValue filterable && filterable.TryGetValue<bool>(out var on) && on;
        var options = (node["options"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(option => (Value: option["value"]?.GetValue<string>() ?? "", Label: session.Evaluator.String(option["label"], node.Context))).ToArray();
        var signature = $"{exclusive}|{chips}|{string.Join('\u0001', options.Select(option => option.Value + "\u0002" + option.Label))}";
        if (signature != state.Signature)
        {
            state.Signature = signature;
            state.Options.Clear();
            Panel panel = chips ? new WrapPanel { Classes = { "a2ui-chips" } } : new StackPanel { Classes = { "a2ui-options" } };
            var group = "a2ui-" + Guid.NewGuid().ToString("N");
            foreach (var (value, text) in options)
            {
                var words = Words();
                words.Text = text;
                ToggleButton control = chips ? new ToggleButton { Classes = { "a2ui-chip" }, Content = words }
                    : exclusive ? new RadioButton { GroupName = group, Content = words, Classes = { "a2ui-option" } }
                    : new CheckBox { Content = words, Classes = { "a2ui-option" } };
                AutomationProperties.SetName(control, text);
                control.IsCheckedChanged += (_, _) => Choose(entry, value, control.IsChecked == true, exclusive);
                state.Options.Add((value, text, control));
                panel.Children.Add(control);
            }
            var holder = (StackPanel)entry.Root;
            holder.Children[holder.Children.IndexOf(entry.Items!)] = panel;
            entry.Items = panel;
        }
        var selected = Selected(node);
        foreach (var (value, _, control) in state.Options)
        {
            var isOn = selected.Contains(value);
            if (control.IsChecked != isOn) control.IsChecked = isOn;
        }
        FilterChoices(entry);
    }

    private HashSet<string> Selected(A2uiNode node) =>
        session.Evaluator.ResolveSafe(node["value"], node.Context) is JsonArray values
            ? values.Select(value => A2uiFormat.Stringify(value)).ToHashSet(StringComparer.Ordinal)
            : [];

    private void Choose(Entry entry, string value, bool on, bool exclusive)
    {
        if (entry.Updating) return;
        var state = (ChoiceState)entry.State!;
        var selected = Selected(entry.Node);
        if (exclusive)
        {
            if (!on) return;
            selected = [value];
        }
        else if (on) selected.Add(value);
        else selected.Remove(value);
        var ordered = new JsonArray([.. state.Options.Where(option => selected.Contains(option.Value)).Select(option => (JsonNode?)JsonValue.Create(option.Value))]);
        Write(entry, "value", ordered);
    }

    private static void FilterChoices(Entry entry)
    {
        if (entry.State is not ChoiceState state) return;
        var filter = state.Filter.IsVisible ? state.Filter.Text ?? "" : "";
        foreach (var (_, label, control) in state.Options)
        {
            var visible = filter.Length == 0 || label.Contains(filter, StringComparison.CurrentCultureIgnoreCase);
            if (control.IsVisible != visible) control.IsVisible = visible;
        }
    }

    private void UpdateDate(Entry entry, A2uiNode node)
    {
        var (date, time) = ((CalendarDatePicker, TimePicker))entry.State!;
        var label = Text(node, "label");
        Set(entry.Label!, label);
        entry.DefaultName = label.Length > 0 ? label : "Date and time";
        var enableDate = node["enableDate"] is JsonValue d && d.TryGetValue<bool>(out var dateOn) && dateOn;
        var enableTime = node["enableTime"] is JsonValue t && t.TryGetValue<bool>(out var timeOn) && timeOn;
        if (!enableDate && !enableTime) enableDate = enableTime = true;
        date.IsVisible = enableDate;
        time.IsVisible = enableTime;
        AutomationProperties.SetName(date, (label.Length > 0 ? label + ", " : "") + "date");
        AutomationProperties.SetName(time, (label.Length > 0 ? label + ", " : "") + "time");
        var raw = Text(node, "value");
        DateTime? day = null;
        TimeSpan? clock = null;
        if (raw.Length > 0)
        {
            if (TimeSpan.TryParseExact(raw, ["hh\\:mm", "hh\\:mm\\:ss"], CultureInfo.InvariantCulture, out var onlyTime)) clock = onlyTime;
            else if (A2uiFormat.ParseDate(JsonValue.Create(raw)) is { } parsed)
            {
                var local = parsed.DateTime;
                day = local.Date;
                clock = local.TimeOfDay;
            }
        }
        if (date.SelectedDate != day) date.SelectedDate = day;
        if (time.SelectedTime != clock) time.SelectedTime = clock;
        date.DisplayDateStart = A2uiFormat.ParseDate(JsonValue.Create(Text(node, "min")))?.DateTime.Date;
        date.DisplayDateEnd = A2uiFormat.ParseDate(JsonValue.Create(Text(node, "max")))?.DateTime.Date;
        entry.Text = (enableDate ? "d" : "") + (enableTime ? "t" : "");
    }

    /// <summary>Writes the pickers back as ISO 8601: a date (yyyy-MM-dd), a time (HH:mm) or both (yyyy-MM-ddTHH:mm:ss).</summary>
    private void WriteDate(Entry entry)
    {
        if (entry.Updating) return;
        var (date, time) = ((CalendarDatePicker, TimePicker))entry.State!;
        string? value = entry.Text switch
        {
            "d" => date.SelectedDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "t" => time.SelectedTime is { } only ? new DateTime(1, 1, 1).Add(only).ToString("HH:mm", CultureInfo.InvariantCulture) : null,
            _ => date.SelectedDate is { } day ? day.Date.Add(time.SelectedTime ?? TimeSpan.Zero).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) : null
        };
        if (value is not null) Write(entry, "value", JsonValue.Create(value));
    }
}