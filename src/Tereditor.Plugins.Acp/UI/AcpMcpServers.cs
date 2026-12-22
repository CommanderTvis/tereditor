using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>
/// The MCP servers the user added in tereditor that reach an ACP agent (its own and those for every ACP agent), as rows of the Capabilities
/// tab's MCP SERVERS band, with Edit…, Turn off or Turn on and Remove… in each row's menu. Rows show env and header names, never their values.
/// A remote server's row also says where its sign-in stands, and its menu starts with Sign in… (it opens the browser), Cancel sign-in or Sign out.
/// Every change goes to the host off the UI thread; the list it returns is shown unless the tab was replaced.
/// </summary>
/// <param name="view">The tab, whose window the dialogs open over.</param>
/// <param name="retired">Whether the tab was replaced.</param>
/// <param name="changed">Draws the rows again.</param>
internal sealed class AcpMcpServers(IPluginUIContext context, AcpAgentEntry entry, Control view, Func<bool> retired, Action changed)
{
    public const string RowPrefix = "AcpMcpServer";

    private AcpAgentEntry entry = entry;
    private IReadOnlyList<AcpMcpServer> all = [];
    private IReadOnlyDictionary<string, AcpMcpSignIn> signIns = new Dictionary<string, AcpMcpSignIn>();
    private bool busy, stale;
    private IDisposable? watch;

    /// <summary>False until the host has answered once.</summary>
    public bool Loaded { get; private set; }
    /// <summary>Whether a server can be added now: the list is known and no change runs.</summary>
    public bool Ready => Loaded && !busy;
    /// <summary>Why the last request failed; empty when it did not.</summary>
    public string Problem { get; private set; } = "";

    /// <summary>What the last sign-in ended with when no row says it; empty when there is nothing to say.</summary>
    public string Note { get; private set; } = "";

    /// <summary>Reads again when the host says a sign-in changed, since one ends in the browser or in a chat. For as long as the tab is shown.</summary>
    public void Watch() => watch ??= context.Subscribe(AcpContract.McpSignInsChanged, _ => Dispatcher.UIThread.Post(() =>
    {
        if (retired() || watch is null) return;
        // A change during a request is read after it.
        if (busy) stale = true;
        else Read();
    }));

    public void Unwatch()
    {
        watch?.Dispose();
        watch = null;
    }

    /// <summary>Asks the host for the servers.</summary>
    public void Read() => Run(() => context.RequestAsync(AcpContract.McpServers, new AcpMcpListParams(entry.Id)), "The servers could not be read: ");

    /// <summary>Opens the form that adds a server.</summary>
    public void Add() => _ = EditAsync(null);

    /// <summary>The servers that reach this agent, in the host's order.</summary>
    public static IEnumerable<AcpMcpServer> For(IEnumerable<AcpMcpServer> servers, string agentId) => servers.Where(server => server.Reaches(agentId));

    /// <summary>What a row says under the name: the command or URL, then the names (never the values) of its env and headers.</summary>
    public static string Describe(AcpMcpServer server)
    {
        var target = server.Transport == "stdio" ? string.Join(' ', new[] { server.Command }.Concat(server.Args)) : server.Url;
        var names = server.Transport == "stdio" ? server.Env.Keys : server.Headers.Keys;
        var label = server.Transport == "stdio" ? "Environment: " : "Headers: ";
        return names.Count() == 0 ? target : target + "\n" + label + string.Join(", ", names);
    }

    /// <summary>What the row says about a sign-in; null when nothing is known.</summary>
    public static string? SignInChip(string state) => state switch
    {
        AcpMcpSignIn.Needed => "Needs sign-in",
        AcpMcpSignIn.Waiting => "Waiting for your browser",
        AcpMcpSignIn.SignedIn => "Signed in",
        _ => null
    };

    private (string Label, Action Run, bool Enabled)? SignInAction(AcpMcpServer server, AcpMcpSignIn? known)
    {
        if (!AcpMcpRules.TakesSignIn(server)) return null;
        var name = new AcpMcpSignInParams(server.Name);
        return known?.State switch
        {
            AcpMcpSignIn.Waiting => ("Cancel sign-in", () => Change(() => context.RequestAsync(AcpContract.CancelMcpSignIn, name), "The sign-in could not be canceled: "), !busy),
            AcpMcpSignIn.SignedIn => ("Sign out", () => Change(() => context.RequestAsync(AcpContract.SignOutMcp, name), "Could not sign out: "), !busy),
            _ => AcpMcpSignInFlow.Here(context) ? ("Sign in…", () => _ = SignInAsync(server.Name), !busy) : null
        };
    }

