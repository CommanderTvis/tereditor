namespace Tereditor.Plugins.Acp;

/// <summary>Asks where an agent's sign-in comes from. Only the agent's id travels: the host answers from its own entry.</summary>
public sealed record AcpSignInParams(string AgentId);

/// <summary>
/// One place a sign-in can come from. <see cref="Kind"/> is <c>env</c>, <c>stored</c>, <c>gh</c>, <c>provider</c> or <c>agent</c>.
/// <see cref="CheckedFirst"/> marks the first source the agent checks that is known to be there. The text never holds a secret.
/// </summary>
public sealed record AcpSignInLine(string Kind, string Text)
{
    public bool CheckedFirst { get; init; }
    /// <summary>The Account tab's row label; empty for a line that is not a sign-in (an offered method, or nothing found).</summary>
    public string Method { get; init; } = "";
    /// <summary>The Account tab's row value.</summary>
    public string State { get; init; } = "";
    /// <summary>The source may be there, and nothing looked (the OS keychain).</summary>
    public bool Maybe { get; init; }

    /// <summary>The line as the pane shows it.</summary>
    public string Display() => CheckedFirst ? Text + " (checked first)" : Text;
}

/// <summary>A sign-in the agent offered in its answer to <c>initialize</c>. <see cref="CommandLine"/> is set when it is a terminal login: the exact line a terminal would run.</summary>
public sealed record AcpSignInMethod(string Id, string Name, string? Description)
{
    /// <summary>The agent signs in itself when asked (<c>authenticate</c>); a terminal login has no such call.</summary>
    public bool Authenticate { get; init; }
    public string? Label { get; init; }
    public string? CommandLine { get; init; }
}

/// <summary>Asks the host to run <c>authenticate</c> with one method the agent offered.</summary>
public sealed record AcpAuthenticateParams(string AgentId, string MethodId)
{
    /// <summary>The text a chat's notice button carries: the chat knows nothing of agents, so the pair travels as one opaque string.</summary>
    public string Encode() => AgentId + "\n" + MethodId;

    public static AcpAuthenticateParams? Decode(string text) => text.Split('\n') is [{ Length: > 0 } agent, { Length: > 0 } method] ? new(agent, method) : null;
}

/// <summary>
/// What a button on a chat's sign-in card asks for. The chat view carries it as one opaque string and hands it back to the ACP plugin.
/// <see cref="Kind"/> is <c>authenticate</c> (<see cref="Value"/> is the method id: the agent signs in on the chat's own connection),
/// <c>retry</c> (the user signed in another way: the chat starts its agent again), <c>terminal</c> (<see cref="Value"/> is the command line
/// to run in a terminal tab; the chat continues when it ends) or <c>mcp</c> (<see cref="Value"/> is the name of an MCP server to sign in to).
/// </summary>
public sealed record AcpChatSignIn(string Kind, string WorkspaceId, string ChatId, string AgentId, string Value)
{
    public const string AuthenticateKind = "authenticate", RetryKind = "retry", TerminalKind = "terminal", McpKind = "mcp";

    public string Encode() => string.Join('\n', "acp-sign-in", Kind, WorkspaceId, ChatId, AgentId, Value);

    public static AcpChatSignIn? Decode(string text) =>
        text.Split('\n', 6) is ["acp-sign-in", var kind and (AuthenticateKind or RetryKind or TerminalKind or McpKind), { Length: > 0 } workspace, { Length: > 0 } chat, { Length: > 0 } agent, var value]
            && (kind == RetryKind || value.Length > 0) ? new(kind, workspace, chat, agent, value) : null;
}

/// <summary>Asks a chat's agent to sign in with one method it offered (<see cref="MethodId"/>), or, with an empty id, to start again after a sign-in made elsewhere.</summary>
public sealed record AcpChatSignInParams(string WorkspaceId, string ChatId, string MethodId);

/// <summary>A terminal tab that runs an agent's sign-in: when its command ends, the chats of that agent that wait for a sign-in continue.</summary>
public sealed record AcpWatchSignInParams(string AgentId, string WorkspaceId, string TerminalId);

/// <summary>What the host found for one agent: the sources in the order the agent checks them, why, and what the agent itself offered.</summary>
public sealed record AcpSignInInfo(string AgentId, IReadOnlyList<AcpSignInLine> Lines, string Why, IReadOnlyList<AcpSignInMethod> Methods)
{
    /// <summary>The name of the user's plan, as the agent said in its last session answer at the place a child plugin names; empty when unknown.</summary>
    public string Plan { get; init; } = "";

    /// <summary>The lines under "Signs in with" on a chat's sign-in card, ready to show.</summary>
    public IReadOnlyList<string> Display() => [.. Lines.Select(line => line.Display())];

    /// <summary>The methods whose sign-in the agent does itself when asked.</summary>
    public IEnumerable<AcpSignInMethod> Authenticable => Methods.Where(method => method.Authenticate);

    /// <summary>The first terminal login the agent offered, if any.</summary>
    public AcpSignInMethod? Terminal => Methods.FirstOrDefault(method => method.CommandLine is { Length: > 0 });
}