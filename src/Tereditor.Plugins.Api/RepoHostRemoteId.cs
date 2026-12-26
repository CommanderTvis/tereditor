namespace Tereditor.Plugins.Api;

/// <summary>
/// Names one git remote of a workspace in one text: the remote's own name for a remote of the project itself, and
/// <c>path:remote</c> for a remote of a submodule. The path is relative to the workspace with slashes, and every character but ASCII
/// letters, digits, <c>.</c>, <c>_</c>, <c>~</c>, <c>-</c> and <c>/</c> is percent-encoded, so the text has no <c>@</c>, space or second <c>:</c> in its path and each
/// submodule has exactly one spelling. A git remote's name never holds a <c>:</c>, so the two forms cannot be confused. The text says only
/// which submodule is meant: the host decides whether the workspace has one there.
/// </summary>
/// <param name="Submodule">The submodule's path below the workspace, empty for the project itself.</param>
/// <param name="Remote">The git remote's name.</param>
public sealed record RepoHostRemoteId(string Submodule, string Remote)
{
    /// <summary>The longest text that names a submodule's remote; a longer one is no name.</summary>
    public const int MaxLength = 1000;

    /// <summary>The text for a remote. For the project itself it is the remote's name as given.</summary>
    /// <param name="submodule">The submodule's path below the workspace, empty for the project itself.</param>
    /// <param name="remote">The git remote's name.</param>
    public static string Format(string submodule, string remote) =>
        submodule.Length == 0 ? remote : Uri.EscapeDataString(submodule).Replace("%2F", "/", StringComparison.Ordinal) + ":" + remote;

    /// <summary>
    /// Reads such a text. A text without <c>:</c> is a remote of the project and is not looked at further. Null for a submodule's text that is
    /// too long, is not spelled the way <see cref="Format"/> spells it, or whose path is not a plain relative one (no <c>..</c>, no empty part, no control character).
    /// </summary>
    /// <param name="value">The text, such as from a document id or a stored choice.</param>
    public static RepoHostRemoteId? Parse(string value)
    {
        var colon = value.LastIndexOf(':');
        if (colon < 0) return new("", value);
        if (value.Length > MaxLength) return null;
        var id = new RepoHostRemoteId(Uri.UnescapeDataString(value[..colon]), value[(colon + 1)..]);
        return PlainPath(id.Submodule) && id.Remote.Length > 0 && id.Remote[0] != '-' && !id.Remote.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '@') && id.ToString() == value ? id : null;
    }

    /// <summary>The submodule's path for the screen, without characters that are invisible or change the direction of text.</summary>
    public string ShownSubmodule => new([.. Submodule.Where(c => char.GetUnicodeCategory(c) is not (System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.Control))]);

    private static bool PlainPath(string path) => path.Length > 0 && !path.Any(char.IsControl) && !path.Contains('\\') && path.Split('/').All(part => part is not ("" or "." or ".."));

    /// <summary>The text that <see cref="Parse"/> reads.</summary>
    public override string ToString() => Format(Submodule, Remote);
}
