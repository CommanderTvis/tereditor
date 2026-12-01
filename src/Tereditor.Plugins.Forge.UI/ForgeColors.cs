using Avalonia.Media;

namespace Tereditor.Plugins.Forge.UI;

/// <summary>The state colors every Forge screen uses: open, done (merged or completed), closed and neutral (draft).</summary>
public static class ForgeColors
{
    public static readonly IBrush Open = new SolidColorBrush(Color.Parse("#238636"));
    public static readonly IBrush Done = new SolidColorBrush(Color.Parse("#8957e5"));
    public static readonly IBrush Closed = new SolidColorBrush(Color.Parse("#da3633"));
    public static readonly IBrush Neutral = new SolidColorBrush(Color.Parse("#6e7681"));
}