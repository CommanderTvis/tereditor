using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;

namespace Tereditor.Scintilla;

/// <summary>A point in the document as zero-based line and UTF-16 column.</summary>
public readonly record struct ScintillaPoint(int Line, int Column);

public sealed partial class ScintillaEditor
{
    private readonly DispatcherTimer languageHoverTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private Point languageHoverPoint;
    private CancellationTokenSource? languageHover;
    private bool languageHoverShown;

    /// <summary>
    /// Raised after a click with the platform command modifier (Command on macOS, Ctrl elsewhere) placed the caret,
    /// for go to declaration. Without a handler such a click selects as usual.
    /// </summary>
    public event EventHandler? CommandClicked;

    /// <summary>
    /// Asked off the pointer's rest over text for what to show there, such as a language server's hover; null shows
    /// nothing. Called on the UI thread; the token is canceled as soon as the pointer moves on.
    /// </summary>
    public Func<ScintillaPoint, CancellationToken, Task<string?>>? HoverText { get; set; }

    /// <summary>The document point under <paramref name="point"/> in this control, or null off the text.</summary>
    public ScintillaPoint? PointAt(Point point)
    {
        var position = document.Send(ScintillaMessage.PositionFromPointClose, (nint)Math.Round(point.X), (nint)Math.Round(point.Y + SubLine));
        if (position < 0) return null;
        var line = document.Send(ScintillaMessage.LineFromPosition, position);
        return new(checked((int)line), document.Text(document.Send(ScintillaMessage.PositionFromLine, line), position).Length);
    }

    private bool CommandClick(PointerPressedEventArgs e)
    {
        if (CommandClicked is null || e.Pointer.Type == PointerType.Touch || !e.KeyModifiers.HasFlag(PlatformCommand.Modifier)) return false;
        var point = e.GetPosition(this);
        Focus();
        document.Mouse(0, point.X, point.Y + SubLine, (uint)e.Timestamp, 0);
        document.Mouse(2, point.X, point.Y + SubLine, (uint)e.Timestamp, 0);
        InvalidateVisual(); inputClient.Notify(); e.Handled = true;
        CommandClicked?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void HideLanguageHover()
    {
        languageHoverTimer.Stop();
        languageHover?.Cancel(); languageHover?.Dispose(); languageHover = null;
        if (!languageHoverShown) return;
        languageHoverShown = false;
        ToolTip.SetIsOpen(this, false);
        ToolTip.SetTip(this, null);
    }

    // The diagnostic under the pointer wins; otherwise the pointer resting over text asks HoverText.
    private void RestLanguageHover(Point point)
    {
        if (HoverText is null || diagnosticHoverMessage.Length > 0) { HideLanguageHover(); return; }
        if (languageHoverShown && Math.Abs(point.X - languageHoverPoint.X) < 4 && Math.Abs(point.Y - languageHoverPoint.Y) < 4) return;
        HideLanguageHover();
        languageHoverPoint = point;
        languageHoverTimer.Start();
    }

    private async void ShowLanguageHover(object? sender, EventArgs e)
    {
        languageHoverTimer.Stop();
        if (disposed || !IsEffectivelyVisible || HoverText is not { } ask || diagnosticHoverMessage.Length > 0 || PointAt(languageHoverPoint) is not { } at) return;
        var cancellation = languageHover = new CancellationTokenSource();
        string? text;
        try { text = await ask(at, cancellation.Token); }
        catch (OperationCanceledException) { return; }
        catch (Exception) { return; }
        if (disposed || cancellation.IsCancellationRequested || !ReferenceEquals(languageHover, cancellation) || string.IsNullOrWhiteSpace(text) || diagnosticHoverMessage.Length > 0) return;
        ToolTip.SetTip(this, new TextBlock { Name = "LanguageHover", Text = text.Trim(), TextWrapping = TextWrapping.Wrap, MaxWidth = 560 });
        ToolTip.SetPlacement(this, PlacementMode.Pointer);
        languageHoverShown = true;
        ToolTip.SetIsOpen(this, true);
    }
}