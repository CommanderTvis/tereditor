using Avalonia.Controls;

using Tereditor.Host.Abstractions;

namespace Tereditor.UI.Terminal;

// SessionId names the host session a tab shows; ClientId names the window showing it.
public sealed record TerminalLaunch(string WorkspaceRoot, string SessionId, string ClipboardDirectory, string ClientId)
{
    public Func<Ghostty.Avalonia.TerminalLink, Task>? OpenFileLink { get; init; }
    public Func<string, CancellationToken, Task<IReadOnlyList<Ghostty.Avalonia.TerminalLink>>>? ResolveCommitLinks { get; init; }
    // The tab's layout id; with the workspace root it is the TerminalRef plugins see.
    public string TabKey { get; init; } = "";
    // Attach only when no other client holds the session; a tab created here, or taken over, attaches plainly. Showing a tab must
    // never take or resize a terminal: a phone that opens a workspace would resize the one a desktop is using.
    public bool Yield { get; init; }
    // The body is wanted for a terminal another client holds, so it is the renderer that can watch one.
    public bool Watch { get; init; }
    // A command the shell runs as its program when this attach starts the session (a launched agent); cleared once
    // the session has started, so a later restart of the tab opens a plain shell.
    public string? Program { get; init; }
    // A new shell starts in the working directory this session's shell reported (the terminal it was opened from).
    public string? DirectoryFrom { get; init; }

    // A tab's session is the same for every window and client of the host, so each reaches the same shell.
    public static string SessionFor(string workspaceRoot, string tabId) => TerminalTab.SessionFor(workspaceRoot, tabId);
}

// One attachment to a host terminal session and the control that presents it. Disposing detaches
// without ending the shell.
public interface ITerminalBackend : IDisposable
{
    Control View { get; }
    // Faults when the shell cannot start.
    Task Started { get; }
    // The shell's exit code; faults with a start failure reported only after launch or a lost connection.
    Task<int> Exited { get; }
    // Completes when another window or client took the session over.
    Task Detached { get; }
    // True when Detached completed because a yielding attach found the session held by another client.
    bool Yielded { get; }
    // Known once Started completes: the view shows a terminal another client holds, live and read-only.
    bool Watching { get; }
    ValueTask<bool> IsBusyAsync();
    // The host's reading of the shell's integration: whether it waits at a prompt or runs a command, its directory, and the
    // recent commands with their exit codes. Null without a report.
    ValueTask<TerminalShellStatus?> ShellStatusAsync() => ValueTask.FromResult<TerminalShellStatus?>(null);
    // True while the program in the shell reads a password with echo off; false once exited, detached or watching.
    ValueTask<bool> IsPasswordInputAsync() => ValueTask.FromResult(false);
    // Ends the host session, as closing its tab does.
    ValueTask CloseAsync();
    void FocusTerminal();
    // Types into the shell as a user would; plugin accessories write through it.
    void Write(string data);
    // Pastes text as the clipboard would: bracketed when the program asked for it, so it never runs. Renderers that do not
    // track that mode type it, so callers send no line break.
    void Paste(string text) => Write(text);
    // The screen and scrollback as plain text.
    string ReadScreen();
    // The visible screen with faint cells (an agent's placeholder or suggestion) blanked. Renderers that cannot see
    // cell styling answer with the plain text, so callers still match known placeholder wording.
    string ReadScreen(bool omitFaint) => ReadScreen();
    // Agent Shift+Enter fallback; negotiated keyboard protocols remain the renderer's own.
    void SetAgentNewline(bool enabled);
    // Points added to the renderer's base font size for this view alone; the renderer refits its grid, and the PTY
    // follows only where this client sizes it. Renderers without a font size ignore it.
    void SetFontSizeOffset(double points) { }
    // Items the Skia renderer appends to its touch clipboard menu, built when the menu opens.
    void SetMenuExtras(Func<IEnumerable<Control>>? items) { }
}

public delegate ITerminalBackend TerminalFactory(TerminalLaunch launch);

public sealed class TerminalStartException(string message) : IOException(message);

// Ghostty's texture composed by Avalonia, or libghostty-vt cells drawn with Skia. Every platform but macOS has only Skia, and
// only Skia watches: the Metal renderers size the shell to their own surface.
public static class TerminalRenderers
{
    public const string Texture = "texture";
    public const string Skia = "skia";
}

public static class TerminalBackends
{
    public static ITerminalBackend Unavailable(string reason) => throw new TerminalStartException(reason);

    private static bool Skia(Func<string>? renderer, TerminalLaunch launch) =>
        launch is { Yield: true, Watch: true } || !OperatingSystem.IsMacOS() || renderer?.Invoke() == TerminalRenderers.Skia;

    // This overload has no endpoint or relay factory: both renderers call the supplied host directly.
    public static TerminalFactory Ghostty(ITerminalService terminals, Func<string>? renderer = null) => launch =>
    {
        if (Skia(renderer, launch)) return new SkiaTerminal(launch, terminals);
        if (!OperatingSystem.IsMacOS()) return Unavailable("Embedded terminals currently require macOS.");
        return new DirectGhosttyTerminal(launch, terminals);
    };

    public static TerminalFactory Ghostty(RemoteTerminalConnection connection, Func<string>? renderer = null) => launch =>
    {
        if (Skia(renderer, launch)) return new SkiaTerminal(launch, connection.Terminals);
        if (!OperatingSystem.IsMacOS()) return Unavailable("Embedded terminals currently require macOS.");
        return new GhosttyTerminal(launch, Task.FromResult(connection));
    };
}