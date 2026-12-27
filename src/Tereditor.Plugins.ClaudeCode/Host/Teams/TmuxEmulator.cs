using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.ClaudeCode.Host.Teams;

/// <summary>What one emulated tmux command prints and exits with; the shim writes <see cref="Out"/> and <see cref="Err"/> as they are.</summary>
public sealed record TmuxReply(int Exit, string Out, string Err)
{
    public static TmuxReply Ok(string output = "") => new(0, output, "");
    public static TmuxReply Fail(string error) => new(1, "", error + "\n");
}

/// <summary>A teammate pane: its tmux id, the terminal it maps to and what Claude Code told tmux about it.</summary>
public sealed class TmuxPane(int number, TmuxWindow window, TerminalRef terminal)
{
    public int Number { get; } = number;
    public string Id => "%" + Number.ToString(CultureInfo.InvariantCulture);
    public TmuxWindow Window { get; } = window;
    /// <summary>The tereditor terminal the pane's program runs in, once a respawn started one.</summary>
    public TerminalRef Terminal { get; } = terminal;
    public string Title { get; set; } = "";
    /// <summary>The color Claude Code gave the pane's border (a tmux color name such as blue), empty before it set one.</summary>
    public string Color { get; set; } = "";
    /// <summary>True once a program started in the pane's terminal; a placeholder (<c>cat</c>) pane has none.</summary>
    public bool Started { get; set; }
}

public sealed class TmuxWindow(int number, string name, TmuxSession session)
{
    public int Number { get; } = number;
    public string Id => "@" + Number.ToString(CultureInfo.InvariantCulture);
    public string Name { get; } = name;
    public TmuxSession Session { get; } = session;
    public List<TmuxPane> Panes { get; } = [];
}

public sealed class TmuxSession(int number, string name)
{
    public int Number { get; } = number;
    public string Name { get; } = name;
    public List<TmuxWindow> Windows { get; } = [];
}

/// <summary>Starts, writes to and closes the terminal behind a teammate pane. The host's terminal service in the app; a fake in the checks.</summary>
public interface ITeammateTerminals
{
    /// <summary>Starts the pane's terminal running <paramref name="program"/> (a POSIX shell command line).</summary>
    ValueTask StartAsync(TmuxTeam team, TmuxPane pane, string program, CancellationToken cancellationToken);
    /// <summary>Ends the pane's terminal; a pane that never started has none.</summary>
    ValueTask CloseAsync(TmuxTeam team, TmuxPane pane, CancellationToken cancellationToken);
    /// <summary>Types into the pane's terminal as keys would (<c>send-keys</c>).</summary>
    void Write(TmuxTeam team, TmuxPane pane, string text);
    /// <summary>The team's panes, titles or states changed: the UI shows them as the lead's companions.</summary>
    void Changed(TmuxTeam team);
}

/// <summary>
/// One tmux server as Claude Code sees it from one lead terminal: the server named by <c>-L</c> (or <c>-S</c>), its sessions,
/// windows and panes. Pane, window and session numbers only grow, as in tmux, so an id stored in a team file never names a
/// newer pane.
/// </summary>
public sealed class TmuxTeam(TerminalRef lead, string server)
{
    public TerminalRef Lead { get; } = lead;
    public string Server { get; } = server;
    public List<TmuxSession> Sessions { get; } = [];
    internal int NextPane, NextWindow, NextSession;
    internal readonly SemaphoreSlim Gate = new(1, 1);

    public IEnumerable<TmuxPane> Panes => Sessions.SelectMany(session => session.Windows).SelectMany(window => window.Panes);
}

