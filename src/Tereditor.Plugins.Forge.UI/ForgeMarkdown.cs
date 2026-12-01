using Avalonia.Controls;
using Avalonia.Controls.Primitives;

using Tereditor.Plugins.UI.Kit;
using Tereditor.Plugins.UI.Kit.Markdown;

namespace Tereditor.Plugins.Forge.UI;

/// <summary>What a rendered body needs from its tab: the repository (for #N references) and a way to open a link in the app.</summary>
internal sealed class ForgeLinker(ForgeSite site, Func<string> repo, Func<string, bool> open)
{
    public ForgeSite Site => site;
    public string Repo => repo();
    public bool Open(string url) => open(url);
}

/// <summary>
/// Renders a forge's Markdown (issue bodies, comments, release notes) with the Markdown preview the rest of the app uses. Links to this
/// repository open as tabs; other http and https links open in the system browser, as the preview does. Images are fetched by the preview off the
/// UI thread (http and https only, 8 MB at most, no credentials sent) and show their alt text when they cannot load.
/// </summary>
public static partial class ForgeMarkdown
{
    internal static Control Render(string text, ForgeLinker? linker = null)
    {
        var shown = linker is null ? text : Rewrite(text, linker.Repo, linker.Site.Forge.IssueUrl);
        var preview = new MarkdownPreview(shown, "forge.md", new MarkdownContext((_, _) => ValueTask.FromResult<byte[]?>(null), _ => null, (_, _) => { }, Ui.FontSize, 100, true)
        {
            OpenLink = url => linker?.Open(url) ?? false
        });
        // The tab scrolls; the preview must not take the wheel.
        preview.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        return preview;
    }

    /// <summary>Turns bare #N references into links to this repository's issues (the forge's <see cref="ForgeDefinition.IssueUrl"/>), outside code.</summary>
    public static string Rewrite(string text, string repo, Func<string, int, string> issueUrl)
    {
        if (repo.Length == 0) return text;
        var fenced = false;
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal)) { fenced = !fenced; continue; }
            if (fenced) continue;
            var spans = lines[i].Split('`');
            for (var j = 0; j < spans.Length; j += 2)
                spans[j] = Reference().Replace(spans[j], m => int.TryParse(m.Groups[1].Value, out var n) && issueUrl(repo, n) is { Length: > 0 } url ? $"[#{m.Groups[1].Value}]({url})" : m.Value);
            lines[i] = string.Join('`', spans);
        }
        return string.Join('\n', lines);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"(?<![\w&/#\[(])#(\d+)\b(?!\])")]
    private static partial System.Text.RegularExpressions.Regex Reference();
}