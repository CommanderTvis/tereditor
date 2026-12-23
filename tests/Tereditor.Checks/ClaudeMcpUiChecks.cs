using System.Reflection;

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;

using Tereditor.Checks.E2E;
using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.ClaudeCode.UI;

namespace Tereditor.Checks;

/// <summary>The Capabilities tab's MCP rows over a stand-in host: a click signs in and opens the checked page, the pushed states reach the rows, and a bad page is never opened.</summary>
internal static class ClaudeMcpUiChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static void Run()
    {
        var gate = new Lock();
        var (url, connector, reveal) = ("https://auth.example.com/authorize?state=s", false, (string?)"Reveal");
        var asked = new List<ClaudeMcpActionParams>();
        var opened = new List<Uri>();
        var notes = new List<string>();
        Action<ClaudeMcpStates>? push = null;
        var fixture = new AgentContextChecks.Fixture();
        fixture.Answers[typeof(ClaudeConfigSnapshot)] = new ClaudeConfigSnapshot("ws", "/work", [], [],
            [new(ClaudeCapabilityKind.Mcp, "sentry", new(ClaudeConfigScope.User, "/home/.claude.json") { KeyPath = ["mcpServers", "sentry"] }, true)], [], [], []);
        fixture.Answers[typeof(McpListResult)] = new McpListResult([new(ClaudeCapabilityKind.Mcp, "claude.ai Linear", new(ClaudeConfigScope.User), true) { Status = ClaudeMcpStatus.Connected }])
        { Declared = [new("sentry", ClaudeMcpStatus.NeedsAuth)] };
        fixture.Answers[typeof(IReadOnlyList<ClaudeMcpStates>)] = new ClaudeMcpStates[] { new("ws", []) };
        var inner = (PiChecks.Stub)(object)fixture.Context();
        var plain = inner.Handle!;
        inner.Handle = (method, args) =>
        {
            switch (method.Name)
            {
                case nameof(IPluginUIContext.RevealLabel): return reveal;
                case nameof(IPluginUIContext.Notify):
                    lock (gate) notes.Add((string)args![2]!);
                    return null;
                case nameof(IPluginUIContext.Subscribe) when args![1] is Action<ClaudeMcpStates> watch:
                    push = watch;
                    return Stream.Null;
                case nameof(IPluginUIContext.RequestAsync) when args![1] is ClaudeMcpActionParams action:
                    lock (gate)
                    {
                        asked.Add(action);
                        return ValueTask.FromResult(new ClaudeMcpActionResult(action.Action == ClaudeMcpAction.SignIn ? url : "") { Connector = connector });
                    }
            }
            return plain(method, args);
        };
        var context = (IPluginUIContext)(object)inner;
        var before = ClaudeMcpFlow.OpenBrowser;
        ClaudeMcpFlow.OpenBrowser = page => { lock (gate) opened.Add(page); };
        var panel = new ClaudeConfigPanel(context, new ClaudeGlyph(context), "ws");
        panel.ShowTab(AgentPaneTab.Capabilities);
        var window = new Window { Width = 360, Height = 600, Content = panel };
        window.Show();
        try
        {
            StackPanel? Row(string name) => panel.GetLogicalDescendants().OfType<StackPanel>().FirstOrDefault(row => row.Name == "ClaudeCapability" && row.Tag is ClaudeCapability item && item.Name == name);
            string? Chip(string name) => Row(name)?.GetLogicalDescendants().OfType<TextBlock>().FirstOrDefault(text => text.Name == "ClaudeMcpStatus")?.Text;
            void Pick(string name, ClaudeMcpAction action) => AgentConsistencyChecks.Choose(Row(name)!, "ClaudeCapabilityMenu", "ClaudeMcp" + action);
            void Asked(ClaudeMcpAction action, string server) => E2eWorkspace.Until(() => { lock (gate) return asked.Count > 0 && asked[^1] is var last && last.Action == action && last.Server == server && last.WorkspaceId == "ws"; });
            E2eWorkspace.Until(() => Chip("sentry") == "Needs sign-in" && Chip("claude.ai Linear") == "Connected");
            lock (gate) Require(asked.Count == 0 && opened.Count == 0, "Showing the tab asks for no sign-in and opens nothing.");

            Pick("sentry", ClaudeMcpAction.SignIn);
            E2eWorkspace.Until(() => { lock (gate) return opened.Count == 1; });
            lock (gate) Require(opened[0].AbsoluteUri == url && asked.Count == 1, "The click opens the page the host answered.");
            push!(new("ws", [new("sentry", ClaudeMcpStatus.Waiting)]));
            E2eWorkspace.Until(() => Chip("sentry") == "Waiting for your browser");
            push(new("elsewhere", [new("sentry", ClaudeMcpStatus.Failed)]));
            Pick("sentry", ClaudeMcpAction.CancelSignIn);
            Asked(ClaudeMcpAction.CancelSignIn, "sentry");
            push(new("ws", [new("sentry", ClaudeMcpStatus.NeedsAuth) { Message = "The sign-in was not finished. Try again." }]));
            E2eWorkspace.Until(() => Row("sentry")!.GetLogicalDescendants().OfType<TextBlock>().Any(text => text is { Name: "ClaudeMcpMessage", Text: "The sign-in was not finished. Try again." }));
            push(new("ws", [new("sentry", ClaudeMcpStatus.Connected)]));
            E2eWorkspace.Until(() => Chip("sentry") == "Connected");
            Pick("sentry", ClaudeMcpAction.Reconnect);
            Asked(ClaudeMcpAction.Reconnect, "sentry");
            Pick("claude.ai Linear", ClaudeMcpAction.TurnOff);
            Asked(ClaudeMcpAction.TurnOff, "claude.ai Linear");

            // The client checks the page again before the system gets it, and ends the sign-in it cannot open.
            string? Card(string server)
            {
                var run = ClaudeMcpFlow.ChatRequestAsync(context, new ClaudeMcpActionParams("ws", server, ClaudeMcpAction.SignIn) { ChatId = "chat" }.Encode());
                E2eWorkspace.Until(() => run.IsCompleted);
                return run.Result;
            }
            foreach (var (bad, from) in new[] { ("file:///etc/passwd", false), ("vscode://x", false), ("http://auth.example.com/authorize", false), ("https://evil.example/", true) })
            {
                lock (gate) (url, connector) = (bad, from);
                Require(Card("sentry") is { Length: > 0 } said && !said.Contains(bad, StringComparison.Ordinal), "The card says why nothing opened: " + bad);
                lock (gate) Require(opened.Count == 1 && asked[^1] is { Action: ClaudeMcpAction.CancelSignIn, ChatId: "chat" }, "Not opened, and the sign-in ends: " + bad);
            }
            push(new("ws", [new("sentry", ClaudeMcpStatus.NeedsAuth)]));
            E2eWorkspace.Until(() => Chip("sentry") == "Needs sign-in");
            Pick("sentry", ClaudeMcpAction.SignIn);
            E2eWorkspace.Until(() => { lock (gate) return notes.Count == 1; });

            // A host on another computer: the browser could not come back to it, except for a connector.
            reveal = null;
            lock (gate) (url, connector) = ("https://claude.ai/api/organizations/o/mcp/start-auth/s", true);
            Require(Card("sentry") == ClaudeMcpFlow.ElsewhereNote && Card("claude.ai Linear") is null, "Only a connector signs in from another computer.");
            lock (gate) Require(opened.Count == 2 && opened[1].Host == "claude.ai", "The connector's page opened.");
            var junk = ClaudeMcpFlow.ChatRequestAsync(context, "junk");
            Require(junk.IsCompleted && junk.Result is { Length: > 0 }, "Text that is no button's is refused.");
        }
        finally
        {
            window.Close();
            ClaudeMcpFlow.OpenBrowser = before;
        }
        Console.WriteLine("PASS Claude Code capabilities: a click signs in to an MCP server, its row follows the sign-in, and only a checked page is opened");
    }
}