/// <summary>
/// Answers the tmux commands Claude Code's agent teams run the way tmux 3.4 answers them, byte for byte where Claude Code
/// reads the reply. A pane is a tereditor terminal that starts when Claude Code respawns its <c>cat</c> placeholder with the
/// teammate's command. Commands this emulator does not know fail as tmux fails them ("unknown command: X", exit 1), so a CLI
/// that starts sending a new one shows up at once. Teams live in memory: a host restart loses them.
/// </summary>
/// <remarks>
/// Traced from 2.1.335 with a logging tmux in front of tmux 3.4, and unchanged in 2.1.353 and 2.1.355 (Linux). Per server:
/// <c>-V</c>, <c>has-session</c> (exit 1), <c>new-session -d -P -F #{pane_id} -- cat</c>. Per teammate: <c>list-panes</c>,
/// <c>set-option</c> and <c>select-pane -T</c> for its looks, <c>set-option remain-on-exit failed</c>,
/// <c>respawn-pane -k -t %0 -- "cd … &amp;&amp; env … claude --agent-id …"</c>, and <c>kill-pane</c> when it is done. A second one
/// first sends <c>list-windows</c>, <c>split-window</c> and <c>select-layout tiled</c>. Only read in the CLI's code, never
/// traced: <c>show-options -Av default-shell</c>, <c>new-window</c>, <c>resize-pane</c>.
/// Replies are those for a UTF-8 client; for another one tmux turns a tab or a non-ASCII letter into <c>_</c>.
/// </remarks>
public sealed partial class TmuxEmulator(ITeammateTerminals terminals, Action<string>? log = null)
{
    public const string Version = "tmux 3.4";

    /// <summary>The shell tmux would run a single-string command with; tmux reports the user's <c>SHELL</c>, the emulator a fixed one.</summary>
    public const string DefaultShell = "/bin/sh";

    private readonly Dictionary<(TerminalRef Lead, string Server), TmuxTeam> teams = [];
    private readonly Lock teamsGate = new();

    /// <summary>Every command the emulator answers; the version-drift check compares the CLI's own list with it.</summary>
    public static readonly IReadOnlySet<string> Commands = new HashSet<string>(StringComparer.Ordinal)
    {
        "has-session", "has", "new-session", "new", "new-window", "neww", "list-windows", "lsw", "list-panes", "lsp",
        "split-window", "splitw", "respawn-pane", "respawnp", "kill-pane", "killp", "kill-session", "kill-server",
        "select-pane", "selectp", "select-layout", "selectl", "resize-pane", "resizep", "set-option", "set",
        "set-window-option", "setw", "show-options", "show", "display-message", "display", "send-keys", "send",
        "capture-pane", "capturep", "refresh-client", "set-hook", "last-pane", "source-file", "wait-for"
    };

    /// <summary>Commands tmux has that teams never send; the drift check accepts them in the CLI (worktree sessions use them) without emulating them.</summary>
    public static readonly IReadOnlySet<string> KnownNotEmulated = new HashSet<string>(StringComparer.Ordinal)
    {
        "attach-session", "attach", "switch-client", "detach-client", "list-sessions", "ls", "show-environment", "pipe-pane", "list-commands"
    };

    /// <summary>The teams of a lead terminal (one per tmux server it addressed).</summary>
    public IReadOnlyList<TmuxTeam> TeamsOf(TerminalRef lead)
    {
        lock (teamsGate) return [.. teams.Values.Where(team => team.Lead == lead)];
    }

    /// <summary>Every team, for the UI's snapshot.</summary>
    public IReadOnlyList<TmuxTeam> Teams()
    {
        lock (teamsGate) return [.. teams.Values];
    }

    /// <summary>The team a teammate terminal belongs to, with its pane.</summary>
    public (TmuxTeam Team, TmuxPane Pane)? Owner(TerminalRef teammate)
    {
        foreach (var team in Teams())
            if (team.Panes.FirstOrDefault(pane => pane.Terminal == teammate) is { } pane) return (team, pane);
        return null;
    }

    /// <summary>The lead terminal closed: every teammate it started ends with it.</summary>
    public async ValueTask ForgetLeadAsync(TerminalRef lead, CancellationToken cancellationToken = default)
    {
        List<TmuxTeam> gone;
        lock (teamsGate)
        {
            gone = [.. teams.Values.Where(team => team.Lead == lead)];
            foreach (var team in gone) teams.Remove((team.Lead, team.Server));
        }
        foreach (var team in gone)
        {
            foreach (var pane in team.Panes.ToArray()) await terminals.CloseAsync(team, pane, cancellationToken);
            team.Sessions.Clear();
            terminals.Changed(team);
        }
    }

    /// <summary>A teammate terminal went away by itself (its tab closed): its pane goes with it, as when its process ends and tmux removes the pane.</summary>
    public async ValueTask ForgetTeammateAsync(TerminalRef teammate, CancellationToken cancellationToken = default)
    {
        if (Owner(teammate) is not { } found) return;
        var (team, pane) = found;
        // A pane the emulator is closing itself (kill-pane) is already marked; its team's gate is held by that command.
        if (!pane.Started) return;
        await team.Gate.WaitAsync(cancellationToken);
        try { RemovePane(team, pane); }
        finally { team.Gate.Release(); }
        terminals.Changed(team);
    }

