using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.Plugins.UI.Kit.Markdown;

namespace Tereditor.Plugins.Blueprint.UI;

internal sealed partial class BlueprintPane : UserControl
{
    private readonly IPluginUIContext context;
    private readonly BlueprintStore store;
    private readonly BlueprintOpener opener;
    private readonly BlueprintDelivery delivery;
    private readonly string workspace;
    private readonly StackPanel document;
    private readonly Dictionary<string, (BlueprintBlock Block, Control Control)> blocks = [];
    private readonly Dictionary<string, MarkdownPreview> previews = [];
    private readonly BlueprintLive live;
    private string? dismissed;
    private IDisposable? terminals;
    private BlueprintState? state;

    public BlueprintPane(IPluginUIContext context, BlueprintStore store, BlueprintOpener opener, BlueprintDelivery delivery, string workspace, Action openAgent)
    {
        AvaloniaXamlLoader.Load(this);
        this.context = context; this.store = store; this.opener = opener; this.delivery = delivery; this.workspace = workspace;
        Name = "Blueprint";
        document = this.FindControl<StackPanel>("Document")!;
        live = new(context, workspace, this, (message, action) => Deliver(message, action));
        this.FindControl<Border>("Header")!.BorderBrush = Ui.BorderBrush;
        this.FindControl<Border>("Edits")!.Background = Ui.InfoWash;
        this.FindControl<Border>("Changes")!.Background = Ui.WarningWash;
        this.FindControl<Border>("TreeProblem")!.Background = Ui.WarningWash;
        this.FindControl<Button>("CopyConflicts")!.Click += (_, _) => context.CopyText(this.FindControl<SelectableTextBlock>("ConflictText")!.Text ?? "");
        this.FindControl<Button>("Raw")!.Click += async (_, _) => await context.Editors.OpenAsync(workspace, BlueprintContract.File, new() { Raw = true });
        this.FindControl<Button>("StartAgent")!.Click += (_, _) => openAgent();
        this.FindControl<Border>("Delivery")!.Background = Ui.InfoWash;
        this.FindControl<Button>("Confirm")!.Click += (_, _) => Run(() => context.RequestAsync(BlueprintContract.ConfirmEdits, new(workspace)));
        this.FindControl<Button>("Discard")!.Click += (_, _) => Run(() => context.RequestAsync(BlueprintContract.DiscardEdits, new(workspace)));
        this.FindControl<Button>("Dismiss")!.Click += (_, _) => { dismissed = Signature(); RenderChanges(); };
        this.FindControl<Button>("OutlineToggle")!.Click += (_, _) =>
        {
            var outline = this.FindControl<ScrollViewer>("Outline")!;
            outline.IsVisible = !outline.IsVisible;
        };
        // The shared find bar floats over the document. Mod+F reaches it from anywhere in the pane, a text field included.
        var find = new FindBar(() => document) { ZIndex = 1 };
        Grid.SetColumn(find, 1);
        this.FindControl<Grid>("Body")!.Children.Add(find);
        find.Attach(this);
        SizeChanged += (_, e) => Fit(e.NewSize);
        AttachedToVisualTree += (_, _) =>
        {
            store.Changed += Changed; delivery.Changed += Delivered;
            terminals = context.WatchHost(host => host.Terminals, (_, _) => RenderAgent());
            store.Follow(workspace); Render();
        };
        DetachedFromVisualTree += (_, _) => { store.Changed -= Changed; delivery.Changed -= Delivered; terminals?.Dispose(); live.Flush(); };
        Render();
    }

    private static TextBlock Wrapped(TextBlock block)
    {
        block.TextWrapping = Avalonia.Media.TextWrapping.Wrap; block.TextTrimming = Avalonia.Media.TextTrimming.None;
        return block;
    }

    /// <summary>Padding shrinks with the pane and the outline never takes more than a third of it.</summary>
    private void Fit(Avalonia.Size size)
    {
        var width = size.Width;
        // A long idea scrolls in its own box: it takes at most a third of the pane's height, never the whole pane.
        this.FindControl<ScrollViewer>("BriefScroll")!.MaxHeight = Math.Max(48, Math.Min(160, size.Height / 3));
        var gap = width < 320 ? 8 : 16;
        foreach (var name in new[] { "Header", "Delivery", "Edits", "Changes" }) this.FindControl<Border>(name)!.Padding = new Avalonia.Thickness(gap, 8);
        this.FindControl<StackPanel>("Page")!.Margin = new Avalonia.Thickness(gap, 12);
        this.FindControl<ScrollViewer>("Outline")!.Width = Math.Min(180, Math.Max(80, width / 3));
    }

    private void Run(Func<ValueTask<BlueprintAck>> operation) => live.Enqueue(async () =>
    {
        var taken = await operation();
        Dispatcher.UIThread.Post(() => Deliver(taken, action: false));
    });

