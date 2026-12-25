namespace Tereditor.Plugins.UI.Kit.Markdown;

/// <summary>
/// What a rendered Markdown document reaches outside the kit for: workspace images,
/// navigation, and the reading measure.
/// </summary>
/// <param name="ReadImage">Reads a workspace-relative image; null when the file is not an image.</param>
/// <param name="Navigate">Opens a workspace-relative path at an optional anchor.</param>
/// <param name="FontSize">The body font size.</param>
/// <param name="LineWidth">The reading measure in symbols.</param>
/// <param name="LineWidthBounded">Whether the column is capped at <paramref name="LineWidth"/>.</param>
public sealed record MarkdownContext(
    Func<string, CancellationToken, ValueTask<byte[]?>> ReadImage,
    Action<string, string?> Navigate,
    double FontSize,
    int LineWidth,
    bool LineWidthBounded)
{
    /// <summary>
    /// Offered every link before the preview follows it itself; return true when the owner handled it (for example by opening an
    /// in-app tab). Only http and https links are ever opened by the preview when this returns false.
    /// </summary>
    public Func<string, bool>? OpenLink { get; init; }

    /// <summary>
    /// Whether the document's path names a workspace file, so "Copy link" on an anchor link copies that path with the anchor.
    /// Hosts that pass a placeholder path (a GitHub body, a chat request) leave it false and copy the anchor as written.
    /// </summary>
    public bool DocumentIsWorkspaceFile { get; init; }

    /// <summary>
    /// Whether an image from the web shows a button with its address first and loads only after a click, for documents an agent
    /// writes. Images in the workspace always load.
    /// </summary>
    public bool WebImagesOnClick { get; init; }

    /// <summary>The source editor's wrapping width in logical pixels.</summary>
    public double SourceWrapWidth { get; init; } = LineWidths.File(LineWidths.FileDefault, true);
}