    /// <summary>Runs one tmux invocation, <paramref name="argv"/> without the program name, for the lead terminal that ran it.</summary>
    public async ValueTask<TmuxReply> RunAsync(TerminalRef lead, IReadOnlyList<string> argv, CancellationToken cancellationToken = default)
    {
        var server = "default";
        var index = 0;
        // Global options come before the command; -L and -S name the server, -f a config file, the rest take no value.
        while (index < argv.Count && argv[index].StartsWith('-') && argv[index].Length > 1)
        {
            var option = argv[index];
            if (option is "-V") return TmuxReply.Ok(Version + "\n");
            if (option is "-L" or "-S" or "-f" or "-c" or "-T")
            {
                if (index + 1 >= argv.Count) return Usage();
                if (option is "-L") server = argv[index + 1];
                else if (option is "-S") server = "socket:" + argv[index + 1];
                index += 2;
                continue;
            }
            if (option.Length == 2 && "2CDlNquv".Contains(option[1], StringComparison.Ordinal)) { index++; continue; }
            return Usage();
        }
        if (index >= argv.Count) return TmuxReply.Fail("tereditor emulates tmux for Claude Code teammates only; no interactive tmux here");
        var command = argv[index];
        var args = argv.Skip(index + 1).ToArray();
        TmuxTeam team;
        lock (teamsGate)
        {
            if (!teams.TryGetValue((lead, server), out team!)) teams[(lead, server)] = team = new TmuxTeam(lead, server);
        }
        if (!Commands.Contains(command))
        {
            log?.Invoke($"tmux shim: unknown command {command} from Claude Code; the reply is tmux's own failure");
            return TmuxReply.Fail("unknown command: " + command);
        }
        await team.Gate.WaitAsync(cancellationToken);
        TmuxReply reply;
        bool changed;
        try
        {
            var before = Shape(team);
            reply = await DispatchAsync(team, command, args, cancellationToken);
            changed = before != Shape(team);
        }
        finally { team.Gate.Release(); }
        if (changed) terminals.Changed(team);
        return reply;
    }

    private static string Shape(TmuxTeam team) =>
        string.Join('\n', team.Panes.Select(pane => $"{pane.Id}\t{pane.Title}\t{pane.Color}\t{pane.Started}"));

    private static TmuxReply Usage() => new(1, "", "usage: tmux [-2CDlNuVv] [-c shell-command] [-f file] [-L socket-name]\n            [-S socket-path] [-T features] [command [flags]]\n");

