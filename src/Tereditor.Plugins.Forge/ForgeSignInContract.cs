using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Forge;

// Signing in to a forge: the accounts a forge's command-line tool holds, the one sign-in flow and signing out. The tool owns the logins and the
// tokens; a token crosses once, from the form to the host, and nothing here ever carries one back.
// No sign-in text tells the user to run a command: a tool's line that does is replaced, never passed on.

public sealed record ForgeLoginsQuery;

/// <summary>One account the forge's tool holds, as a settings row shows it. It never carries a token.</summary>
/// <param name="Id">The tool's own name for the login, for signing in again and signing out.</param>
/// <param name="Title">The row's first line.</param>
/// <param name="Address">The server's address.</param>
/// <param name="SignedIn">Whether the server accepted the login just now.</param>
/// <param name="Detail">The account the server named, or why it did not answer.</param>
public sealed record ForgeLogin(string Id, string Title, string Address, bool SignedIn, string Detail)
{
    /// <summary>The server answered and does not accept the login: the row offers Sign in again.</summary>
    public bool Refused { get; init; }

    /// <summary>False when the tool does not own the login (it comes from the environment), so it cannot be removed here.</summary>
    public bool CanSignOut { get; init; } = true;
}

/// <summary>Every account; Problem says why the list could not be read. ToolMissing asks for the button that opens the tool's install page.</summary>
public sealed record ForgeLogins(IReadOnlyList<ForgeLogin> Logins, string? Problem = null, bool ToolMissing = false);

/// <summary>Starts a sign-in. Way is one of <see cref="ForgeSignInWays"/>.</summary>
public sealed record ForgeStartSignIn(string Way)
{
    /// <summary>The server's address as the user typed it; empty for a forge with one server.</summary>
    public string Address { get; init; } = "";

    /// <summary>The login this sign-in replaces; empty for a new one.</summary>
    public string LoginId { get; init; } = "";

    /// <summary>The access token of <see cref="ForgeSignInWays.Token"/>. It is handed to the tool and never returned.</summary>
    public string Token { get; init; } = "";

    /// <summary>The user agreed to a server that is not encrypted.</summary>
    public bool AllowHttp { get; init; }

    /// <summary>The one permission <see cref="ForgeSignInWays.Access"/> adds.</summary>
    public string Scope { get; init; } = "";

    /// <summary>Never prints the token, so no log or error text can.</summary>
    public override string ToString() => "ForgeStartSignIn { Way = " + Way + " }";
}

public static class ForgeSignInWays
{
    public const string Browser = "browser", Token = "token", Access = "access";
}

/// <summary>Asks how a sign-in is going, or ends it. A sign-in nobody asks about for a minute ends by itself.</summary>
public sealed record ForgeSignInFlowQuery(string Id, bool Cancel = false);

/// <summary>One running or finished sign-in. Message is the reason for a failure, or a note for a finished one.</summary>
public sealed record ForgeSignInFlow(string Id, string State, string Message = "")
{
    public const string Working = "working", Waiting = "waiting", Done = "done", Failed = "failed", Canceled = "canceled";

    /// <summary>The page to finish on in the browser, once the tool named it.</summary>
    public string Page { get; init; } = "";

    /// <summary>The one-time code to type on that page; empty when the page needs none.</summary>
    public string Code { get; init; } = "";

    [JsonIgnore]
    public bool Ended => State is Done or Failed or Canceled;
}

public sealed record ForgeSignOutParams(string LoginId);

/// <summary>Whether a change was made; Problem is the reason when it was not.</summary>
public sealed record ForgeChangeResult(bool Ok, string? Problem = null);

/// <summary>Asks what helps against a problem text this host half gave for a remote.</summary>
public sealed record ForgeFixQuery(string WorkspaceId, string Problem)
{
    /// <summary>The git remote whose server is meant; empty means <c>origin</c>.</summary>
    public string Remote { get; init; } = "";
}