    /// <summary>Hands what the host answered to the author's agent. A button nobody is there for says so; a change is in the file anyway.</summary>
    private void Deliver(BlueprintAck taken, bool action)
    {
        if (taken.Message is { } message && store.Get(workspace)?.Author is BlueprintTerminalAuthor author && delivery.Open(workspace, author)) delivery.Add(workspace, author.TabKey, message);
        else if (action) context.Notify(PluginNotificationKind.Info, "No agent took this", $"Choose {StartLabel} in the Blueprint pane, then press the button again.");
    }

    private string StartLabel => "Start " + BlueprintOpener.AgentName(opener.Agent(state));
    private void Delivered(string id) { if (id == workspace) RenderAgent(); }

    private void RenderAgent()
    {
        var start = this.FindControl<Button>("StartAgent")!;
        start.IsVisible = state is { Phase: BlueprintPhase.Ready } && !delivery.Open(workspace, state.Author);
        start.Content = StartLabel;
        var note = delivery.Note(workspace);
        this.FindControl<TextBlock>("DeliveryNote")!.Text = note;
        this.FindControl<Border>("Delivery")!.IsVisible = note is not null;
    }

    private void Changed(string id) { if (id == workspace) Render(); }
    private string Signature() => PluginJson.Serialize(state?.Changes);