    private async ValueTask<TmuxReply> DispatchAsync(TmuxTeam team, string command, string[] args, CancellationToken cancellationToken)
    {
        switch (command)
        {
            case "has-session" or "has":
                {
                    var parsed = Parse(args, "t", "");
                    if (Value(parsed, "t") is { } target && FindSession(team, target) is null)
                        return team.Sessions.Count == 0 ? NoServer(team) : TmuxReply.Fail("can't find session: " + target);
                    return team.Sessions.Count == 0 ? NoServer(team) : TmuxReply.Ok();
                }
            case "new-session" or "new":
                {
                    var parsed = Parse(args, "scnxyFtAe", "dPDEX");
                    var name = Value(parsed, "s") ?? team.NextSession.ToString(CultureInfo.InvariantCulture);
                    if (FindSession(team, name) is not null) return TmuxReply.Fail("duplicate session: " + name);
                    var session = new TmuxSession(team.NextSession++, name);
                    team.Sessions.Add(session);
                    var pane = AddPane(team, AddWindow(team, session, Value(parsed, "n") ?? "cat"), null);
                    return Printed(parsed, pane, "#{session_name}:");
                }
            case "new-window" or "neww":
                {
                    var parsed = Parse(args, "tncFe", "dPakS");
                    if (Session(team, Value(parsed, "t")) is not { } session) return MissingSession(team, Value(parsed, "t"));
                    var pane = AddPane(team, AddWindow(team, session, Value(parsed, "n") ?? "cat"), null);
                    return Printed(parsed, pane, "#{session_name}:#{window_index}.#{pane_index}");
                }
            case "list-windows" or "lsw":
                {
                    var parsed = Parse(args, "tFf", "a");
                    if (Session(team, Value(parsed, "t")) is not { } session) return MissingSession(team, Value(parsed, "t"));
                    var format = Value(parsed, "F") ?? "#{window_index}: #{window_name} (#{window_panes} panes)";
                    return TmuxReply.Ok(string.Concat(session.Windows.Where(window => window.Panes.Count > 0).Select(window => Format(format, window.Panes[0]) + "\n")));
                }
            case "list-panes" or "lsp":
                {
                    var parsed = Parse(args, "tFf", "as");
                    var target = Value(parsed, "t");
                    IEnumerable<TmuxPane> panes;
                    if (parsed.Flags.Contains('a')) panes = team.Panes;
                    else if (target is null) panes = Current(team)?.Window.Panes ?? [];
                    else if (Window(team, target) is { } window) panes = parsed.Flags.Contains('s') ? window.Session.Windows.SelectMany(each => each.Panes) : window.Panes;
                    else return team.Sessions.Count == 0 ? NoServer(team) : TmuxReply.Fail("can't find window: " + target);
                    var format = Value(parsed, "F") ?? "#{pane_index}: [80x24] #{pane_id}";
                    return TmuxReply.Ok(string.Concat(panes.ToArray().Select(pane => Format(format, pane) + "\n")));
                }
            case "split-window" or "splitw":
                {
                    var parsed = Parse(args, "tlcFep", "dPhvbfIZ");
                    if (Pane(team, Value(parsed, "t")) is not { } target) return MissingPane(team, Value(parsed, "t"));
                    var pane = AddPane(team, target.Window, target);
                    return Printed(parsed, pane, "#{session_name}:#{window_index}.#{pane_index}");
                }
            case "respawn-pane" or "respawnp":
                {
                    var parsed = Parse(args, "tce", "k");
                    if (Pane(team, Value(parsed, "t")) is not { } pane) return MissingPane(team, Value(parsed, "t"));
                    if (pane.Started && !parsed.Flags.Contains('k')) return TmuxReply.Fail($"respawn pane failed: pane {pane.Id} still active");
                    var program = ShellCommand(parsed.Positional);
                    if (program.Length == 0) return TmuxReply.Ok();
                    if (parsed.Values.GetValueOrDefault('e') is { Count: > 0 } variables) program = "env " + string.Join(' ', variables.Select(Quote)) + " " + program;
                    if (Value(parsed, "c") is { } directory) program = "cd " + Quote(directory) + " && " + program;
                    if (pane.Started) await terminals.CloseAsync(team, pane, cancellationToken);
                    pane.Started = true;
                    try { await terminals.StartAsync(team, pane, program, cancellationToken); }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        pane.Started = false;
                        return TmuxReply.Fail($"respawn pane failed: {error.Message}");
                    }
                    return TmuxReply.Ok();
                }
            case "kill-pane" or "killp":
                {
                    var parsed = Parse(args, "t", "a");
                    if (Pane(team, Value(parsed, "t")) is not { } pane) return MissingPane(team, Value(parsed, "t"));
                    var victims = parsed.Flags.Contains('a') ? pane.Window.Panes.Where(other => other != pane).ToArray() : [pane];
                    foreach (var victim in victims)
                    {
                        await terminals.CloseAsync(team, victim, cancellationToken);
                        RemovePane(team, victim);
                    }
                    return TmuxReply.Ok();
                }
            case "kill-session":
                {
                    var parsed = Parse(args, "t", "aC");
                    if (Session(team, Value(parsed, "t")) is not { } session) return MissingSession(team, Value(parsed, "t"));
                    foreach (var pane in session.Windows.SelectMany(window => window.Panes).ToArray())
                    {
                        await terminals.CloseAsync(team, pane, cancellationToken);
                        RemovePane(team, pane);
                    }
                    team.Sessions.Remove(session);
                    return TmuxReply.Ok();
                }
            case "kill-server":
                {
                    foreach (var pane in team.Panes.ToArray()) await terminals.CloseAsync(team, pane, cancellationToken);
                    team.Sessions.Clear();
                    return TmuxReply.Ok();
                }
            case "select-pane" or "selectp":
                {
                    var parsed = Parse(args, "tTP", "DdegLlMmRUZ");
                    if (Pane(team, Value(parsed, "t")) is not { } pane) return MissingPane(team, Value(parsed, "t"));
                    if (Value(parsed, "T") is { } title) pane.Title = title;
                    return TmuxReply.Ok();
                }
            case "set-option" or "set" or "set-window-option" or "setw":
                {
                    var parsed = Parse(args, "t", "aFgopqsuUw");
                    if (Value(parsed, "t") is { } target && Target(team, target) is null)
                        return target.StartsWith('%') ? MissingPane(team, target) : MissingWindow(team, target);
                    if (parsed.Positional.Count == 0) return TmuxReply.Fail($"command {command}: too few arguments (need at least 1)");
                    // Claude Code colors a pane's border with the teammate's color; the companion uses it.
                    if (parsed.Positional[0] == "pane-border-style" && parsed.Positional.Count > 1 && Value(parsed, "t") is { } paneTarget && Pane(team, paneTarget) is { } colored)
                        colored.Color = parsed.Positional[1].StartsWith("fg=", StringComparison.Ordinal) ? parsed.Positional[1][3..] : parsed.Positional[1];
                    return TmuxReply.Ok();
                }
            case "show-options" or "show":
                {
                    var parsed = Parse(args, "t", "AgHpqsvw");
                    if (Value(parsed, "t") is { } target && Target(team, target) is null)
                        return target.StartsWith('%') ? MissingPane(team, target) : MissingWindow(team, target);
                    var name = parsed.Positional.Count > 0 ? parsed.Positional[^1] : "";
                    if (!ShownOptions.TryGetValue(name, out var value))
                        return parsed.Flags.Contains('q') ? TmuxReply.Ok() : TmuxReply.Fail("invalid option: " + name);
                    return TmuxReply.Ok((parsed.Flags.Contains('v') ? value : name + " " + value) + "\n");
                }
            case "display-message" or "display":
                {
                    var parsed = Parse(args, "tFcd", "aINpv");
                    var target = Value(parsed, "t");
                    var pane = target is null ? Current(team) : Pane(team, target);
                    if (pane is null)
                        return target is null ? team.Sessions.Count == 0 ? NoServer(team) : TmuxReply.Fail("no current client") : MissingPane(team, target);
                    var format = Value(parsed, "F") ?? (parsed.Positional.Count > 0 ? string.Join(' ', parsed.Positional) : "");
                    return parsed.Flags.Contains('p') ? TmuxReply.Ok(Format(format, pane) + "\n") : TmuxReply.Ok();
                }
            case "send-keys" or "send":
                {
                    var parsed = Parse(args, "tN", "FHKlMRX");
                    if (Pane(team, Value(parsed, "t")) is not { } pane) return MissingPane(team, Value(parsed, "t"));
                    var text = Keys(parsed.Positional, parsed.Flags.Contains('l'));
                    if (text.Length > 0 && pane.Started) terminals.Write(team, pane, text);
                    return TmuxReply.Ok();
                }
            case "capture-pane" or "capturep":
                {
                    var parsed = Parse(args, "tSEb", "aCeJNpPqT");
                    if (Pane(team, Value(parsed, "t")) is null) return MissingPane(team, Value(parsed, "t"));
                    // The host keeps no text of a pane's screen; an empty capture is what a fresh pane gives.
                    return TmuxReply.Ok(parsed.Flags.Contains('p') ? "\n" : "");
                }
            case "select-layout" or "selectl" or "resize-pane" or "resizep" or "last-pane":
                {
                    var parsed = Parse(args, "txyl", "DLRUEMnopZT");
                    if (Value(parsed, "t") is { } target && Target(team, target) is null)
                        return target.StartsWith('%') ? MissingPane(team, target) : MissingWindow(team, target);
                    return TmuxReply.Ok();
                }
            default:
                // refresh-client, set-hook, source-file, wait-for: nothing to keep.
                return TmuxReply.Ok();
        }
    }

    // tmux's show-options answers for the options Claude Code asks about; default-shell decides how a single-string command runs.
    private static readonly Dictionary<string, string> ShownOptions = new(StringComparer.Ordinal)
    {
        ["default-shell"] = DefaultShell,
        ["focus-events"] = "off",
        ["extended-keys"] = "off",
        ["remain-on-exit"] = "off",
        ["allow-passthrough"] = "off"
    };

    private static TmuxReply NoServer(TmuxTeam team) => TmuxReply.Fail($"no server running on {ServerPath(team.Server)}");

    private static string ServerPath(string server) => server.StartsWith("socket:", StringComparison.Ordinal) ? server[7..] : "tereditor/" + server;

    private static TmuxReply MissingSession(TmuxTeam team, string? target) =>
        team.Sessions.Count == 0 ? NoServer(team) : TmuxReply.Fail("can't find session: " + (target ?? ""));

    private static TmuxReply MissingWindow(TmuxTeam team, string? target) =>
        team.Sessions.Count == 0 ? NoServer(team) : TmuxReply.Fail("can't find window: " + (target ?? ""));

    private static TmuxReply MissingPane(TmuxTeam team, string? target) =>
        team.Sessions.Count == 0 ? NoServer(team) : target is null ? TmuxReply.Fail("no current target") : TmuxReply.Fail("can't find pane: " + target);

    private static TmuxReply Printed(ParsedArgs parsed, TmuxPane pane, string defaultFormat) =>
        parsed.Flags.Contains('P') ? TmuxReply.Ok(Format(Value(parsed, "F") ?? defaultFormat, pane) + "\n") : TmuxReply.Ok();

    private static TmuxWindow AddWindow(TmuxTeam team, TmuxSession session, string name)
    {
        var window = new TmuxWindow(team.NextWindow++, name, session);
        session.Windows.Add(window);
        return window;
    }

    // A pane's terminal key is stable for the lead, the server and the pane number, and never reused.
    private static TmuxPane AddPane(TmuxTeam team, TmuxWindow window, TmuxPane? after)
    {
        var number = team.NextPane++;
        var key = TeammateKey(team, number);
        var pane = new TmuxPane(number, window, new TerminalRef(team.Lead.WorkspaceId, key));
        var at = after is null ? window.Panes.Count : window.Panes.IndexOf(after) + 1;
        window.Panes.Insert(at, pane);
        return pane;
    }

    /// <summary>The terminal tab key of a teammate pane: derived from the lead's key and the server, so two leads never share one.</summary>
    public static string TeammateKey(TmuxTeam team, int paneNumber)
    {
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(team.Lead.TabKey + "\n" + team.Server)).AsSpan(0, 6));
        return $"terminal:teammate-{hash}-{paneNumber.ToString(CultureInfo.InvariantCulture)}";
    }

    private static void RemovePane(TmuxTeam team, TmuxPane pane)
    {
        var window = pane.Window;
        window.Panes.Remove(pane);
        if (window.Panes.Count > 0) return;
        window.Session.Windows.Remove(window);
        if (window.Session.Windows.Count == 0) team.Sessions.Remove(window.Session);
    }

    private static TmuxSession? FindSession(TmuxTeam team, string name) =>
        team.Sessions.FirstOrDefault(session => session.Name == name || "$" + session.Number.ToString(CultureInfo.InvariantCulture) == name);

    private static TmuxPane? Current(TmuxTeam team) => team.Panes.LastOrDefault();

    private static TmuxSession? Session(TmuxTeam team, string? target)
    {
        if (target is null) return team.Sessions.LastOrDefault();
        var name = target.Split(':')[0];
        return FindSession(team, name) ?? Window(team, target)?.Session;
    }

    private static TmuxWindow? Window(TmuxTeam team, string target)
    {
        if (target.StartsWith('%')) return Pane(team, target)?.Window;
        var windows = team.Sessions.SelectMany(session => session.Windows);
        if (target.StartsWith('@')) return windows.FirstOrDefault(window => window.Id == target);
        var colon = target.IndexOf(':');
        var session = FindSession(team, colon < 0 ? target : target[..colon]);
        if (session is null) return null;
        if (colon < 0 || colon == target.Length - 1) return session.Windows.LastOrDefault();
        var name = target[(colon + 1)..].Split('.')[0];
        return session.Windows.FirstOrDefault(window => window.Name == name || window.Number.ToString(CultureInfo.InvariantCulture) == name || window.Id == name);
    }

    private static TmuxPane? Pane(TmuxTeam team, string? target)
    {
        if (target is null) return Current(team);
        if (target.StartsWith('%')) return team.Panes.FirstOrDefault(pane => pane.Id == target);
        var window = Window(team, target);
        var dot = target.LastIndexOf('.');
        if (window is not null && dot > target.IndexOf(':') && int.TryParse(target[(dot + 1)..], CultureInfo.InvariantCulture, out var index))
            return index >= 0 && index < window.Panes.Count ? window.Panes[index] : null;
        return window?.Panes.LastOrDefault();
    }

    private static object? Target(TmuxTeam team, string target) => target.StartsWith('%') ? Pane(team, target) : Window(team, target);

    [GeneratedRegex(@"#\{([A-Za-z0-9_@-]+)\}")]
    private static partial Regex FormatVariable();

    /// <summary>Expands tmux <c>#{name}</c> variables for a pane; names tmux does not know expand to nothing, as in tmux.</summary>
    public static string Format(string format, TmuxPane pane) => FormatVariable().Replace(format, match => match.Groups[1].Value switch
    {
        "pane_id" => pane.Id,
        "pane_index" => pane.Window.Panes.IndexOf(pane).ToString(CultureInfo.InvariantCulture),
        "pane_title" => pane.Title,
        "pane_active" => pane.Window.Panes.LastOrDefault() == pane ? "1" : "0",
        "pane_dead" => "0",
        "pane_width" => "80",
        "pane_height" => "24",
        "pane_top" or "pane_left" => "0",
        "window_id" => pane.Window.Id,
        "window_index" => pane.Window.Number.ToString(CultureInfo.InvariantCulture),
        "window_name" => pane.Window.Name,
        "window_panes" => pane.Window.Panes.Count.ToString(CultureInfo.InvariantCulture),
        "window_active" => "1",
        "session_name" => pane.Window.Session.Name,
        "session_id" => "$" + pane.Window.Session.Number.ToString(CultureInfo.InvariantCulture),
        "status" => "on",
        "focus-events" or "allow-passthrough" => "off",
        _ => ""
    });

    /// <summary>The command a respawn or split names, as one POSIX command line: <c>sh -c CMD</c> unwrapped, one word as given, several words quoted.</summary>
    public static string ShellCommand(IReadOnlyList<string> words) => words switch
    {
        [] => "",
        [var single] => single,
        [var shell, "-c", var command] when shell.EndsWith("sh", StringComparison.Ordinal) => command,
        _ => string.Join(' ', words.Select(Quote))
    };

    public static string Quote(string word) =>
        word.Length > 0 && word.All(c => char.IsAsciiLetterOrDigit(c) || "-_./=:@%+,".Contains(c, StringComparison.Ordinal)) ? word : "'" + word.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>What <c>send-keys</c> types: with <c>-l</c> the words as they are, else tmux key names (Enter, C-c…) translated and other words as text.</summary>
    public static string Keys(IReadOnlyList<string> words, bool literal)
    {
        if (literal) return string.Concat(words);
        var text = new StringBuilder();
        foreach (var word in words)
            text.Append(word switch
            {
                "Enter" or "C-m" or "KPEnter" => "\r",
                "Tab" or "C-i" => "\t",
                "Space" => " ",
                "BSpace" => "\x7f",
                "Escape" or "C-[" => "\x1b",
                "Up" => "\x1b[A",
                "Down" => "\x1b[B",
                "Right" => "\x1b[C",
                "Left" => "\x1b[D",
                ['C', '-', var letter] when char.IsAsciiLetter(letter) => ((char)(char.ToLowerInvariant(letter) - 'a' + 1)).ToString(),
                _ => word
            });
        return text.ToString();
    }

    private sealed record ParsedArgs(HashSet<char> Flags, Dictionary<char, List<string>> Values, List<string> Positional);

    private static string? Value(ParsedArgs parsed, string option) => parsed.Values.GetValueOrDefault(option[0]) is { Count: > 0 } values ? values[^1] : null;

    // getopt as tmux uses it: flags may be grouped (-gv), an option that takes a value takes the rest of its word or the next
    // word, "--" ends options and the first word that is not an option starts the arguments.
    private static ParsedArgs Parse(IReadOnlyList<string> args, string withValue, string flags)
    {
        var parsed = new ParsedArgs([], [], []);
        var index = 0;
        for (; index < args.Count; index++)
        {
            var word = args[index];
            if (word == "--") { index++; break; }
            if (word.Length < 2 || word[0] != '-') break;
            for (var at = 1; at < word.Length; at++)
            {
                var option = word[at];
                if (withValue.Contains(option, StringComparison.Ordinal))
                {
                    var value = at + 1 < word.Length ? word[(at + 1)..] : index + 1 < args.Count ? args[++index] : "";
                    if (!parsed.Values.TryGetValue(option, out var list)) parsed.Values[option] = list = [];
                    list.Add(value);
                    break;
                }
                parsed.Flags.Add(option);
            }
        }
        for (; index < args.Count; index++) parsed.Positional.Add(args[index]);
        return parsed;
    }
}