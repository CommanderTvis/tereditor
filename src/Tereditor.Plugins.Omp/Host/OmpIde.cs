using System.Text;

using Tereditor.Plugins.Agent.Host;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Omp.Host;

/// <summary>
/// The IDE context of omp terminals. tereditor's launch lines load a small omp extension (<see cref="ExtensionSource"/>) that, before each
/// prompt, asks the plugin's loopback route at <see cref="Variable"/> (the address keyed to the terminal's token) for the editor selection of
/// that terminal's workspace and adds it to the prompt as one message. The shared <see cref="AgentIde"/>
/// asks the apps, formats the answer and keeps each terminal's switch and whether its omp connected. Both belong to the terminal, not to one omp
/// process: an omp started by hand right after another one left (within one process poll) can still show the switch as working.
/// </summary>
internal sealed class OmpIde
{
    /// <summary>The terminal variable holding the route address with the terminal's token; never on a command line or in a file.</summary>
    public const string Variable = "TEREDITOR_OMP_IDE_URL";

    /// <summary>The extension's file name in <see cref="DefaultDirectory"/>.</summary>
    public const string FileName = "tereditor-ide.mjs";

    /// <summary>
    /// The extension (omp's <c>before_agent_start</c> event, omp 19.2.1 <c>src/extensibility/extensions/types.ts</c>). It is the same for every
    /// launch: the address comes from the environment. It says hello once at load so the tab can show the switch as working, skips subagents
    /// (<c>ctx.agent.kind</c>), bounds every request and swallows every failure, so a prompt is never blocked or failed by it.
    /// omp may bind extensions only after its composer takes input (<c>startup-deferral.ts</c>); the hello still comes at load. Seen with 19.2.1
    /// only: an older omp may refuse the flag, never raise the event, or lack <c>ctx.agent</c> and then add the selection to subagents too.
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

    private readonly IPluginHostContext context;
    private readonly AgentIde ide;

    public OmpIde(IPluginHostContext context)
    {
        this.context = context;
        ide = new AgentIde(context);
        context.Route(ServeAsync);
        context.TerminalEnvironment(terminal => new Dictionary<string, string> { [Variable] = $"{context.PublicBaseUrl()}/ide/{context.TerminalToken(terminal)}" });
    }

    /// <summary>The terminal's omp left: see <see cref="AgentIde.Forget"/>.</summary>
    public void Forget(TerminalRef terminal) => ide.Forget(terminal);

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
            ide.Connect(terminal);
            return await Reply(204);
        }
        return await ide.PromptTextAsync(terminal, cancellationToken) is { } text ? await Reply(200, text) : await Reply(204);
    }
}