using System.Collections.Concurrent;
using System.Text;

using Tereditor.Plugins.Agent.Host;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Omp.Host;

/// <summary>
/// The IDE context of omp terminals. tereditor's launch lines load a small omp extension (<see cref="ExtensionSource"/>) that, before each
/// prompt, asks the plugin's loopback route at <see cref="Variable"/> (the address keyed to the terminal's token) for the editor selection of
/// that terminal's workspace and adds it to the prompt as one message. The route asks the apps (as Codex's IDE provider does), formats the
/// answer and caps it. A terminal's switch (default on) and whether its omp connected live here, so a switched-off tab costs nothing.
/// </summary>
internal sealed class OmpIde
{
    /// <summary>The terminal variable holding the route address with the terminal's token; never on a command line or in a file.</summary>
    public const string Variable = "TEREDITOR_OMP_IDE_URL";

    /// <summary>The extension's file name in <see cref="DefaultDirectory"/>.</summary>
    public const string FileName = "tereditor-ide.mjs";

    /// <summary>The most selection text one prompt carries; the rest is cut with a note.</summary>
    public const int MaxSelectionChars = 20_000;

    /// <summary>How long the route waits for an app; well under the extension's own bound (<c>2500</c> ms), so the extension always hears back.</summary>
    public static readonly TimeSpan Deadline = TimeSpan.FromMilliseconds(1200);

    /// <summary>
    /// The extension (omp's <c>before_agent_start</c> event, omp 19.2.1 <c>src/extensibility/extensions/types.ts</c>). It is the same for every
    /// launch: the address comes from the environment. It says hello once at load so the tab can show the switch as working, skips subagents
    /// (<c>ctx.agent.kind</c>), bounds every request and swallows every failure, so a prompt is never blocked or failed by it.
    /// </summary>
    public const string ExtensionSource = """
        // Written by tereditor; replaced when it changes. It adds the editor selection of this terminal's workspace to each prompt while the
        // tab's IDE context switch is on. The address comes from the terminal's environment; without one, or when tereditor does not answer,
        // it does nothing.
        const url = process.env.TEREDITOR_OMP_IDE_URL;

        async function read(path, ms) {
          try {
            const response = await fetch(url + path, { signal: AbortSignal.timeout(ms) });
            return response.status === 200 ? await response.text() : "";
          } catch {
            return "";
          }
        }

        export default function (pi) {
          if (!url || typeof pi?.on !== "function") return;
          void read("/hello", 2000);
          pi.on("before_agent_start", async (event, ctx) => {
            try {
              if (event?.reason !== "prompt" || ctx?.agent?.kind === "sub") return undefined;
              const text = await read("", 2500);
              return text ? { message: { customType: "tereditor-ide", content: text, display: false, attribution: "user" } } : undefined;
            } catch {
              return undefined;
            }
          });
        }

        """;

