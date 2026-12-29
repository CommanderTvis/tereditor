using System.Runtime.Versioning;

using Tereditor.Host.Abstractions;

namespace Tereditor.UI.Terminal;

/// <summary>
/// Terminals drawn by Ghostty's Metal renderer, for checks and benchmarks only. The app must not call this: every terminal it
/// starts is <see cref="TerminalBackends.Ghostty"/>, because the Metal surfaces cost more RAM. A watching attach is still Skia:
/// the Metal renderers size the shell to their own surface.
/// </summary>
[SupportedOSPlatform("macos")]
internal static class MetalTerminals
{
    /// <summary>Output goes straight into Ghostty's parser and input to the session, with no relay.</summary>
    internal static TerminalFactory Direct(ITerminalService terminals) => launch =>
        launch is { Yield: true, Watch: true } ? new SkiaTerminal(launch, terminals) : new DirectGhosttyTerminal(launch, terminals);

    /// <summary>Ghostty's child is the <see cref="TerminalRelay"/>, run by the calling process's own executable.</summary>
    internal static TerminalFactory Relayed(RemoteTerminalConnection connection) => launch =>
        launch is { Yield: true, Watch: true } ? new SkiaTerminal(launch, connection.Terminals) : new GhosttyTerminal(launch, Task.FromResult(connection));
}