/// <summary>What helps: signing in (Address and LoginId fill the form), allowing one more permission (Scope), installing the tool, or nothing.</summary>
public sealed record ForgeFix(string Kind, string Address = "", string LoginId = "", string Scope = "")
{
    public const string None = "", SignIn = "signIn", Access = "access", Install = "install";
}

/// <summary>Servers of a workspace's remotes that no login or forge serves and that this forge could sign in to.</summary>
public sealed record ForgeSignInOffers(IReadOnlyList<string> Addresses);

/// <summary>The methods of signing in. A change of the logins is told on <see cref="ForgeMethods.RemotesChanged"/>, however it came about.</summary>
public static class ForgeSignInMethods
{
    public static readonly PluginMethod<ForgeLoginsQuery, ForgeLogins> Logins = new("logins");
    public static readonly PluginMethod<ForgeStartSignIn, ForgeSignInFlow> Start = new("startSignIn");
    public static readonly PluginMethod<ForgeSignInFlowQuery, ForgeSignInFlow> Flow = new("signInFlow");
    public static readonly PluginMethod<ForgeSignOutParams, ForgeChangeResult> SignOut = new("signOut");
    public static readonly PluginMethod<ForgeFixQuery, ForgeFix> Fix = new("signInFix");
    public static readonly PluginMethod<ForgeRemotesParams, ForgeSignInOffers> Offers = new("signInOffers");

    /// <summary>Every sign-in method, for a forge's <see cref="PluginContract"/>.</summary>
    public static IReadOnlyList<PluginMethodSpec> All { get; } = [Logins, Start, Flow, SignOut, Fix, Offers];

    /// <summary>The serializer of these types, for a forge's <see cref="PluginContract"/>.</summary>
    public static IJsonTypeInfoResolver Json => ForgeSignInJson.Default;
}

/// <summary>Reads the address of a server a user typed or a remote names. Pure text: nothing is asked.</summary>
public static class ForgeAddress
{
    /// <summary>The server's root (scheme, host, port and path, no final slash), or a sentence that says what is wrong. No scheme means https.</summary>
    public static (string Root, string? Problem) Parse(string? text)
    {
        var typed = (text ?? "").Trim();
        if (typed.Length == 0) return ("", "Enter the server's address.");
        if (!typed.Contains("://", StringComparison.Ordinal)) typed = "https://" + typed;
        if (typed.Length > 300 || typed.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\') || !Uri.TryCreate(typed, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
            return ("", "This is not a server address. It looks like https://git.example.com.");
        if (uri.Scheme is not ("https" or "http")) return ("", "The address must start with https://.");
        if (uri.UserInfo.Length > 0) return ("", "Leave the user name and password out of the address.");
        if (uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.AbsolutePath.Contains('%')) return ("", "Enter only the server's address, without a page.");
        return (uri.GetLeftPart(UriPartial.Authority) + uri.AbsolutePath.TrimEnd('/'), null);
    }

    /// <summary>Whether a sign-in to this root would cross a network without encryption: http to anything but this computer.</summary>
    public static bool Unencrypted(string root) => Uri.TryCreate(root, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback;

    /// <summary>Whether two roots are the same server.</summary>
    public static bool Same(string left, string right) => string.Equals(left.TrimEnd('/'), right.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}

[JsonSerializable(typeof(ForgeLoginsQuery))]
[JsonSerializable(typeof(ForgeLogins))]
[JsonSerializable(typeof(ForgeStartSignIn))]
[JsonSerializable(typeof(ForgeSignInFlowQuery))]
[JsonSerializable(typeof(ForgeSignInFlow))]
[JsonSerializable(typeof(ForgeSignOutParams))]
[JsonSerializable(typeof(ForgeChangeResult))]
[JsonSerializable(typeof(ForgeFixQuery))]
[JsonSerializable(typeof(ForgeFix))]
[JsonSerializable(typeof(ForgeRemotesParams))]
[JsonSerializable(typeof(ForgeSignInOffers))]
public sealed partial class ForgeSignInJson : JsonSerializerContext;