    private MarkdownPreview Preview(string text, string blockId)
    {
        var settings = context.Host().AppSettings;
        var preview = new MarkdownPreview(text, BlueprintContract.File, new(
            async (path, ct) => await context.ReadFileAsync(workspace, path, ct),
            (path, anchor) => _ = context.Editors.OpenAsync(workspace, path), 14,
            settings.MarkdownLineWidth, settings.MarkdownLineWidthBounded)
        { DocumentIsWorkspaceFile = true, WebImagesOnClick = true })
        { Margin = new Avalonia.Thickness(-24, -16), VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        preview.SelectionChanged += selection => ReportSelection(blockId, selection);
        previews[blockId] = preview;
        return preview;
    }

    /// <summary>Tells the agents what the user selected, on the lines the passage or the component's comment takes in the file.</summary>
    private void ReportSelection(string blockId, string selection)
    {
        if (state?.Lines.GetValueOrDefault(blockId) is not { } span) return;
        var lines = selection.Split('\n');
        context.Editors.ReportSelection(new("blueprint:" + workspace, workspace, BlueprintContract.File, EditorKind.File, false),
            selection.Length == 0 ? null : new(span.StartLine, 1, span.EndLine, lines[^1].Length + 1, selection));
    }

    private void Render()
    {
        state = store.Get(workspace);
        var brief = this.FindControl<TextBlock>("Brief")!;
        brief.Text = state?.Brief ?? "Blueprint"; brief.Foreground = Ui.TextBrush;
        var awaiting = state?.Phase == BlueprintPhase.Awaiting;
        this.FindControl<TextBlock>("Phase")!.IsVisible = awaiting;
        this.FindControl<Button>("OutlineToggle")!.IsVisible = state is { Phase: BlueprintPhase.Ready };
        this.FindControl<Border>("Edits")!.IsVisible = state?.PendingEdits.Count > 0;
        RenderAgent();
        RenderEdits();
        RenderChanges();
        var broken = state is { Phase: BlueprintPhase.Ready, Doc.Problem: not null };
        this.FindControl<Border>("TreeProblem")!.IsVisible = broken;
        this.FindControl<SelectableTextBlock>("TreeProblemText")!.Text = broken ? $"The components do not show. {state!.Doc.Problem}" : "";
        if (state is null || awaiting)
        {
            document.Children.Clear(); blocks.Clear(); previews.Clear();
            var message = !store.Loaded(workspace) ? "Loading…" : state is null
                ? "This workspace has no blueprint. Choose Draft a blueprint to start one."
                : "The plan shows up here as soon as the agent writes it. You can change all of it.";
            document.Children.Add(Wrapped(Ui.Text(message, Ui.Muted)));
            if (awaiting && state?.AgentId == BlueprintAgentId.Claude && state.Author is BlueprintTerminalAuthor)
                document.Children.Add(Wrapped(Ui.Text("Claude Code may ask you to trust this folder on its first run. Answer in the terminal.", Ui.Muted)));
            return;
        }
        var controls = new List<Control>();
        // The components read the new values before their places are filled.
        live.Update(state.Doc.Surface);
        foreach (var block in state.Doc.Blocks)
        {
            switch (block, blocks.GetValueOrDefault(block.Id).Control)
            {
                case (BlueprintProse prose, BlueprintEditable editable):
                    if (blocks[block.Id].Block != block) editable.Update(prose.Text);
                    break;
                case (BlueprintProse prose, _):
                    blocks[block.Id] = (block, new BlueprintEditable(prose.Text, "BlueprintProse",
                        (before, after) => Run(() => context.RequestAsync(BlueprintContract.Edit, new(workspace, block.Id, before, after))), text => Preview(text, block.Id)));
                    break;
                case (BlueprintReference reference, var existing):
                    if (existing is not BlueprintComponent component)
                    {
                        existing = component = new BlueprintComponent(live, reference);
                        component.Selected += text => ReportSelection(block.Id, text);
                    }
                    // A problem of the whole tree stands once at the top.
                    component.Update(reference.Problem == state.Doc.Problem && reference.Problem is not null ? reference with { Problem = "" } : reference, IsChanged(reference.ComponentId));
                    blocks[block.Id] = (block, component);
                    break;
                default:
                    throw new InvalidOperationException("Unknown Blueprint block.");
            }
            blocks[block.Id] = (block, blocks[block.Id].Control);
            controls.Add(blocks[block.Id].Control);
        }
        foreach (var id in blocks.Keys.Except(state.Doc.Blocks.Select(block => block.Id)).ToArray()) { blocks.Remove(id); previews.Remove(id); }
        foreach (var old in document.Children.Except(controls).ToArray()) document.Children.Remove(old);
        for (var index = 0; index < controls.Count; index++)
        {
            if (index < document.Children.Count && document.Children[index] == controls[index]) continue;
            document.Children.Remove(controls[index]); document.Children.Insert(index, controls[index]);
        }
        var headings = this.FindControl<StackPanel>("HeadingList")!;
        headings.Children.Clear();
        foreach (var block in state.Doc.Blocks.OfType<BlueprintProse>())
            if (previews.TryGetValue(block.Id, out var preview))
                foreach (var heading in preview.Headings)
                {
                    var button = Ui.Button(heading.Text, () => preview.ScrollToAnchor(heading.Id));
                    button.Margin = new Avalonia.Thickness((heading.Level - 1) * 8, 0, 0, 0);
                    headings.Children.Add(button);
                }
    }

    private void RenderEdits()
    {
        var waiting = state?.PendingEdits.Count(edit => !edit.Conflict) ?? 0;
        var conflicts = state?.PendingEdits.Where(edit => edit.Conflict).ToArray() ?? [];
        var count = this.FindControl<TextBlock>("EditCount")!;
        count.IsVisible = this.FindControl<Button>("Confirm")!.IsVisible = waiting > 0;
        count.Text = $"{waiting} {(waiting == 1 ? "edit" : "edits")} not in the file yet.";
        var note = this.FindControl<TextBlock>("ConflictNote")!;
        note.IsVisible = this.FindControl<ScrollViewer>("ConflictScroll")!.IsVisible = this.FindControl<Button>("CopyConflicts")!.IsVisible = conflicts.Length > 0;
        note.Text = conflicts.Length == 1 ? "The file changed the passage you were editing. Your text is not in the file. Copy it if you need it, then choose Revert."
            : $"The file changed {conflicts.Length} passages you were editing. Your text is not in the file. Copy it if you need it, then choose Revert.";
        this.FindControl<SelectableTextBlock>("ConflictText")!.Text = string.Join("\n\n", conflicts.Select(edit => edit.After));
    }

    private bool IsChanged(string component) => state?.Changes.Any(change => ComponentOf(change) == component) == true;
    private static string? ComponentOf(BlueprintChange change) => change switch
    {
        BlueprintComponentAdded added => added.ComponentId,
        BlueprintComponentRemoved removed => removed.ComponentId,
        BlueprintValueChanged value => value.ComponentId,
        BlueprintComponentChanged changed => changed.ComponentId,
        _ => null
    };

    private void RenderChanges()
    {
        this.FindControl<Border>("Changes")!.IsVisible = state?.Changes.Count > 0 && dismissed != Signature();
        var count = state?.Changes.Count ?? 0;
        this.FindControl<TextBlock>("ChangeCount")!.Text = $"{count} {(count == 1 ? "thing" : "things")} moved in the agent's last rewrite.";
        var list = this.FindControl<WrapPanel>("ChangeList")!;
        list.Children.Clear();
        foreach (var change in state?.Changes ?? [])
        {
            var text = change switch
            {
                BlueprintComponentAdded added => added.Title + " · new",
                BlueprintComponentRemoved removed => removed.Title + " · dropped",
                BlueprintValueChanged value => $"{value.Title} · {value.From} → {value.To}{(value.YouSet ? " · you had set this" : "")}",
                BlueprintComponentChanged changed => changed.Title + " · changed",
                BlueprintProseChanged prose => $"{prose.Count} {(prose.Count == 1 ? "passage" : "passages")} rewritten",
                _ => ""
            };
            Control item;
            if (change is BlueprintProseChanged or BlueprintComponentRemoved) item = Wrapped(Ui.Text(text, Ui.Muted, 12));
            else
            {
                var button = Ui.Button(text, () => { if (ComponentOf(change) is { } id && blocks.GetValueOrDefault("ref-" + id).Control is { } control) control.BringIntoView(); });
                // A value can be long; it wraps like the rest of the pane.
                if (button.Content is TextBlock words) words.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
                item = button;
            }
            item.Margin = new Avalonia.Thickness(0, 0, 8, 4);
            item.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
            list.Children.Add(item);
        }
    }
}