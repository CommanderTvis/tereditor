namespace Tereditor.A2ui;

/// <summary>Where a media URL points, after the catalog's mandatory checks.</summary>
public enum A2uiMediaKind
{
    /// <summary>An inline data: URL.</summary>
    Data,
    /// <summary>An http or https address on another host: loaded only after a click unless the user chose always.</summary>
    Web,
    /// <summary>A relative path, resolved inside the workspace or the agent's folder.</summary>
    Relative,
    /// <summary>A file: URL or an absolute path: shown at once only inside the workspace or the agent's folder.</summary>
    Absolute
}

/// <summary>A media URL that passed the checks.</summary>
public sealed record A2uiMedia(A2uiMediaKind Kind, string Url);

/// <summary>The URL rules of the basic catalog's implementation guide, plus local files for this client.</summary>
public static class A2uiUrls
{
    /// <summary>
    /// Checks a media URL (Image.url, Video.url, Video.posterUrl, AudioPlayer.url). Leading and trailing whitespace and
    /// controls are trimmed; http and https need "//" and a host; a relative path may not start with two slashes
    /// (backslashes count as slashes, tabs and newlines are dropped first). Any other scheme is refused (null), except
    /// file:, which this client treats as a local path.
    /// </summary>
    public static A2uiMedia? Media(string? raw)
    {
        if (raw is null) return null;
        var url = raw.Trim().Trim(Controls);
        if (url.Length == 0) return null;
        var head = Head(url);
        if (head.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return new(A2uiMediaKind.Data, url);
        if (head.StartsWith("http:", StringComparison.OrdinalIgnoreCase) || head.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
            return Link(url) is { } web ? new(A2uiMediaKind.Web, web) : null;
        if (head.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(url, UriKind.Absolute, out var file) && file.IsFile && file.IsLoopback ? new(A2uiMediaKind.Absolute, file.LocalPath) : null;
        if (head.StartsWith("//", StringComparison.Ordinal)) return null;
        if (Scheme(head)) return OperatingSystem.IsWindows() && head.Length > 2 && head[1] == ':' && char.IsAsciiLetter(head[0]) && head[2] == '/' ? new(A2uiMediaKind.Absolute, url) : null;
        if (head.StartsWith('/')) return new(A2uiMediaKind.Absolute, url);
        return new(A2uiMediaKind.Relative, url);
    }

    /// <summary>A link openUrl may open: an absolute http or https URL with a host. Null for anything else.</summary>
    public static string? Link(string? raw)
    {
        if (raw is null) return null;
        var url = raw.Trim().Trim(Controls);
        if (url.Length == 0 || url.Length > 8192) return null;
        var head = Head(url);
        var scheme = head.StartsWith("https:", StringComparison.OrdinalIgnoreCase) ? 6 : head.StartsWith("http:", StringComparison.OrdinalIgnoreCase) ? 5 : 0;
        if (scheme == 0 || head.Length < scheme + 2 || head[scheme] != '/' || head[scheme + 1] != '/') return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0) return null;
        return uri.AbsoluteUri;
    }

    private static readonly char[] Controls = [.. Enumerable.Range(0, 0x20).Select(code => (char)code), '\u007F'];

    /// <summary>The first characters with tab, newline and carriage return dropped and backslashes read as slashes, as URL parsers do.</summary>
    private static string Head(string url)
    {
        var head = new System.Text.StringBuilder(16);
        foreach (var c in url)
        {
            if (c is '\t' or '\n' or '\r') continue;
            head.Append(c == '\\' ? '/' : c);
            if (head.Length >= 16) break;
        }
        return head.ToString();
    }

    private static bool Scheme(string head)
    {
        var colon = head.IndexOf(':');
        if (colon <= 0) return false;
        for (var at = 0; at < colon; at++)
            if (!(char.IsAsciiLetter(head[at]) || (at > 0 && (char.IsAsciiDigit(head[at]) || head[at] is '+' or '-' or '.')))) return false;
        return true;
    }
}