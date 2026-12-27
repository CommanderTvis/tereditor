using System.Text;

namespace Tereditor.Plugins.EnvPython.Host;

/// <summary>
/// Tells a virtual environment made where it is from one copied there, for example by a workspace's clone rules. A venv is not relocatable: its scripts
/// name the directory it was made in, so a copy runs and changes the original's packages. <c>pyvenv.cfg</c> names that directory only when Python's own
/// venv wrote it. <c>bin/activate</c> names it whether venv, virtualenv or uv made it, so that is what is read. uv's relocatable environments work it
/// out at run time and name none.
/// </summary>
internal static class VenvOrigin
{
    private const string Assignment = "VIRTUAL_ENV=";

    /// <summary>The directory the environment was made in when that is another one than <paramref name="directory"/>; null when it is the same one (also through links) or not known.</summary>
    internal static string? CopiedFrom(string directory)
    {
        try
        {
            var script = new[] { "bin", "Scripts" }.Select(folder => Path.Combine(directory, folder, "activate")).FirstOrDefault(File.Exists);
            if (script is null || Recorded(File.ReadLines(script)) is not { } original) return null;
            return string.Equals(Real(original), Real(directory), OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) ? null : original;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    // The first absolute path assigned; the others are computed by the script: $(cygpath ...), $(dirname ...).
    private static string? Recorded(IEnumerable<string> lines) => lines.Select(line => line.Trim())
        .Select(line => line.StartsWith("export ", StringComparison.Ordinal) ? line[7..].TrimStart() : line)
        .Where(line => line.StartsWith(Assignment, StringComparison.Ordinal)).Select(line => Unquote(line[Assignment.Length..]))
        .FirstOrDefault(Path.IsPathFullyQualified);

    // A shell word as Python's shlex.quote and the older templates write it: bare, or parts in single or double quotes.
    private static string Unquote(string word)
    {
        var text = new StringBuilder();
        var quote = '\0';
        foreach (var letter in word)
        {
            if (quote == '\0' && letter is '\'' or '"') quote = letter;
            else if (letter == quote) quote = '\0';
            else text.Append(letter);
        }
        return text.ToString();
    }

    // The path with every link in it followed, also in its parents (macOS's /tmp and /var, a linked projects folder). What does not exist stays as written.
    private static string Real(string path, int depth = 0)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (depth > 40) return path;
        var current = Path.GetPathRoot(path)!;
        foreach (var part in path[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (new DirectoryInfo(current) is { LinkTarget: not null } link && link.ResolveLinkTarget(false) is { } target) current = Real(target.FullName, depth + 1);
        }
        return current;
    }
}