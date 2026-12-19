using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;

namespace Tereditor.Plugins.Runner;

/// <summary>
/// A drag the plugin starts (<c>DragDrop.DoDragDropAsync</c>): its text, or its files as local paths one per line, goes to
/// the client of the surface the press was on, which carries it on as a drag in the app. Only text and paths cross, and
/// always as a copy; the plugin hears a copy at once, since the app's drop happens in another process.
/// </summary>
internal sealed class RemoteDragSource : IPlatformDragSource
{
    /// <summary>Sends a drag out of a top-level on; set by the surface renderer, false when no surface holds it.</summary>
    public static Func<TopLevel, string, bool>? Started { get; set; }

    public async Task<DragDropEffects> DoDragDropAsync(PointerPressedEventArgs triggerEvent, IDataTransfer dataTransfer, DragDropEffects allowedEffects)
    {
        if ((allowedEffects & DragDropEffects.Copy) == 0 || triggerEvent.Source is not Avalonia.Visual source || TopLevel.GetTopLevel(source) is not { } top) return DragDropEffects.None;
        var text = dataTransfer.TryGetText();
        if (text is null && dataTransfer.TryGetFiles() is { } files)
            text = string.Join('\n', files.Select(file => file.TryGetLocalPath()).OfType<string>());
        if (text is not { Length: > 0 and <= RemoteClipboard.MostText } || Started?.Invoke(top, text) != true) return DragDropEffects.None;
        await Task.Yield();
        return DragDropEffects.Copy;
    }
}