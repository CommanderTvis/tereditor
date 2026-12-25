using System.Text.Json.Nodes;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.AirContext;
using Tereditor.Plugins.AirContext.Host;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Checks;

internal static partial class AirContextChecks
{
    /// <summary>Stands where an agent host does: counts the host's word that a tool list changed.</summary>
    private sealed class ToolsListener : PluginHostModule
    {
        internal static readonly PluginManifest Manifest = new("tools-listener", "Tools listener", "puzzle-2-line", "1.0.0", PluginApi.Generation, 1);
        internal int Heard;

        public override PluginContract Contract { get; } = PluginContract.Create(Manifest.Id, 1, [], []);

        public override ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context)
        {
            context.OnToolsChanged(() => Interlocked.Increment(ref Heard));
            return ValueTask.FromResult<PluginDisposer?>(null);
        }
    }

    /// <summary>"Enable LSP" off leaves LSP out of Air Context's texts; a project with Air Context off is offered none of its tools.</summary>
    internal static async Task OffSwitches(string root)
    {
        var storage = Path.Combine(root, "air-context-off");
        string Dir(string name) { var path = Path.Combine(storage, name); Directory.CreateDirectory(path); return path; }
        // The sibling is a worktree outside the project's worktrees folder, which only the host's list connects to the project.
        var (project, sibling, other) = (Dir("project"), Dir("elsewhere/sibling"), Dir("other"));
        Task<IReadOnlyList<WorktreeInfo>> Worktrees(string path, CancellationToken _) => Task.FromResult<IReadOnlyList<WorktreeInfo>>(
            path == project ? [new(project, "main", true, false), new(sibling, "sibling", false, false)] : []);
        using var handler = new Handler(_ => Task.FromResult("fixture"u8.ToArray()));
        using var http = new HttpClient(handler);
        var bundle = new ContextBundle("off", "fixture", new("https://download.jetbrains.com/fixture"), Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fixture"u8)));
        using var fixtures = new Fixtures();
        fixtures.Value.Consent = directory => new(directory, http, bundle);
        WorkflowRuntime? runtime = null;
        fixtures.Value.Runtime = (path, log, _) => Task.FromResult<IContextRuntime>(runtime = new WorkflowRuntime(path, log));
        var stateDirectory = Dir("state");
        var state = new HostStateStore(stateDirectory);
        var listener = new ToolsListener();
        await using var host = new PluginRuntime(new PluginHostSeams
        {
            StateDirectory = stateDirectory,
            State = state,
            Worktrees = Worktrees,
            Builtins = [(Tereditor.Plugins.CodeIntelligence.CodeIntelligenceContract.Manifest, new Tereditor.Plugins.CodeIntelligence.Host.CodeIntelligenceHost()), (AirContextContract.Manifest, new AirContextHost()), (ToolsListener.Manifest, listener)]
        });
        await host.Start();
        await state.ChangeAsync([HostStateChange.OpenProject(project), HostStateChange.OpenProject(other), HostStateChange.PluginEnabled(AirContextContract.Id, true), HostStateChange.PluginEnabled(ToolsListener.Manifest.Id, true)]);
        await host.Schedule();
        var plugins = new Tereditor.Host.Client.LocalPluginAdapter(host);
        async Task<T> Call<TParams, T>(PluginMethod<TParams, T> method, TParams parameters) =>
            PluginJson.Convert<T>(await plugins.CallAsync(new(AirContextContract.Id, method.Name, parameters, "client")));
        Task<ContextOutcome> Workspace(string path, string operation) => Call(AirContextContract.Workspace, new ContextCall(path, operation));

        Task<IReadOnlyList<McpServer.McpTool>> Table(string path) => host.McpToolsAsync(new TerminalRef(path, "agent"), path).AsTask();
        async Task<JsonNode> Rpc(IReadOnlyList<McpServer.McpTool> table, string request) => (await McpServer.HandleAsync(JsonNode.Parse(request), table)).Body!["result"]!;
        async Task<string[]> Listed(string path) =>
            [.. (await Rpc(await Table(path), """{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""))["tools"]!.AsArray().Select(tool => tool!["name"]!.ToString()).Order(StringComparer.Ordinal)];
        async Task<string> Description(string path) =>
            (await Rpc(await Table(path), """{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""))["tools"]!.AsArray().Single(tool => tool!["name"]!.ToString() == "context_search")!["description"]!.ToString();
        string Told(string path) => string.Join('\n', host.PromptTexts("claude-code", PromptPlacement.ToolList, path).Where(text => text.Contains("Air Context", StringComparison.Ordinal)));
        string[] all = ["context_index", "context_search", "context_status"];

        async Task RequireOff(string path, string why)
        {
            Require((await Listed(path)).Length == 0, why + ": the context tools are still listed for " + path);
            var table = await Table(path);
            foreach (var name in all)
            {
                Require(table.Single(tool => tool.Name == name) is { Offered: false }, why + ": " + name + " is still offered.");
                var reply = await Rpc(table, """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"NAME","arguments":{}}}""".Replace("NAME", name, StringComparison.Ordinal));
                Require(reply["isError"]!.GetValue<bool>() && reply["content"]![0]!["text"]!.ToString() == AirContextHost.OffAnswer, why + ": a call of " + name + " did not answer that only the user can turn it on: " + reply);
            }
        }
        async Task RequireListed(string path, string why) => Require((await Listed(path)).SequenceEqual(all), why + ": the context tools are not listed for " + path);

        // Off for both projects. The tools are not offered, whatever the sign-in or terms state.
        await RequireOff(project, "A project never turned on");
        await RequireOff(sibling, "Its worktree");

        var review = await Call(AirContextContract.Consent, new ContextConsentRequest());
        await Call(AirContextContract.Consent, new ContextConsentRequest("acceptAndDownload", review.ArtifactId, review.TermsSha256));
        var heard = Volatile.Read(ref listener.Heard);
        Require((await Workspace(project, "enable")).Enabled, "Enabling failed.");
        Require(Volatile.Read(ref listener.Heard) > heard, "Turning Air Context on told no one that the tools changed.");
        await RequireListed(project, "Turned on, without a restart");
        await RequireListed(sibling, "A worktree outside the worktrees folder");
        await RequireOff(other, "The other project");

        // Not signed in, and then indexing: the tools stay, so agents can read the status.
        await Workspace(project, "check");
        Require((await Workspace(project, "logout")).State == "requiresLogin", "The fixture did not sign out.");
        await RequireListed(project, "Signed out");
        runtime!.SignedIn = true;
        await Workspace(project, "index");
        await RequireListed(project, "Indexing");

        // LSP on: the texts are the ones agents always had.
        Require(Told(project).StartsWith(AirContextHost.Guidance, StringComparison.Ordinal) && await Description(project) == AirContextHost.SearchDescription, "With LSP on, a text changed.");
        Require(Told(other).EndsWith(AirContextHost.DisabledNow, StringComparison.Ordinal), "With LSP on, the line for a project that is off changed.");
        heard = Volatile.Read(ref listener.Heard);
        await state.ChangeAsync([HostStateChange.Setting("lsp-enabled", "false")]);
        await Until(() => Volatile.Read(ref listener.Heard) > heard, "turning LSP off to reach shown tool lists");
        foreach (var path in new[] { project, other })
            Require(Told(path).Length > 0 && !Told(path).Contains("LSP", StringComparison.OrdinalIgnoreCase), "With LSP off, the prompt still names it: " + Told(path));
        var workspaceFree = string.Join('\n', host.PromptTexts("claude-code", PromptPlacement.ToolList));
        Require(workspaceFree.Contains(AirContextHost.GuidanceWithoutLsp, StringComparison.Ordinal) && !AirContextHost.GuidanceWithoutLsp.Contains("LSP", StringComparison.OrdinalIgnoreCase),
            "The workspace-independent text still names LSP.");
        Require(await Description(project) == AirContextHost.SearchDescriptionWithoutLsp && !AirContextHost.SearchDescriptionWithoutLsp.Contains("LSP", StringComparison.OrdinalIgnoreCase),
            "With LSP off, the search tool's description still names it.");
        await state.ChangeAsync([HostStateChange.Setting("lsp-enabled", "true")]);
        Require(Told(project).StartsWith(AirContextHost.Guidance, StringComparison.Ordinal) && await Description(project) == AirContextHost.SearchDescription, "Turning LSP back on did not restore the texts.");

        heard = Volatile.Read(ref listener.Heard);
        Require(!(await Workspace(sibling, "disable")).Enabled, "Disabling failed.");
        Require(Volatile.Read(ref listener.Heard) > heard, "Turning Air Context off told no one that the tools changed.");
        await RequireOff(project, "Turned off again");
        await RequireOff(sibling, "Turned off again, in the worktree");
        Console.WriteLine("PASS Air Context off switches: no LSP in its texts while LSP is off; a project that is off is offered no context tool, a call says only the user can turn it on; signed out and indexing stay listed");

        static async Task Until(Func<bool> condition, string what)
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for " + what);
                await Task.Delay(10);
            }
        }
    }
}