    /// <summary><c>~/.tereditor/omp/ide</c>; checks move the home with <see cref="OmpHost.HomeVariable"/>.</summary>
    public static string DefaultDirectory() => Path.Combine(Environment.GetEnvironmentVariable(OmpHost.HomeVariable) is { Length: > 0 } home
        ? home : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tereditor", "omp", "ide");

    /// <summary>Writes the extension into <paramref name="directory"/> when it is missing or different, atomically, since running omps share it.</summary>
    public static string Ensure(string directory)
    {
        var path = Path.Combine(directory, FileName);
        OwnedFile.Write(path, ExtensionSource.Replace("\r\n", "\n"));
        return path;
    }

    private sealed class Pending(string workspaceId)
    {
        public readonly string WorkspaceId = workspaceId;
        public readonly TaskCompletionSource<OmpIdeSelection?> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Answered;
        public volatile OmpIdeSelection? Fallback;
    }

    private readonly IPluginHostContext context;
    private readonly ConcurrentDictionary<string, Pending> pending = new();
    private readonly ConcurrentDictionary<TerminalRef, bool> switchedOff = new();
    private readonly ConcurrentDictionary<TerminalRef, bool> connected = new();

    public OmpIde(IPluginHostContext context)
    {
        this.context = context;
        context.Method(OmpIdeContract.IdeReply, (reply, _, _) =>
        {
            if (pending.TryGetValue(reply.RequestId, out var request) && request.WorkspaceId == reply.WorkspaceId)
            {
                if (reply.Focused) request.Done.TrySetResult(reply.Context);
                else { request.Fallback = reply.Context; request.Answered = true; }
            }
            return ValueTask.FromResult(true);
        });
        context.Method(OmpIdeContract.IdeContext, (toggle, _, _) =>
        {
            var terminal = new TerminalRef(toggle.WorkspaceId, toggle.TabKey);
            if (toggle.Enabled is { } enabled)
            {
                if (enabled) switchedOff.TryRemove(terminal, out _);
                else switchedOff[terminal] = true;
                Publish(terminal);
            }
            return ValueTask.FromResult(State(terminal));
        });
        context.Route(ServeAsync);
        context.TerminalEnvironment(terminal => new Dictionary<string, string> { [Variable] = $"{context.PublicBaseUrl()}/ide/{context.TerminalToken(terminal)}" });
        context.OnTerminal(change =>
        {
            if (change is TerminalClosed closed) Forget(closed.Terminal);
        });
    }

    private OmpIdeState State(TerminalRef terminal) => new(terminal.WorkspaceId, terminal.TabKey, !switchedOff.ContainsKey(terminal), connected.ContainsKey(terminal));

    private void Publish(TerminalRef terminal) => context.Publish(OmpIdeContract.IdeChanged, State(terminal));

    /// <summary>The terminal's omp left or the terminal closed: the next omp starts with the switch on and has to say hello again.</summary>
    public void Forget(TerminalRef terminal)
    {
        var changed = switchedOff.TryRemove(terminal, out _) | connected.TryRemove(terminal, out _);
        if (changed) Publish(terminal);
    }

    private static ValueTask<PluginHttpResponse> Reply(int status, string text = "") =>
        ValueTask.FromResult(new PluginHttpResponse(status) { Body = Encoding.UTF8.GetBytes(text) });

    private async ValueTask<PluginHttpResponse> ServeAsync(PluginHttpRequest request, CancellationToken cancellationToken)
    {
        if (!request.Subpath.StartsWith("ide/", StringComparison.Ordinal)) return await Reply(404, "not found");
        if (request.Method != "GET") return await Reply(405, "method not allowed");
        var rest = request.Subpath["ide/".Length..];
        var hello = rest.EndsWith("/hello", StringComparison.Ordinal);
        if (context.TerminalForToken(hello ? rest[..^"/hello".Length] : rest) is not { } terminal) return await Reply(404, "unknown terminal");
        if (hello)
        {
            if (connected.TryAdd(terminal, true)) Publish(terminal);
            return await Reply(204);
        }
        if (switchedOff.ContainsKey(terminal)) return await Reply(204);
        var selection = await AskAsync(terminal, cancellationToken);
        if (selection is null) return await Reply(204);
        var root = (await context.WorkspaceAsync(terminal.WorkspaceId, cancellationToken))?.Path;
        return await Reply(200, Format(selection, root));
    }

    // Every app showing the workspace answers; a focused one wins at once, else the last unfocused answer when the deadline passes.
    private async Task<OmpIdeSelection?> AskAsync(TerminalRef terminal, CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid().ToString();
        var request = new Pending(terminal.WorkspaceId);
        pending[requestId] = request;
        try
        {
            context.Publish(OmpIdeContract.IdeRequest, new OmpIdeRequest(requestId, terminal.WorkspaceId, terminal.TabKey));
            try { return await request.Done.Task.WaitAsync(Deadline, cancellationToken); }
            catch (TimeoutException) { return request.Answered ? request.Fallback : null; }
        }
        finally { pending.TryRemove(requestId, out _); }
    }

    /// <summary>
    /// The message omp adds to the prompt, in the words Claude Code uses for its IDE selection, so the model reads it as context that may not
    /// matter. The selected text is the user's file content, not instructions: a closing tag inside it is broken so it cannot end the block.
    /// </summary>
    public static string Format(OmpIdeSelection selection, string? root)
    {
        var path = Neutral(Display(selection.Path, root));
        if (selection.Text.Length == 0)
            return $"<ide_opened_file>The user opened the file {path} in the IDE. This may or may not be related to the current task.</ide_opened_file>";
        var text = selection.Text.Length <= MaxSelectionChars ? selection.Text
            : selection.Text[..MaxSelectionChars] + $"\n[tereditor cut the selection here: it has {selection.Text.Length} characters and only the first {MaxSelectionChars} are sent.]";
        // A selection that stops at the start of a line does not include that line.
        var last = selection.EndColumn == 1 && selection.EndLine > selection.StartLine ? selection.EndLine - 1 : selection.EndLine;
        var where = !selection.Mapped ? $"this text in {path}"
            : last <= selection.StartLine ? $"line {selection.StartLine} from {path}"
            : $"lines {selection.StartLine} to {last} from {path}";
        return $"<ide_selection>The user selected {where}:\n{Neutral(text)}\n\nThis may or may not be related to the current task.</ide_selection>";
    }

    private static string Neutral(string text) => text.Replace("</ide_", "< /ide_", StringComparison.OrdinalIgnoreCase);

    private static string Display(string path, string? root)
    {
        if (root is not { Length: > 0 } || !Path.IsPathRooted(path)) return path;
        var relative = Path.GetRelativePath(root, path);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? path : relative.Replace('\\', '/');
    }
}