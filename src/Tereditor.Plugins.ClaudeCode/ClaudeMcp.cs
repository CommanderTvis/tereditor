using System.Text.Json;

using Tereditor.Plugins.Chat;

namespace Tereditor.Plugins.ClaudeCode;

/// <summary>What tereditor can ask Claude Code to do with one MCP server, over its stream-json control protocol.</summary>
public enum ClaudeMcpAction { SignIn, CancelSignIn, Reconnect, TurnOn, TurnOff }

/// <summary>Where one server stands, as Claude Code last said or as a sign-in under way leaves it.</summary>
public sealed record ClaudeMcpState(string Name, ClaudeMcpStatus Status)
{
    /// <summary>What went wrong, in a sentence for the user; it never holds an address with a query, a token or a code.</summary>
    public string? Message { get; init; }
}

/// <summary>The servers of a workspace a sign-in or another action touched; it replaces the list sent before.</summary>
public sealed record ClaudeMcpStates(string WorkspaceId, IReadOnlyList<ClaudeMcpState> Servers);

/// <summary>One action on one server. <see cref="ChatId"/> names the chat whose card asked, whose own Claude Code then does it.</summary>
public sealed record ClaudeMcpActionParams(string WorkspaceId, string Server, ClaudeMcpAction Action)
{
    public string? ChatId { get; init; }
    public string? TabKey { get; init; }

    private const string Prefix = "claude-mcp:";

    /// <summary>The opaque text a chat card's button carries.</summary>
    public string Encode() => Prefix + JsonSerializer.Serialize(this, ClaudeCodeJson.Default.ClaudeMcpActionParams);

    public static ClaudeMcpActionParams? Decode(string text)
    {
        if (!text.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        try { return JsonSerializer.Deserialize(text[Prefix.Length..], ClaudeCodeJson.Default.ClaudeMcpActionParams); }
        catch (JsonException) { return null; }
    }
}

/// <summary>What an action answered: the page to open in the user's browser, or an empty <see cref="Url"/> when there is none.</summary>
public sealed record ClaudeMcpActionResult(string Url)
{
    /// <summary>The page belongs to a claude.ai connector, so it must be on claude.ai.</summary>
    public bool Connector { get; init; }
}

/// <summary>The words and the menu of a server's state, the same in the Capabilities tab and on the chat's card.</summary>
public static class ClaudeMcpActions
{
    public static string Word(ClaudeMcpStatus status, string? raw = null) => status switch
    {
        ClaudeMcpStatus.Connected => "Connected",
        ClaudeMcpStatus.NeedsAuth => "Needs sign-in",
        ClaudeMcpStatus.Waiting => "Waiting for your browser",
        ClaudeMcpStatus.Pending => "Starting",
        ClaudeMcpStatus.Failed => "Failed",
        ClaudeMcpStatus.Disabled => "Disabled",
        _ => raw ?? "Unknown"
    };

    /// <summary>What a server in this state offers, in menu order; null is a server Claude Code has not checked.</summary>
    public static IReadOnlyList<ClaudeMcpAction> For(ClaudeMcpStatus? status) => status switch
    {
        ClaudeMcpStatus.Waiting => [ClaudeMcpAction.CancelSignIn],
        ClaudeMcpStatus.NeedsAuth => [ClaudeMcpAction.SignIn, ClaudeMcpAction.Reconnect, ClaudeMcpAction.TurnOff],
        ClaudeMcpStatus.Disabled => [ClaudeMcpAction.TurnOn],
        _ => [ClaudeMcpAction.Reconnect, ClaudeMcpAction.TurnOff]
    };

    public static string Label(ClaudeMcpAction action) => action switch
    {
        ClaudeMcpAction.SignIn => "Sign in…",
        ClaudeMcpAction.CancelSignIn => "Cancel sign-in",
        ClaudeMcpAction.Reconnect => "Reconnect",
        ClaudeMcpAction.TurnOn => "Turn on",
        _ => "Turn off"
    };

    /// <summary>Whether a name is one Claude Code gives a claude.ai connector. Only for what to offer: the host decides from the server's source.</summary>
    public static bool LooksLikeConnector(string name) => name.StartsWith("claude.ai ", StringComparison.Ordinal);
}

/// <summary>Which sign-in pages tereditor opens. The host checks an address before it hands it out, and the client again before it opens it.</summary>
public static class ClaudeMcpPage
{
    /// <summary>Where the user connects claude.ai connectors by hand; opened when Claude Code cannot name the connector's own page.</summary>
    public const string Connectors = "https://claude.ai/customize/connectors";

    /// <summary>
    /// The page as an address to open, or a thrown sentence. Always https with no user name in it. A connector's page is on claude.ai itself. The
    /// page of a server the user added is on the site its sign-in service names, but it must send the browser back to this computer.
    /// </summary>
    public static Uri Check(string url, bool connector)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var page) || page.Host.Length == 0) throw new InvalidOperationException("Claude Code gave no usable sign-in address.");
        if (page.Scheme != Uri.UriSchemeHttps) throw new InvalidOperationException("The sign-in address does not use https, so tereditor did not open it.");
        if (page.UserInfo.Length > 0) throw new InvalidOperationException("Claude Code gave no usable sign-in address.");
        if (connector)
            return page.IdnHost == "claude.ai" && page.IsDefaultPort ? page : throw new InvalidOperationException("The sign-in address is not on claude.ai, so tereditor did not open it.");
        foreach (var pair in page.Query.TrimStart('?').Split('&'))
        {
            var split = pair.IndexOf('=');
            if (split < 0 || Uri.UnescapeDataString(pair[..split]) != "redirect_uri") continue;
            if (!Uri.TryCreate(Uri.UnescapeDataString(pair[(split + 1)..].Replace('+', ' ')), UriKind.Absolute, out var back) || !back.IsLoopback || back.Scheme is not ("http" or "https"))
                throw new InvalidOperationException("The sign-in address sends the browser to another site, so tereditor did not open it.");
        }
        return page;
    }
}