    // Not a Run: the host reports the waiting sign-in at once, and its row then offers Cancel while the server is asked.
    private async Task SignInAsync(string name)
    {
        Say("");
        string text;
        try { text = await AcpMcpSignInFlow.StartAsync(context, name) ? "" : $"{name} asks for no sign-in."; }
        // The host keeps what went wrong with the server, and its row says it.
        catch (Exception error) when (error is not OperationCanceledException) { text = signIns.GetValueOrDefault(name)?.Message == error.Message ? "" : error.Message; }
        if (!retired()) Say(text);
    }

    private void Say(string text)
    {
        if (Note == text) return;
        Note = text;
        changed();
    }

    private void Take(AcpMcpServerList list)
    {
        // A chat may have started since the pane read its agents: the host's answer says which forms the agent took.
        if (list.Transports is { } taken && !taken.SequenceEqual(entry.McpTransports)) entry = entry with { McpTransports = taken };
        all = list.Servers;
        signIns = list.SignIns;
        Loaded = true;
    }

    /// <summary>One shared row for each server that reaches this agent.</summary>
    public IEnumerable<Control> Rows() => For(all, entry.Id).Select(server =>
    {
        var takes = AcpMcpRules.Takes(entry.McpTransports, server.Transport);
        var signIn = signIns.GetValueOrDefault(server.Name);
        string[] about =
        [
            takes ? "" : $"{entry.Name} takes no {server.Transport.ToUpperInvariant()} servers, so it does not get this one.",
            signIn?.Message ?? "",
            signIn?.State == AcpMcpSignIn.Needed && !AcpMcpSignInFlow.Here(context) ? AcpMcpSignInFlow.ElsewhereNote : ""
        ];
        return AgentCapabilities.Row(new AgentCapabilityItem
        {
            Id = server.Name,
            Name = server.Name,
            Scope = server.AgentId.Length == 0 ? "all agents" : "this agent",
            Enabled = server.Enabled,
            Chips = [(server.Transport == "stdio" ? "command" : server.Transport, RowPrefix + "Transport"), .. takes ? Array.Empty<(string, string)>() : [("not taken", RowPrefix + "NotTaken")],
                .. SignInChip(signIn?.State ?? "") is { } chip ? [(chip, RowPrefix + "SignInState")] : Array.Empty<(string, string)>()],
            Detail = Describe(server),
            Description = string.Join('\n', about.Where(line => line.Length > 0)),
            SignIn = SignInAction(server, signIn),
            Edit = ("Edit…", () => _ = EditAsync(server), !busy),
            Toggle = (AgentCapabilities.ToggleLabel(server.Enabled), () => Save(server with { Enabled = !server.Enabled }, server.Name), !busy),
            Remove = ("Remove…", () => _ = RemoveAsync(server), !busy)
        }, RowPrefix);
    });

    private void Save(AcpMcpServer server, string previous) =>
        Change(() => context.RequestAsync(AcpContract.SaveMcpServer, new AcpMcpSaveParams(server, previous)), "The server could not be saved: ");

    private async Task EditAsync(AcpMcpServer? server)
    {
        if (!Ready || TopLevel.GetTopLevel(view) is not Window owner) return;
        if (await AcpMcpDialog.ShowAsync(owner, entry, server, all) is { } changed) Save(changed, server?.Name ?? "");
    }

    private async Task RemoveAsync(AcpMcpServer server)
    {
        if (busy || TopLevel.GetTopLevel(view) is not Window owner) return;
        var who = server.AgentId.Length == 0 ? "every ACP agent" : entry.Name;
        if (!await AgentConfirm.ShowAsync(owner, "Remove an MCP server", $"Chats of {who} that start or reopen afterward will not get it.", [("Server", server.Name)], "Remove", "AcpMcpRemoveConfirm")) return;
        Change(() => context.RequestAsync(AcpContract.RemoveMcpServer, new AcpMcpRemoveParams(server.Name)), "The server could not be removed: ");
    }

    // What the user does next ends the line the last sign-in left; a list that is only read again keeps it.
    private void Change(Func<ValueTask<AcpMcpServerList>> request, string failure)
    {
        Note = "";
        Run(request, failure);
    }

    // One request at a time, off the UI thread; the answer is applied only while this tab is still shown.
    private void Run(Func<ValueTask<AcpMcpServerList>> request, string failure)
    {
        busy = true;
        if (Loaded) changed();
        _ = Task.Run(async () =>
        {
            AcpMcpServerList? read = null;
            string error = "";
            try { read = await request(); }
            catch (Exception exception) when (exception is not OperationCanceledException) { error = failure + exception.Message; }
            Dispatcher.UIThread.Post(() =>
            {
                if (retired()) return;
                busy = false;
                Problem = error;
                Take(read ?? new(all) { SignIns = signIns });
                changed();
                if (!stale) return;
                stale = false;
                Read();
            });
        });
    }
}