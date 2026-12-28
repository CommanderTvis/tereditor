using System.Text;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.Agent.Host.Skills;

/// <summary>What the front matter of a <c>SKILL.md</c> says; an empty value is one it does not have.</summary>
internal sealed record SkillHeader(string Name, string Description, bool Internal);

/// <summary>Reads the text of skill files.</summary>
internal static partial class SkillText
{
    /// <summary>
    /// Reads <c>name</c>, <c>description</c> and <c>metadata.internal</c>. It knows the YAML such files use: plain, quoted and block text, and text that
    /// goes on in indented lines. Anything else reads as missing, and the skill is then listed with that problem.
    /// </summary>
    public static SkillHeader Header(string text)
    {
        var lines = text.TrimStart('\uFEFF').ReplaceLineEndings("\n").Split('\n');
        if (lines[0].TrimEnd() != "---") return new("", "", false);
        var end = Array.FindIndex(lines, 1, line => line.TrimEnd() is "---" or "...");
        if (end < 0) return new("", "", false);
        var (name, description, hidden) = ("", "", false);
        for (var at = 1; at < end;)
        {
            if (Key().Match(lines[at]) is not { Success: true } match) { at++; continue; }
            var next = at + 1;
            while (next < end && (lines[next].Length == 0 || lines[next][0] is ' ' or '\t')) next++;
            var (key, value, more) = (match.Groups[1].Value, match.Groups[2].Value.Trim(), lines[(at + 1)..next]);
            if (key == "name") name = Scalar(value, more);
            else if (key == "description") description = Scalar(value, more);
            else if (key == "metadata") hidden = more.Any(line => Hidden().IsMatch(line));
            at = next;
        }
        return new(name, description, hidden);
    }

    private static string Scalar(string value, string[] more)
    {
        if (value is ['|' or '>', ..]) return string.Join(' ', more.Select(line => line.Trim()).Where(line => line.Length > 0));
        var whole = string.Join(' ', more.Select(line => line.Trim()).Prepend(value).Where(line => line.Length > 0));
        if (whole is ['\'', ..] && whole.LastIndexOf('\'') is var single and > 0) return whole[1..single].Replace("''", "'", StringComparison.Ordinal);
        if (whole is ['"', ..] && whole.LastIndexOf('"') is var quote and > 0)
            return Escape().Replace(whole[1..quote], match => match.Groups[1].Value switch { "n" or "t" or "r" => " ", var other => other });
        return Comment().Replace(whole, "").Trim();
    }

    /// <summary>The folder name of a skill, from the name it gives itself: lower case letters, digits and dashes, at most 64. Empty when nothing is left.</summary>
    public static string Folder(string name)
    {
        var slug = NotName().Replace(name.ToLowerInvariant(), "-").Trim('-');
        if (slug.Length > 64) slug = slug[..64].TrimEnd('-');
        return Reserved().IsMatch(slug) ? "" : slug;
    }

    /// <summary>Why a path in a skill cannot be written; null when it can. A path is only ever joined to a folder after this.</summary>
    public static string? PathProblem(string path)
    {
        if (path.Length > 240) return "has a path that is too long";
        foreach (var part in path.Split('/'))
            if (part is "" or "." or ".." || part.Length > 200 || part[^1] is '.' or ' ' || part.Any(character => char.IsControl(character) || character is '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or '\uFFFD')
                || Reserved().IsMatch(part) || part.Equals(".git", StringComparison.OrdinalIgnoreCase))
                return "has a file name that is not allowed";
        return null;
    }

    /// <summary>The text of a file; null when it is not text.</summary>
    public static string? Decode(byte[] content)
    {
        if (content.AsSpan().Contains((byte)0)) return null;
        try { return new UTF8Encoding(false, true).GetString(content); }
        catch (DecoderFallbackException) { return null; }
    }

    /// <summary>Whether the text has characters that are not seen or that change the order others are shown in: a way to hide instructions.</summary>
    public static bool HidesText(string text) => HiddenCharacter().IsMatch(text.TrimStart('\uFEFF'));

    /// <summary>The text with every hidden character written out, such as <c>⟨U+202E⟩</c>.</summary>
    public static string Reveal(string text) =>
        HiddenCharacter().Replace(text, match => $"⟨U+{(match.Length == 2 ? char.ConvertToUtf32(match.Value, 0) : match.Value[0]):X4}⟩");

    /// <summary>Whether the content is a Git LFS pointer: the few lines that stand for a file this download does not have.</summary>
    public static bool IsLfsPointer(byte[] content) => content.Length < 1024 && content.AsSpan().StartsWith("version https://git-lfs.github.com/spec/"u8);

    [GeneratedRegex(@"^([A-Za-z_][\w-]*):(?:\s+(.*))?$")]
    private static partial Regex Key();

    [GeneratedRegex(@"^\s+internal:\s*[""']?true[""']?\s*(#.*)?$")]
    private static partial Regex Hidden();

    [GeneratedRegex(@"\\(.)")]
    private static partial Regex Escape();

    [GeneratedRegex(@"(^|\s)#.*$")]
    private static partial Regex Comment();

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NotName();

    // Windows opens a device for these, whatever the extension.
    [GeneratedRegex(@"^(con|prn|aux|nul|com\d|lpt\d)(\..*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Reserved();

    // Control characters but tab and line ends; soft hyphen, zero width, direction and tag characters. A zero width joiner is part of emoji, and stays out.
    [GeneratedRegex(@"[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F-\u009F\u00AD\u061C\u180E\u200B\u200C\u200E\u200F\u202A-\u202E\u2060-\u2069\uFEFF]|\uDB40[\uDC00-\uDC7F]")]
    private static partial Regex HiddenCharacter();
}