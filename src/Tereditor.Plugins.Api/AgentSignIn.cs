using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Tereditor.Plugins.Api;

/// <summary>Starts, follows or ends an agent program's own browser sign-in.</summary>
/// <param name="Action">One of <see cref="Start"/>, <see cref="Read"/>, <see cref="SendCode"/> and <see cref="Cancel"/>.</param>
/// <param name="Id">The sign-in that is meant; empty reads the one that runs now.</param>
public sealed record AgentSignInParams(string Action, string Id = "")
{
    /// <summary>Starts a sign-in; one that still runs is ended first.</summary>
    public const string Start = "start";

    /// <summary>Asks how it is going.</summary>
    public const string Read = "read";

    /// <summary>Gives <see cref="Code"/> to the program.</summary>
    public const string SendCode = "code";

    /// <summary>Ends it.</summary>
    public const string Cancel = "cancel";

    /// <summary>The code the page showed. It goes to the program on its standard input and nowhere else.</summary>
    public string Code { get; init; } = "";

    /// <summary>The browser is on another computer than the host: nothing is opened on the host.</summary>
    public bool Remote { get; init; }

    /// <summary>A second kind of account the program offers; empty for the usual one.</summary>
    public string Kind { get; init; } = "";

    /// <summary>Never prints the code, so no log or error text can.</summary>
    public override string ToString() => "AgentSignInParams { Action = " + Action + " }";
}

/// <summary>One running or finished sign-in.</summary>
/// <param name="Id">Its name for later requests; empty when there is none.</param>
/// <param name="State">Where it stands.</param>
/// <param name="Message">Why it failed, or what the program said about a code it did not take.</param>
public sealed record AgentSignIn(string Id, string State, string Message = "")
{
    /// <summary>No sign-in runs.</summary>
    public const string None = "";

    /// <summary>The program is starting.</summary>
    public const string Working = "working";

    /// <summary>The program named its page and waits.</summary>
    public const string Waiting = "waiting";

    /// <summary>The program signed in.</summary>
    public const string Done = "done";

    /// <summary>It did not; <see cref="Message"/> says why.</summary>
    public const string Failed = "failed";

    /// <summary>The user or a time limit ended it.</summary>
    public const string Canceled = "canceled";

    /// <summary>The page to finish on in a browser.</summary>
    public string Page { get; init; } = "";

    /// <summary>A one-time code to type on that page; empty when the page needs none.</summary>
    public string PageCode { get; init; } = "";

    /// <summary>The program reads a code from the user.</summary>
    public bool AsksCode { get; init; }

    /// <summary>Whether it is over.</summary>
    [JsonIgnore]
    public bool Ended => State is Done or Failed or Canceled;
}

/// <summary>The one method an agent plugin serves to sign its program in. A contract merges <see cref="SignIn"/> and <see cref="Json"/> into its own.</summary>
public static class AgentSignInContract
{
    /// <summary>Only a click starts a sign-in.</summary>
    public static readonly PluginMethod<AgentSignInParams, AgentSignIn> SignIn = new("signIn");

    /// <summary>The JSON metadata of the types above.</summary>
    public static IJsonTypeInfoResolver Json => AgentSignInJson.Default;
}

[JsonSerializable(typeof(AgentSignInParams))]
[JsonSerializable(typeof(AgentSignIn))]
internal sealed partial class AgentSignInJson : JsonSerializerContext;