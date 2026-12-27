using Tereditor.Host.Abstractions;

namespace Tereditor.Host.Core;

// Character scanner with existence-checked candidates, following IntelliJ's terminal filter approach
// (JetBrains/intellij-community at bf3ace2df, plugins/terminal hyperlink filters) without its regular-expression path matcher.
internal static class TerminalFileLinks
{
    internal const int MaxLineLength = 16384;
    private static bool Boundary(char c) => char.IsWhiteSpace(c) || "()[]<>{}\"'`:;,=|^!?*".Contains(c);
    private static bool Separator(char c) => c is '/' or '\\';
    // Absolute directories printed earlier in the same text (the visible viewport) are where its bare names live, as when
    // an agent names a folder and then lists the files in it; the most recent few are searched before the shell's directory.
    private const int MentionedDirectories = 4;

    internal static IReadOnlyList<TerminalFileLink> Find(string text, string? directory, string? home, CancellationToken ct = default)
    {
        if (text.Length > MaxLineLength) return [];
        var links = new List<TerminalFileLink>();
        var kinds = new Dictionary<string, bool?>();
        bool? Lookup(string path)
        {
            ct.ThrowIfCancellationRequested();
            if (kinds.TryGetValue(path, out var known)) return known;
            bool? result = Directory.Exists(path) ? true : File.Exists(path) ? false : null;
            kinds[path] = result;
            return result;
        }
        var mentioned = new List<string>();
        // A link whose path goes on over the next rows, by its first row: the later rows' links, each in its own row.
        var continued = new Dictionary<TerminalFileLink, List<TerminalFileLink>>(ReferenceEqualityComparer.Instance);
        string? baseDirectory = directory;
        string? Resolve(string candidate)
        {
            try
            {
                candidate = candidate.Replace('\\', Path.DirectorySeparatorChar);
                if (candidate.StartsWith("~/", StringComparison.Ordinal))
                {
                    if (home is null) return null;
                    candidate = Path.Combine(home, candidate[2..]);
                }
                if (!Path.IsPathFullyQualified(candidate))
                {
                    if (baseDirectory is null || candidate.Length > 1 && candidate[1] == ':') return null;
                    candidate = Path.Combine(baseDirectory, candidate);
                }
                return Path.GetFullPath(candidate);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        }
        for (var start = 0; start < text.Length; start++)
        {
            ct.ThrowIfCancellationRequested();
            if (start > 0 && !Boundary(text[start - 1])) continue;
            var first = text[start];
            if (Boundary(first) || "#$%&+".Contains(first)) continue;
            var absolute = first == '/' || first == '~' && start + 1 < text.Length && Separator(text[start + 1]) ||
                char.IsAsciiLetter(first) && start + 2 < text.Length && text[start + 1] == ':' && Separator(text[start + 2]);
            var tokenEnd = start;
            while (tokenEnd < text.Length && !char.IsWhiteSpace(text[tokenEnd]) && text[tokenEnd] is not '<' and not '>' and not '`') tokenEnd++;
            var token = text.AsSpan(start, tokenEnd - start);
            if (token.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || token.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            { start = tokenEnd - 1; continue; }
            if (token.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                var end = tokenEnd;
                while (end > start && (Boundary(text[end - 1]) || text[end - 1] == '.')) end--;
                if (Uri.TryCreate(text[start..end], UriKind.Absolute, out var uri) && uri.IsFile && (uri.Host.Length == 0 || uri.IsLoopback) &&
                    Resolve(uri.LocalPath) is { } path && Lookup(path) is { } isDirectory)
                {
                    links.Add(new(start, end - start, path, 1, 1, isDirectory));
                    if (isDirectory) Mention(path);
                }
                start = tokenEnd - 1;
                continue;
            }
            if (!absolute && (directory is null && mentioned.Count == 0 || first is '~' or '\\')) continue;
            TerminalFileLink? best = null;
            if (absolute) best = Scan(start, true);
            else
            {
                // The nearest mentioned directory first, since the text refers to it; then the shell's directory.
                // Only files count there: a bare word naming a subfolder of a mentioned directory is rarely a reference to it.
                for (var i = mentioned.Count - 1; best is null && i >= 0; i--)
                {
                    baseDirectory = mentioned[i];
                    if (Scan(start, false) is { IsDirectory: false } found) best = found;
                }
                if (best is null && directory is not null) { baseDirectory = directory; best = Scan(start, false); }
                baseDirectory = directory;
            }
            if (best is not null)
            {
                links.Add(best);
                if (absolute && best.IsDirectory) Mention(best.Path);
                start += best.Length - 1;
                if (continued.TryGetValue(best, out var rows))
                {
                    links.AddRange(rows);
                    start = rows[^1].Start + rows[^1].Length - 1;
                }
            }
            else { while (start + 1 < text.Length && !Boundary(text[start + 1])) start++; }
        }
        return links;

        void Mention(string path)
        {
            mentioned.Remove(path);
            mentioned.Add(path);
            if (mentioned.Count > MentionedDirectories) mentioned.RemoveAt(0);
        }

        TerminalFileLink? Scan(int start, bool absolute)
        {
            var first = text[start];
            TerminalFileLink? best = null;
            var segment = start;
            var scan = start;
            for (; scan <= text.Length; scan++)
            {
                var c = scan < text.Length ? text[scan] : '\0';
                if (scan - segment > 255) break;
                if (scan > start && Separator(c) && !(first == '~' && scan == start + 1) && !(absolute && scan == start + 2 && text[start + 1] == ':'))
                {
                    if (Resolve(text[start..scan]) is not { } parent || Lookup(parent) != true) break;
                    segment = scan + 1;
                }
                var driveColon = absolute && scan == start + 1 && char.IsAsciiLetter(first);
                if (scan < text.Length && !Boundary(c) && c != '\0' || driveColon) continue;
                var end = scan;
                for (var trim = 0; trim <= 3 && end > start; trim++, end--)
                {
                    var candidate = text[start..end];
                    if (candidate is not "." and not ".." and not "..." && candidate.Any(ch => !Separator(ch)) &&
                        Resolve(candidate) is { } path && Lookup(path) is { } isDirectory)
                    {
                        var position = Position(text, scan);
                        var linkEnd = position?.End ?? end;
                        if (position is null || linkEnd == text.Length || Boundary(text[linkEnd]) || text[linkEnd] == '.')
                            best = new(start, linkEnd - start, path, position?.Line ?? 1, position?.Column ?? 1, isDirectory);
                        break;
                    }
                    if (text[end - 1] != '.' && !Boundary(text[end - 1])) break;
                }
                // The row's end is the line break, or blanks up to it: a screen pads its rows with blanks.
                var rowEnd = scan;
                while (c == ' ' && rowEnd < text.Length && text[rowEnd] == ' ') rowEnd++;
                if ((c == '\n' || c == ' ' && rowEnd < text.Length && text[rowEnd] == '\n') && scan > start && !Boundary(text[scan - 1]) && Continue(start, scan, rowEnd) is { } wrapped)
                {
                    best = wrapped.First;
                    continued[best] = wrapped.Later;
                    return best;
                }
                if (!absolute || scan == text.Length || c is ':' or '\r' or '\n') break;
            }
            return best;
        }

        // Rows the terminal itself wrapped arrive already joined by the client.
        // A program that wraps its own output (an agent's screen) ends a row in the middle of a path with no wrap flag. When the
        // token on `start` runs to the end of its row, the same path may go on at the start of the next rows: it counts when the
        // joined path exists, whatever the rows alone name. Each row gets its own link, so a row keeps it wherever the rest scrolls.
        (TerminalFileLink First, List<TerminalFileLink> Later)? Continue(int start, int lineEnd, int newline)
        {
            var joined = text[start..lineEnd];
            var rows = new List<(int Start, int Length)>();
            var rowEnd = newline;
            for (var hop = 0; hop < MaxContinuedRows && rowEnd < text.Length && text[rowEnd] == '\n'; hop++)
            {
                var next = rowEnd + 1;
                while (next < text.Length && text[next] is ' ' or '\t') next++;
                var end = next;
                while (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] is not '<' and not '>' and not '`') end++;
                if (end == next) return null;
                var before = joined.Length;
                joined += text[next..end];
                // The token is cut at the first character a name ends at, as on one row.
                var stop = before;
                while (stop < joined.Length && !Boundary(joined[stop])) stop++;
                var scan = stop;
                for (var trim = 0; trim <= 3 && scan > before; trim++, scan--)
                {
                    if (Resolve(joined[..scan]) is { } path && Lookup(path) is { } isDirectory)
                    {
                        var position = Position(joined, stop);
                        var linkEnd = position?.End ?? scan;
                        if (position is not null && linkEnd < joined.Length && !Boundary(joined[linkEnd]) && joined[linkEnd] != '.') break;
                        rows.Add((next, linkEnd - before));
                        var first = new TerminalFileLink(start, lineEnd - start, path, position?.Line ?? 1, position?.Column ?? 1, isDirectory);
                        return (first, [.. rows.Select(row => first with { Start = row.Start, Length = row.Length })]);
                    }
                    if (joined[scan - 1] != '.' && !Boundary(joined[scan - 1])) break;
                }
                // Only a token that runs to the end of its row can go on.
                var after = end;
                while (after < text.Length && text[after] == ' ') after++;
                if (stop < joined.Length || after >= text.Length || text[after] != '\n') return null;
                rows.Add((next, end - next));
                rowEnd = after;
            }
            return null;
        }
    }

    private const int MaxContinuedRows = 4;

    private static (int Line, int Column, int End)? Position(string text, int offset)
    {
        if (offset >= text.Length || text[offset] != ':') return null;
        var i = offset + 1;
        var tuple = text.AsSpan(i).StartsWith(" (");
        if (tuple) i += 2;
        int Number()
        {
            var start = i;
            while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
            return i > start && i - start <= 7 && int.TryParse(text.AsSpan(start, i - start), out var n) ? Math.Max(1, n) : 0;
        }
        var line = Number();
        if (line == 0) return null;
        var column = 1;
        if (tuple)
        {
            if (!text.AsSpan(i).StartsWith(", ")) return null;
            i += 2; column = Number();
            if (column == 0 || i >= text.Length || text[i++] != ')') return null;
        }
        else if (i < text.Length && text[i] is ':' or '-')
        {
            var separator = text[i++];
            var number = Number();
            if (number == 0) return null;
            if (separator == ':') column = number;
        }
        return (line, column, i);
    }
}