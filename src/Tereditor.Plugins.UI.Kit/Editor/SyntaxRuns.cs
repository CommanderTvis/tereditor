using System.Text;

namespace Tereditor.Plugins.UI.Kit.Editor;

/// <summary>One run of highlighted text: a start and length in UTF-16 units and the theme's syntax role (a key of <see cref="ThemeManifest.Syntax"/>).</summary>
public readonly record struct SyntaxRun(int Start, int Length, string Role);

/// <summary>
/// The editor's TextMate highlighting for a piece of text outside an editor (a code block in a chat row). Blocking and CPU bound: call it off
/// the UI thread. Colors are left to the caller, so a theme change needs no new pass.
/// </summary>
public static class SyntaxRuns
{
    /// <summary>The runs of <paramref name="text"/> as the language of <paramref name="path"/> (only its extension counts, as in "x.js"); empty for an unknown language.</summary>
    public static IReadOnlyList<SyntaxRun> Of(string text, string path, CancellationToken token = default)
    {
        if (text.Length == 0 || text.Length > TextMateHighlighter.MaximumCharacters) return [];
        var styles = new TextMateHighlighter().Highlight(text, path, null, token);
        var runs = new List<SyntaxRun>();
        var bytes = 0;
        var runStart = 0;
        var runRole = 0;
        for (var index = 0; index < text.Length; index++)
        {
            var role = bytes < styles.Length ? styles[bytes] % TextMateHighlighter.Roles.Length : 0;
            if (role != runRole)
            {
                if (runRole != 0) runs.Add(new(runStart, index - runStart, TextMateHighlighter.ThemeKey(runRole)));
                runStart = index;
                runRole = role;
            }
            var surrogate = char.IsHighSurrogate(text[index]) && index + 1 < text.Length;
            bytes += Encoding.UTF8.GetByteCount(text.AsSpan(index, surrogate ? 2 : 1));
            if (surrogate) index++;
        }
        if (runRole != 0) runs.Add(new(runStart, text.Length - runStart, TextMateHighlighter.ThemeKey(runRole)));
        return runs;
    }
}