using System.Text;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.ClaudeCode.Host.Teams;

/// <summary>
/// The host half of agent teams with teammates as terminals: the <c>tmux/&lt;token&gt;</c> route the shim posts to, the
/// emulator behind it, the teammate terminals it starts and closes, and the <see cref="ClaudeCodeContract.Teammates"/> channel.
/// </summary>
internal sealed class AgentTeams : ITeammateTerminals
{
    private readonly IPluginHostContext context;
    public TmuxEmulator Emulator { get; }

    public AgentTeams(IPluginHostContext context)
    {
        this.context = context;
        Emulator = new TmuxEmulator(this, message => context.Log.Warn(message));
    }

    /// <summary>
    /// The flags every tereditor Claude session carries, added to a teammate's command line, which Claude Code builds without
    /// them: the hook plugin (status, hooks) and the appended system prompt, both named by variables the terminal has.
    /// </summary>
    public static string WithSessionFlags(string program)
    {
        // Only Claude Code's own teammate launch, which ends with the claude invocation and its options.
        if (!program.Contains(" --agent-id ", StringComparison.Ordinal) || program.TrimEnd().EndsWith('\\')) return program;
        var extra = new StringBuilder();
        if (!program.Contains("--plugin-dir", StringComparison.Ordinal)) extra.Append($" --plugin-dir \"${ClaudeCodeContract.PluginDirectoryVariable}\"");
        if (!program.Contains("--append-system-prompt", StringComparison.Ordinal) && !program.Contains("--system-prompt", StringComparison.Ordinal))
            extra.Append($" --append-system-prompt-file \"${ClaudeCodeContract.PromptFileVariable}\"");
        return program.TrimEnd() + extra;
    }

    public async ValueTask StartAsync(TmuxTeam team, TmuxPane pane, string program, CancellationToken cancellationToken) =>
        await context.StartTerminalAsync(pane.Terminal, WithSessionFlags(program), cancellationToken);

    public async ValueTask CloseAsync(TmuxTeam team, TmuxPane pane, CancellationToken cancellationToken)
    {
        if (!pane.Started) return;
        pane.Started = false;
        await context.CloseTerminalAsync(pane.Terminal, cancellationToken);
    }

    public void Write(TmuxTeam team, TmuxPane pane, string text) => context.WriteTerminal(pane.Terminal, text);

    public void Changed(TmuxTeam team) => context.Publish(ClaudeCodeContract.Teammates, ListOf(team.Lead));

    /// <summary>The lead's teammates across every server it addressed, in pane order.</summary>
    public TeammateList ListOf(TerminalRef lead) => new(lead.WorkspaceId, lead.TabKey,
        [.. Emulator.TeamsOf(lead).SelectMany(team => team.Panes).Select(pane =>
            new Teammate(pane.Terminal.TabKey, pane.Title.Length > 0 ? pane.Title : "Teammate " + pane.Id, pane.Color) { Started = pane.Started })]);

    public IReadOnlyList<TeammateList> Snapshot(string workspaceId) =>
        [.. Emulator.Teams().Select(team => team.Lead).Where(lead => lead.WorkspaceId == workspaceId).Distinct().Select(ListOf)];

    /// <summary>One shim call: the token names the lead terminal (the shim derives the address from the terminal's own status URL).</summary>
    public async ValueTask<PluginHttpResponse> RouteAsync(PluginHttpRequest request, string token, CancellationToken cancellationToken)
    {
        if (request.Method != "POST") return Text(405, "method not allowed");
        if (context.TerminalForToken(token) is not { } lead) return Text(404, "unknown terminal");
        var reply = await Emulator.RunAsync(lead, TmuxShim.Words(request.Body.Span), cancellationToken);
        return reply.Exit == 0 ? Text(200, reply.Out) : Text(422, reply.Err);
    }

    /// <summary>A terminal closed: a lead takes its teammates with it; a teammate leaves its team.</summary>
    public async ValueTask ClosedAsync(TerminalRef terminal)
    {
        if (Emulator.TeamsOf(terminal).Count > 0)
        {
            await Emulator.ForgetLeadAsync(terminal);
            context.Publish(ClaudeCodeContract.Teammates, new TeammateList(terminal.WorkspaceId, terminal.TabKey, []));
        }
        else await Emulator.ForgetTeammateAsync(terminal);
    }

    private static PluginHttpResponse Text(int status, string body) => new(status) { Body = Encoding.UTF8.GetBytes(body) };
}