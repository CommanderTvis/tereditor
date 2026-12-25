using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

using Tereditor.A2ui.Avalonia;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Blueprint.UI;

/// <summary>One live component in the text: the A2UI view of a reference, or why it does not show.</summary>
internal sealed partial class BlueprintComponent : UserControl
{
    private readonly BlueprintLive live;
    private readonly Border frame;
    private readonly ContentControl content;
    private readonly SelectableTextBlock problem;
    private string selected = "";
    private A2uiSurfaceView? view;

    /// <summary>Raised with the text the user selected in the component; empty when cleared.</summary>
    public event Action<string>? Selected;

    public BlueprintComponent(BlueprintLive live, BlueprintReference reference)
    {
        AvaloniaXamlLoader.Load(this);
        this.live = live;
        Name = "BlueprintComponent"; Tag = reference.ComponentId;
        frame = this.FindControl<Border>("Frame")!;
        content = this.FindControl<ContentControl>("Live")!;
        problem = this.FindControl<SelectableTextBlock>("Problem")!;
        frame.Background = Ui.Elevated;
        problem.Foreground = Ui.Muted;
        // Leaving a field sends what was typed in it.
        AddHandler(LostFocusEvent, (_, _) => live.Flush(), RoutingStrategies.Bubble, handledEventsToo: true);
        // A selection ends with a pointer release or a key (Select All); read it once the text block has handled either.
        AddHandler(PointerReleasedEvent, (_, _) => Dispatcher.UIThread.Post(ReportSelection), RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(KeyUpEvent, (_, _) => Dispatcher.UIThread.Post(ReportSelection), RoutingStrategies.Bubble, handledEventsToo: true);
        SizeChanged += (_, e) => frame.Padding = new Avalonia.Thickness(e.NewSize.Width < 320 ? 8 : 12, 8);
        Update(reference, false);
    }

    public void Update(BlueprintReference reference, bool changed)
    {
        frame.BorderBrush = changed ? Ui.Warning : Ui.BorderBrush;
        var why = reference.Problem ?? (live.SurfaceId is null ? "The YAML block has no components." : null);
        problem.IsVisible = why is not null;
        problem.Text = why is null ? "" : $"{(reference.ComponentId.Length > 0 ? $"“{reference.ComponentId}”" : "This component")} does not show. {why}".TrimEnd();
        // The session patches the view, so it is made once per surface and keeps focus, caret and scroll.
        if (why is not null) view = null;
        else if (view?.SurfaceId != live.SurfaceId) view = new A2uiSurfaceView(live.Session, live.SurfaceId!, live, scrolls: false, rootId: reference.ComponentId);
        if (!ReferenceEquals(content.Content, view)) content.Content = view;
    }

    private void ReportSelection()
    {
        var text = view?.ReadSelection().Text ?? "";
        if (text == selected) return;
        selected = text;
        Selected?.Invoke(text);
    }
}