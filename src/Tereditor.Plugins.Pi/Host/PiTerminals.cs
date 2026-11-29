using Tereditor.Plugins.Agent.Host;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Pi.Host;

/// <summary>
/// The host's side of Pi in a terminal (Settings › Pi › Presentation: Terminal): the facts a launch line needs, the process poll that marks a
/// terminal as Pi's, and the revive line of such a tab. None of it reads the presentation setting, so changing it leaves open tabs alone.
/// </summary>
internal static class PiTerminals
{
    /// <summary>Why a host whose Pi runs in the browser tab offers no terminal mode.</summary>
    public const string NoTerminalInTab = "Pi runs inside this browser tab, and a browser tab has no terminal for it. Here Pi always opens as a chat.";

    /// <summary>The extension file a terminal launch loads; the path only, it reads no disk.</summary>
    public static string ExtensionPath(string directory) => Path.Combine(directory, "tereditor-mcp.mjs");

    /// <summary>
    /// <paramref name="status"/> with what a terminal launch needs: the extension file (written when missing), the pinned Pi's program (written for
    /// the Bun that is already there, never downloaded) and, when Pi runs in the browser tab, why there is no terminal.
    /// </summary>
    public static async Task<PiStatus> WithTerminalAsync(PiStatus status, PiSettings settings, PiManaged managed, Func<string, CancellationToken, Task<RuntimeResolution>> findBun,
        string extensionDirectory, Action<string> warn, CancellationToken cancellationToken = default)
    {
        if (PiLinks.InTab is not null) return status with { NoTerminal = NoTerminalInTab, LaunchCommand = "", McpExtension = "" };
        var extension = "";
        try { extension = PiMcpExtension.Ensure(extensionDirectory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { warn("the Pi terminal gets no tereditor tools: " + error.Message); }
        var program = "";
        if (settings.Source == PiSources.Managed)
        {
            try
            {
                var bun = await findBun(managed.Root, cancellationToken);
                program = managed.WriteShim(bun.Available ? bun : null);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { warn("the pinned Pi's program was not written: " + error.Message); }
        }
        return status with { NoTerminal = "", LaunchCommand = program, McpExtension = extension };
    }

    /// <summary>The revive line of a Pi terminal: its recorded session again, or (<paramref name="fresh"/>) a new one. Reads no disk.</summary>
    public static string ReviveLine(PiSettings settings, string? session, bool fresh, PiManaged managed, string extensionDirectory, IReadOnlyList<AgentLaunchContribution> contributions, bool windows)
    {
        var pinned = settings.Source == PiSources.Managed;
        var resume = !fresh && session is { Length: > 0 } && PiLaunch.IsSessionFile(session) ? session : null;
        return PiLaunch.Line(pinned ? PiLaunch.ShellQuote(managed.ShimPath) : settings.Command, new()
        {
            Windows = windows,
            UiLaunch = true,
            Managed = pinned,
            Model = settings.Model.Length > 0 ? settings.Model : null,
            Thinking = settings.Thinking.Length > 0 ? settings.Thinking : null,
            Codemode = settings.Codemode,
            McpExtension = ExtensionPath(extensionDirectory),
            ResumeSession = resume,
            SessionId = resume is not null ? null : !fresh && session is { Length: > 0 } ? session : PiLaunch.NewSessionId(),
            Contributions = contributions
        });
    }

    /// <summary>Marks the terminals that run Pi (the system <c>pi</c>, or Bun running the pinned copy) with an agent record, and revives them with their session.</summary>
    public static IDisposable Register(IPluginHostContext context, PiManaged managed, string extensionDirectory)
    {
        var watch = new AgentWatch(
            PiManifest.Id,
            () => [.. context.Terminals().Where(item => item.Pid is not null).Select(item => new AgentWatchTarget(item.Terminal.WorkspaceId, item.Terminal.TabKey, item.Pid!.Value))],
            (workspaceId, tabKey, pid) =>
            {
                var terminal = new TerminalRef(workspaceId, tabKey);
                var existing = context.AgentRecord(terminal);
                if (existing is not null && existing.Kind != PiManifest.Id) return;
                var arguments = ProcessSnapshot.CaptureCommand(pid) ?? "";
                context.SetAgentRecord(terminal, new(PiManifest.Id, existing?.Command ?? PiLaunch.Executable(context.Settings<PiSettings>().Command))
                {
                    SessionId = PiLaunch.SessionOf(arguments) ?? existing?.SessionId,
                    Model = existing?.Model,
                    LaunchedByUi = ProcessSnapshot.CaptureUiLaunch(pid, PiLaunch.UiLaunchPrefix)
                });
            },
            (workspaceId, tabKey) =>
            {
                var terminal = new TerminalRef(workspaceId, tabKey);
                if (context.AgentRecord(terminal)?.Kind == PiManifest.Id) context.SetAgentRecord(terminal, null);
            },
            // The pinned Pi is a Bun process running the managed copy's script.
            isManaged: pid => ProcessSnapshot.CaptureCommand(pid)?.Contains(managed.EntryPoint, StringComparison.Ordinal) == true);
        context.OnTerminal(change =>
        {
            switch (change)
            {
                case TerminalSpawned: watch.Poke(); break;
                case TerminalClosed closed: watch.Forget(closed.Terminal.WorkspaceId, closed.Terminal.TabKey); break;
            }
        });
        context.RevivePrefill((_, record) =>
        {
            if (record.Kind != PiManifest.Id) return null;
            var settings = context.Settings<PiSettings>();
            var contributions = context.AgentLaunchContributions(PiManifest.Id);
            string Line(bool fresh) => ReviveLine(settings, record.SessionId, fresh, managed, extensionDirectory, contributions, OperatingSystem.IsWindows());
            return new RevivePrefill(Line(false)) { Program = true, Fresh = Line(true) };
        });
        return watch;
    }
}