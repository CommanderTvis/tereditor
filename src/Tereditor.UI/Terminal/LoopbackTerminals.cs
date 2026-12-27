using Tereditor.Host.Abstractions;
using Tereditor.Host.Remote;

namespace Tereditor.UI.Terminal;

// The app's own terminal sessions, starting the host's loopback server before the first shell so every shell
// gets the MCP route. Starting it binds a socket, so it runs off the caller's thread. Every ITerminalService member is
// forwarded: one left to its interface default compiles and quietly loses its feature in the app.
public sealed class LoopbackTerminals(ITerminalService terminals, LoopbackServer loopback) : ITerminalService
{
    public async ValueTask<ITerminalSession> AttachAsync(TerminalAttachRequest request, CancellationToken cancellationToken = default)
    {
        await Task.Run(() => loopback.BaseUrl, cancellationToken);
        return await terminals.AttachAsync(request, cancellationToken);
    }

    public ValueTask<bool> IsBusyAsync(string sessionId, CancellationToken cancellationToken = default) => terminals.IsBusyAsync(sessionId, cancellationToken);
    // Without forwarding, the interface's empty default would hide every shell's prompt state.
    public ValueTask<TerminalShellStatus?> ShellStatusAsync(string sessionId, CancellationToken cancellationToken = default) => terminals.ShellStatusAsync(sessionId, cancellationToken);
    // Without forwarding, the interface's default would never report a local password prompt.
    public ValueTask<bool> IsPasswordInputAsync(string sessionId, CancellationToken cancellationToken = default) => terminals.IsPasswordInputAsync(sessionId, cancellationToken);
    // Without forwarding, the interface's empty default would silently disable every terminal file link.
    public ValueTask<IReadOnlyList<TerminalFileLink>> FindFileLinksAsync(string sessionId, string text, CancellationToken cancellationToken = default)
        => terminals.FindFileLinksAsync(sessionId, text, cancellationToken);
    // Without forwarding, the interface's throwing default would refuse every clipboard image pasted into a local terminal.
    public ValueTask<string> SaveClipboardImageAsync(string sessionId, ReadOnlyMemory<byte> png, CancellationToken cancellationToken = default)
        => terminals.SaveClipboardImageAsync(sessionId, png, cancellationToken);
    public ValueTask CloseAsync(string sessionId, CancellationToken cancellationToken = default) => terminals.CloseAsync(sessionId, cancellationToken);
}