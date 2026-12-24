using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Remote;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.ClaudeCode;

namespace Tereditor.Checks;

/// <summary>
/// Enable LSP decides whether agents have the lsp_* tools, over the real loopback route and one table made once: on, off, a call
/// while off, and on again without a restart. The listing the agent pane reads, the MCP resources and instructions, the
/// edit-diagnostics answer, the headless instructions and the Claude Code reminder hook all follow it.
/// </summary>
internal static class LspSwitchChecks
{
    private static readonly string[] Tools = ["lsp_code_actions", "lsp_diagnostics", "lsp_format", "lsp_navigate", "lsp_rename", "lsp_status"];

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException("lsp switch: " + message);
    }

    public static async Task Run(string root)
    {
        var workspace = Path.Combine(root, "lsp-switch");
        Directory.CreateDirectory(workspace);
        await using var pty = new PtyTerminalService();
        var state = new HostStateStore(workspace + "-state");
        await using var loopback = new LoopbackServer(pty, state);
        using var http = new HttpClient();
        var url = loopback.BaseUrl + "/mcp/" + pty.Token(new TerminalRef(workspace, "codex"));
        async Task<JsonNode> Request(string method, object? parameters = null)
        {
            using var reply = await http.PostAsync(url, new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters }), Encoding.UTF8, "application/json"));
            reply.EnsureSuccessStatusCode();
            return JsonNode.Parse(await reply.Content.ReadAsStringAsync())!["result"]!;
        }
        // The table a headless host makes once and serves for its whole life.
        var table = LanguageMcpTools.Create(state, workspace);

        async Task Expect(bool on, string when)
        {
            var listed = (await Request("tools/list"))["tools"]!.AsArray();
            var names = listed.Select(tool => tool!["name"]!.GetValue<string>()).Where(name => name.StartsWith("lsp_", StringComparison.Ordinal)).Order().ToArray();
            Require(names.SequenceEqual(on ? Tools : []), $"{when}: tools/list has [{string.Join(",", names)}].");
            var tab = Tereditor.Plugins.Agent.Host.AgentToolsReader.Parse(await Tereditor.Plugins.Agent.Host.AgentToolsReader.HttpPost(url, Tereditor.Plugins.Agent.Host.AgentToolsReader.Request, default));
            Require(tab.Groups.Any(group => group.Source == "Code intelligence") == on && tab.Groups.All(group => group.Tools.Count > 0), $"{when}: the agent pane's groups are {string.Join(",", tab.Groups.Select(group => group.Source))}.");
            var instructions = (await Request("initialize"))["instructions"]!.GetValue<string>();
            Require(instructions.Contains("lsp_", StringComparison.Ordinal) == on, $"{when}: the MCP instructions read: {instructions}");
            var resources = (await Request("resources/list"))["resources"]!.AsArray().Select(item => item!["uri"]!.GetValue<string>()).ToArray();
            Require(resources.Contains("tereditor://language/servers") == on, $"{when}: resources are {string.Join(",", resources)}.");
            var create = listed.Single(tool => tool!["name"]!.GetValue<string>() == "workspace_create")!["description"]!.GetValue<string>();
            Require(create.Contains("lsp_", StringComparison.Ordinal) == on, $"{when}: workspace_create reads: {create}");
            var headless = Tereditor.Host.Headless.ToolSwitches.Instructions(table, "csharp");
            Require(headless.Contains("lsp_", StringComparison.Ordinal) == on, $"{when}: the headless instructions read: {headless}");
            if (!OperatingSystem.IsWindows())
            {
                var reminder = await Hook("session", url);
                Require(reminder.Contains("lsp_navigate", StringComparison.Ordinal) == on && (on || reminder.Length == 0), $"{when}: the session hook said: {reminder}");
                var subagent = await Hook("subagent", url);
                Require(subagent.Contains("lsp_diagnostics", StringComparison.Ordinal) == on && (on || subagent.Length == 0), $"{when}: the subagent hook said: {subagent}");
                var nudge = await Hook("pretool", url, JsonSerializer.Serialize(new { session_id = when, cwd = workspace, tool_name = "Grep", tool_input = new { pattern = "TerminalView", glob = "*.cs" } }), Path.Combine(workspace + "-hook", when));
                Require(nudge.Contains("lsp_navigate", StringComparison.Ordinal) == on && (on || nudge.Length == 0), $"{when}: the search hook said: {nudge}");
            }
        }

        await Expect(true, "on");

        await state.ChangeAsync([HostStateChange.Setting("lsp-enabled", "false")]);
        await Expect(false, "off");
        // A session that listed the tools before still calls them: each says why, and none turns the switch back on.
        foreach (var name in Tools)
        {
            var reply = await Request("tools/call", new { name, arguments = new { operation = "retry", server = "csharp" } });
            var text = reply["content"]![0]!["text"]!.GetValue<string>();
            Require(reply["isError"]?.GetValue<bool>() == true && text == LanguageMcpTools.TurnedOff && text.Contains("turned off in Settings", StringComparison.Ordinal),
                $"a call to {name} while off answered: {text}");
        }
        Require(!state.Current.Settings.LspEnabled, "a tool call turned Enable LSP back on.");
        var edit = JsonNode.Parse(JsonSerializer.Serialize(new { tool_input = new { file_path = Path.Combine(workspace, "a.ts") } }));
        Require(await Tereditor.Host.Core.Language.EditDiagnostics.ContextAsync(state, workspace, edit, default) is null, "the edit hook spoke while language servers are off.");

        await state.ChangeAsync([HostStateChange.Setting("lsp-enabled", "true")]);
        await Expect(true, "on again");
        Console.WriteLine("PASS LSP switch: off removes the lsp_* tools, resources and hints from running hosts, a call says why, on brings them back");
    }

    private static async Task<string> Hook(string mode, string url, string input = "{}", string? counters = null)
    {
        var start = new System.Diagnostics.ProcessStartInfo("sh") { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "plugins", ClaudeCodeContract.Id, "assets", "marketplace", "claude-plugin", "scripts", "code-intel.sh"));
        start.ArgumentList.Add(mode);
        start.Environment["THINKRAIL_MCP_URL"] = url;
        start.Environment.Remove(ClaudeCodeContract.PromptFileVariable);
        if (counters is not null) start.Environment["CODE_INTEL_STATE"] = counters;
        using var process = System.Diagnostics.Process.Start(start)!;
        // A hook that does not read stdin may exit before the write: a broken pipe then only means it was done.
        try { await process.StandardInput.WriteAsync(input); process.StandardInput.Close(); }
        catch (IOException) { }
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Require(process.ExitCode == 0, mode + " hook failed with exit " + process.ExitCode);
        return output.Trim();
    }
}