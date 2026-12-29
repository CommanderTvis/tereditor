using System.Reflection;
using System.Text.Json;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Pi;
using Tereditor.Plugins.Pi.Host;
using Tereditor.Plugins.Pi.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI;

namespace Tereditor.Checks;

// The Pi plugin: its manifest (off by default, unavailable on a pure web host), the folding of Pi's RPC events and stored
// messages into chat items, and a session driven end to end against a fixture `pi` that speaks the RPC protocol.
internal static class PiChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("pi: " + message);
    }

    // The Capabilities and Settings tabs at a 260 px pane: packages only on the first, and no row or remark wider than the pane.
    internal static void PackagesLayout()
    {
        var config = new PiConfigPanel(new AgentContextChecks.Fixture().Context(), "workspace");
        var snapshot = new PiConfigSnapshot("/work", "/agent", "trusted", "/agent/trust.json",
            [new PiConfigItem(PiConfigKinds.Package, PiScopes.User, "npm:@user/pkg", "/agent/settings.json", true, "")],
            [new PiConfigSetting("theme", PiScopes.User, "dark", true)], [], false);
        var content = config.CapabilitiesSurface(snapshot);
        var window = new Window { Width = 260, Height = 800, FontFamily = Ui.InterfaceFont, Content = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled } };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        foreach (var name in new[] { "PiCommandsHint", "PiPackagesWhere" })
        {
            var hint = window.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name == name);
            Require(hint.TextTrimming == TextTrimming.None && hint.Bounds.Height > hint.FontSize * 2, $"{name} wraps at 260 px instead of ending in an ellipsis: {hint.Bounds}");
        }
        Require(window.GetVisualDescendants().OfType<Control>().Where(control => control.Name is "PiPackageRow" or "PiPackageHeader").All(control => control.Bounds.Width is > 200 and <= 260),
            "The title row and the package row span the pane.");
        Require(window.GetVisualDescendants().OfType<Control>().Count(control => control.Name == "PiPackageRow") == 1 &&
            !config.SettingsSurface(snapshot).GetLogicalDescendants().OfType<Control>().Any(control => control.Name is "PiPackageRow" or "PiPackageAdd"),
            "Packages are listed and added on the Capabilities tab only, as omp's plugins are.");
        window.Close();
    }

    private static JsonElement Line(string json) => JsonDocument.Parse(json).RootElement.Clone();

    internal static void Manifest()
    {
        var manifest = PiManifest.Manifest;
        Require(manifest.Id == "pi" && !manifest.EnabledByDefault, "Pi is a builtin that is off by default.");
        Require(manifest.UnavailableOn.Count == 0, "Pi runs in a browser tab too, through PiLinks.InTab, so no host kind refuses it.");
        Require(PiContract.Contract.Id == manifest.Id, "The contract is the plugin's own.");
        Require(ChatContract.Methods.All(method => PiContract.Contract.Methods.Contains(method)), "Pi serves every chat method.");
    }

    internal static void Fold()
    {
        var folder = new PiFolder();
        string[] events =
        [
            """{"type":"agent_start"}""",
            """{"type":"message_start","message":{"role":"user","content":"list files"}}""",
            """{"type":"message_start","message":{"role":"assistant","content":[]}}""",
            """{"type":"message_update","assistantMessageEvent":{"type":"thinking_start","contentIndex":0}}""",
            """{"type":"message_update","assistantMessageEvent":{"type":"thinking_delta","contentIndex":0,"delta":"Let me look."}}""",
            """{"type":"message_update","assistantMessageEvent":{"type":"thinking_end","contentIndex":0,"content":"Let me look."}}""",
            """{"type":"message_update","assistantMessageEvent":{"type":"text_start","contentIndex":1}}""",
            """{"type":"message_update","assistantMessageEvent":{"type":"text_delta","contentIndex":1,"delta":"Running "}}""",
            """{"type":"message_update","assistantMessageEvent":{"type":"text_delta","contentIndex":1,"delta":"ls."}}""",
            """{"type":"message_update","assistantMessageEvent":{"type":"toolcall_end","contentIndex":2,"toolCall":{"id":"call1","name":"bash","arguments":{"command":"ls -la"}}}}""",
            """{"type":"tool_execution_start","toolCallId":"call1","toolName":"bash","args":{"command":"ls -la"}}""",
            """{"type":"tool_execution_update","toolCallId":"call1","toolName":"bash","partialResult":{"content":[{"type":"text","text":"total 1"}]}}""",
            """{"type":"tool_execution_end","toolCallId":"call1","toolName":"bash","result":{"content":[{"type":"text","text":"total 1\nfile.txt"}]},"isError":false}""",
            """{"type":"message_end","message":{"role":"assistant","content":[{"type":"thinking","thinking":"Let me look."},{"type":"text","text":"Running ls."},{"type":"toolCall","id":"call1","name":"bash","arguments":{"command":"ls -la"}}],"usage":{"input":100,"output":20,"cacheRead":0,"cacheWrite":0,"cost":{"total":0.002}},"stopReason":"toolUse"}}""",
            """{"type":"agent_end","messages":[]}"""
        ];
        foreach (var json in events) Require(folder.Apply(Line(json)), "A documented event is folded: " + json[..Math.Min(60, json.Length)]);
        Require(folder.Items.Select(item => item.GetType()).SequenceEqual([typeof(ChatUserItem), typeof(ChatThinkingItem), typeof(ChatAssistantItem), typeof(ChatToolItem)]),
            "A turn folds to the prompt, the thinking, the reply and the tool call, in order.");
        Require(folder.Items.OfType<ChatAssistantItem>().Single() is { Text: "Running ls.", Streaming: false }, "Streamed deltas meet in one finished reply.");
        var tool = folder.Items.OfType<ChatToolItem>().Single();
        Require(tool is { Name: "bash", State: ChatToolState.Done, Summary: "ls -la" } && tool.Output == "total 1\nfile.txt", "The tool card carries its command, state and final output.");
        Require(folder.Header is { Status: ChatStatus.Idle } && folder.Header.Usage is { Input: 100, Output: 20 } && Math.Abs(folder.Header.Usage.CostUsd - 0.002) < 1e-9, "The turn's usage lands in the header and the chat is idle again.");

        var failing = new PiFolder();
        failing.Apply(Line("""{"type":"tool_execution_start","toolCallId":"c2","toolName":"edit","args":{"path":"a.cs"}}"""));
        failing.Apply(Line("""{"type":"tool_execution_end","toolCallId":"c2","toolName":"edit","result":{"content":[{"type":"text","text":"no match"}]},"isError":true}"""));
        Require(failing.Items.OfType<ChatToolItem>().Single() is { State: ChatToolState.Failed, FilePath: "a.cs" }, "A failed edit is marked failed and keeps its file for the diff.");

        var queued = new PiFolder();
        var waiting = queued.AddQueued("also tests");
        queued.Apply(Line("""{"type":"message_start","message":{"role":"user","content":[{"type":"text","text":"also tests"}]}}"""));
        Require(queued.Items.OfType<ChatUserItem>().Single() is { Queued: false } released && released.Id == waiting.Id, "Pi's echo of a queued message releases that row instead of adding another.");

        // A queue_update that no longer lists a row it listed means Pi took the message up: the row goes, and Pi's echo adds the message once.
        var taken = new PiFolder();
        var held = taken.AddQueued("first");
        var other = taken.AddQueued("second");
        taken.Apply(Line("""{"type":"queue_update","steering":["first","second"],"followUp":[]}"""));
        taken.Apply(Line("""{"type":"queue_update","steering":["second"],"followUp":[]}"""));
        var gone = taken.Drain();
        Require(taken.Items.OfType<ChatUserItem>().Single() is { Queued: true } left && left.Id == other.Id && gone.Removed.SequenceEqual([held.Id]),
            "A message Pi no longer lists as queued loses its row; the other stays.");
        Require(!taken.IsQueued(held.Id) && taken.Drop(other.Id) && !taken.Drop(other.Id), "Dropping a taken row is harmless, and dropping it twice is too.");
        var echoed = new PiFolder();
        echoed.AddQueued("with file");
        echoed.Apply(Line("""{"type":"message_start","message":{"role":"user","content":[{"type":"text","text":"with file\n\nAttached: /a/b"}]}}"""));
        Require(echoed.Items.OfType<ChatUserItem>().Single() is { Queued: false }, "Pi's echo with appended attachments still releases the queued row.");
        var ended = new PiFolder();
        ended.AddQueued("stale");
        ended.AddQueued("kept");
        ended.Apply(Line("""{"type":"queue_update","steering":["kept"],"followUp":[]}"""));
        ended.Apply(Line("""{"type":"agent_end"}"""));
        Require(ended.Items.OfType<ChatUserItem>().Select(item => item.Text).SequenceEqual(["kept"]), "When a run ends, queued rows Pi no longer holds go.");
        ended.SetStatus(ChatStatus.Exited);
        Require(ended.Items.Count == 0, "When the session ends, no queued row is left.");
        var cleared = new PiFolder();
        cleared.AddQueued("x");
        cleared.Clear();
        Require(cleared.Items.Count == 0, "A reset or resume clears the queued rows.");

        var replay = new PiFolder();
        replay.Replay([
            Line("""{"role":"user","content":"hi"}"""),
            Line("""{"role":"assistant","content":[{"type":"text","text":"hello"},{"type":"toolCall","id":"t1","name":"read","arguments":{"path":"a.txt"}}],"usage":{"input":1,"output":1}}"""),
            Line("""{"role":"toolResult","toolCallId":"t1","toolName":"read","content":[{"type":"text","text":"contents"}],"isError":false}""")]);
        Require(replay.Items.Select(item => item.GetType()).SequenceEqual([typeof(ChatUserItem), typeof(ChatAssistantItem), typeof(ChatToolItem)])
            && replay.Items.OfType<ChatToolItem>().Single() is { State: ChatToolState.Done, Output: "contents" }, "A stored session replays as the same items a live one folds to.");

        var long_ = new PiFolder();
        var big = new string('x', ChatContract.OutputLimit + 10);
        long_.Apply(Line("{\"type\":\"tool_execution_start\",\"toolCallId\":\"c3\",\"toolName\":\"bash\",\"args\":{\"command\":\"cat big\"}}"));
        long_.Apply(Line("{\"type\":\"tool_execution_end\",\"toolCallId\":\"c3\",\"toolName\":\"bash\",\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"" + big + "\"}]},\"isError\":false}"));
        Require(long_.Items.OfType<ChatToolItem>().Single() is { OutputTruncated: true } cut && cut.Output!.Length == ChatContract.OutputLimit && long_.Detail("c3") == big, "Output over the wire limit is cut and served whole as the item's detail.");
    }

    // A fixture pi: answers the RPC commands the session sends and plays one short turn for a prompt.
    private static string FakePi(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "pi");
        File.WriteAllText(path, """
            #!/bin/sh
            if [ "$1" = "--version" ]; then echo "0.99.1"; exit 0; fi
            printf '%s\n' "$@" > "$(dirname "$0")/argv.txt"
            printf '%s' "$PI_CODING_AGENT_DIR" > "$(dirname "$0")/agentdir.txt"
            printf '%s' "$TEREDITOR_MCP_URL" > "$(dirname "$0")/mcpurl.txt"
            while IFS= read -r line; do
              id=$(printf '%s' "$line" | sed -n 's/.*"id":"\([^"]*\)".*/\1/p')
              case "$line" in
                *'"type":"extension_ui_response"'*) printf '%s\n' "$line" >> "$(dirname "$0")/ui-responses.txt" ;;
                *'"type":"get_state"'*) printf '{"id":"%s","type":"response","command":"get_state","success":true,"data":{"model":{"provider":"fake","id":"m1","contextWindow":1000},"thinkingLevel":"medium","sessionFile":"/nonexistent/s.jsonl","sessionId":"s1"}}\n' "$id" ;;
                *'"type":"get_available_models"'*) printf '{"id":"%s","type":"response","command":"get_available_models","success":true,"data":{"models":[{"provider":"fake","id":"m1","name":"Model One","reasoning":true},{"provider":"fake","id":"m2","name":"Model Two","reasoning":false}]}}\n' "$id" ;;
                *'"type":"get_commands"'*) printf '{"id":"%s","type":"response","command":"get_commands","success":true,"data":{"commands":[{"name":"skill:x","description":"A skill","source":"skill"}]}}\n' "$id" ;;
                *'"type":"set_model"'*) printf '{"id":"%s","type":"response","command":"set_model","success":true,"data":{}}\n' "$id" ;;
                *'"type":"set_thinking_level"'*) printf '{"id":"%s","type":"response","command":"set_thinking_level","success":true}\n' "$id" ;;
                *'"type":"prompt"'*'ui-dialogs'*)
                  printf '{"id":"%s","type":"response","command":"prompt","success":true}\n' "$id"
                  printf '{"type":"extension_ui_request","id":"s1","method":"select","title":"Allow rm?","options":["Allow","Block"]}\n'
                  printf '{"type":"extension_ui_request","id":"c1","method":"confirm","title":"Clear?","message":"All is lost."}\n'
                  printf '{"type":"extension_ui_request","id":"c2","method":"confirm","title":"Again?","message":"Sure."}\n'
                  printf '{"type":"extension_ui_request","id":"i1","method":"input","title":"Name?","placeholder":"type here"}\n'
                  printf '{"type":"extension_ui_request","id":"e1","method":"editor","title":"Edit","prefill":"Line 1\\nLine 2"}\n'
                  printf '{"type":"extension_ui_request","id":"n1","method":"notify","message":"Careful","notifyType":"warning"}\n'
                  printf '{"type":"extension_ui_request","id":"n2","method":"setStatus","statusKey":"ext","statusText":"Turn 3"}\n'
                  printf '{"type":"extension_ui_request","id":"n3","method":"setWidget","widgetKey":"w1","widgetLines":["A","B"],"widgetPlacement":"belowEditor"}\n'
                  printf '{"type":"extension_ui_request","id":"n4","method":"setWidget","widgetKey":"w2","widgetLines":["Top"]}\n'
                  printf '{"type":"extension_ui_request","id":"n5","method":"setTitle","title":"pi - proj"}\n'
                  printf '{"type":"extension_ui_request","id":"n6","method":"set_editor_text","text":"prefilled"}\n'
                  printf '{"type":"extension_ui_request","id":"u1","method":"somethingNew"}\n'
                  printf '{"type":"extension_ui_request","id":"t1","method":"select","title":"Quick","options":["A"],"timeout":300}\n'
                  printf '{"type":"extension_ui_request","id":"l1","method":"confirm","title":"Left open","message":"x"}\n' ;;
                *'"type":"prompt"'*'quit-now'*) exit 0 ;;
                *'"type":"prompt"'*)
                  printf '{"id":"%s","type":"response","command":"prompt","success":true}\n' "$id"
                  printf '{"type":"agent_start"}\n'
                  printf '{"type":"message_start","message":{"role":"user","content":"hello pi"}}\n'
                  printf '{"type":"message_start","message":{"role":"assistant","content":[]}}\n'
                  printf '{"type":"message_update","assistantMessageEvent":{"type":"text_start","contentIndex":0}}\n'
                  printf '{"type":"message_update","assistantMessageEvent":{"type":"text_delta","contentIndex":0,"delta":"Hi there."}}\n'
                  printf '{"type":"message_update","assistantMessageEvent":{"type":"text_end","contentIndex":0,"content":"Hi there."}}\n'
                  printf '{"type":"message_end","message":{"role":"assistant","content":[{"type":"text","text":"Hi there."}],"usage":{"input":5,"output":3},"stopReason":"stop"}}\n'
                  printf '{"type":"agent_end","messages":[]}\n' ;;
                *'"type":"abort"'*) printf '{"id":"%s","type":"response","command":"abort","success":true}\n' "$id" ;;
              esac
            done
            """.Replace("\r\n", "\n"));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    internal static async Task Session(string root)
    {
        var directory = Path.Combine(root, "pi");
        var fake = FakePi(directory);
        var pushes = new List<ChatPush>();
        var remembered = new List<string?>();
        await using var session = new PiChatSession("ws", "chat1", push => { lock (pushes) pushes.Add(push); }, _ => { }, (_, file) => remembered.Add(file));
        var spawn = new PiSpawn(fake, directory) { Model = "fake/m1", Thinking = "high", Codemode = true, Environment = new Dictionary<string, string> { ["PI_CODING_AGENT_DIR"] = Path.Combine(directory, "profile") } };
        Require(session.Begin(spawn) is { Status: ChatStatus.Starting, Cwd: { } cwd } && cwd == directory, "Begin reports a starting chat in its directory.");
        await session.StartAsync(spawn);
        await Until(() => session.Header.Status == ChatStatus.Idle, "The session starts, reads Pi's state and goes idle.");
        var header = session.Header;
        Require(header.Model == "fake/m1" && header.Effort == "high" && header.SessionId == "s1", "The header carries the model, thinking level and session id Pi reported.");
        Require(header.Models.Select(model => model.Id).SequenceEqual(["fake/m1", "fake/m2"]) && header.Models[0].Efforts.Count > 0 && header.Models[1].Efforts.Count == 0, "Models come from Pi, with thinking levels only for reasoning ones.");
        Require(header.Commands.Any(command => command.Name == "skill:x"), "Pi's commands feed the slash menu.");
        Require(File.ReadAllText(Path.Combine(directory, "agentdir.txt")) == Path.Combine(directory, "profile"), "A model source's agent directory reaches the Pi child through its environment, never its arguments.");
        Require(File.ReadAllLines(Path.Combine(directory, "argv.txt")).Take(6).SequenceEqual(["--mode", "rpc", "--model", "fake/m1", "--tools", "+codemode"]), "Pi starts in RPC mode with the chosen model and codemode on.");

        await session.SendAsync("hello pi", null);
        await Until(() => session.Header.Status == ChatStatus.Idle && session.Snapshot().OfType<ChatItemPush>().Any(push => push.Item is ChatAssistantItem { Text: "Hi there." }), "A prompt streams a reply and the chat returns to idle.");
        var items = session.Snapshot().OfType<ChatItemPush>().Select(push => push.Item).ToArray();
        Require(items.Length == 2 && items[0] is ChatUserItem { Text: "hello pi" }, "The conversation is the prompt and the reply.");
        Require(session.Header.Usage is { Input: 5, Output: 3 }, "Usage is counted.");

        header = await session.SetModelAsync("fake/m2");
        Require(header.Model == "fake/m2", "A model change is confirmed by Pi before the header shows it.");
        header = await session.SetEffortAsync("low");
        Require(header.Effort == "low", "A thinking-level change is reflected.");
        // A host restart starts the draft over, but a client that stayed open ignores a revision that is not newer than its own.
        for (var index = 0; index < 5; index++) session.SetDraft("draft " + index, "desk");
        var seen = session.SetDraft("draft last", "desk").Revision;
        await Task.Delay(20);
        await using (var restarted = new PiChatSession("ws", "chat1", _ => { }, _ => { }, (_, _) => { }))
            Require(restarted.SetDraft("after restart", "phone").Revision > seen, "A draft written after a host restart is newer than every one before it.");
        await session.CloseAsync();
        Require(session.Header.Status == ChatStatus.Exited, "Closing ends the child.");

        // tereditor's MCP server reaches Pi for one run: an extension file under the state directory (never the profile or the project) and the chat's address in the environment.
        var mcpDirectory = Path.Combine(directory, "mcp");
        var mcpSpawn = spawn with { McpUrl = "http://127.0.0.1:1/mcp/token-1", McpDirectory = mcpDirectory };
        var withMcp = new PiChatSession("ws", "chat-mcp", _ => { }, _ => { }, (_, _) => { });
        withMcp.Begin(mcpSpawn);
        await withMcp.StartAsync(mcpSpawn);
        await Until(() => withMcp.Header.Status == ChatStatus.Idle, "A chat with the tereditor server starts.");
        var extension = Path.Combine(mcpDirectory, "tereditor-mcp.mjs");
        Require(File.ReadAllLines(Path.Combine(directory, "argv.txt")).Skip(6).SequenceEqual(["-e", extension]), "Pi is told to load the per-run extension with -e, after its own flags.");
        Require(File.ReadAllText(extension).Contains("registerMcpServer(\"tereditor\"", StringComparison.Ordinal) && File.ReadAllText(extension).Contains("TEREDITOR_MCP_URL", StringComparison.Ordinal), "The extension registers the server named by TEREDITOR_MCP_URL.");
        Require(File.ReadAllText(Path.Combine(directory, "mcpurl.txt")) == "http://127.0.0.1:1/mcp/token-1", "The chat's MCP address reaches Pi through its environment.");
        Require(!Directory.Exists(Path.Combine(directory, "profile")) && Directory.GetFiles(mcpDirectory).Length == 1, "Nothing is written to the agent directory, and no temporary file stays.");
        await withMcp.CloseAsync();
        File.Delete(Path.Combine(directory, "argv.txt"));
        var without = new PiChatSession("ws", "chat-nomcp", _ => { }, _ => { }, (_, _) => { });
        // The checks may themselves run inside a tereditor terminal that has the variable, so the fixture blanks it.
        var bare = spawn with { Environment = new Dictionary<string, string>(spawn.Environment) { [PiMcpExtension.Variable] = "" } };
        without.Begin(bare);
        await without.StartAsync(bare);
        await Until(() => without.Header.Status == ChatStatus.Idle, "A chat without the server starts.");
        Require(!File.ReadAllLines(Path.Combine(directory, "argv.txt")).Contains("-e") && File.ReadAllText(Path.Combine(directory, "mcpurl.txt")).Length == 0, "Without an address Pi gets no extension.");
        await without.CloseAsync();

        var missing = new PiChatSession("ws", "chat2", _ => { }, _ => { }, (_, _) => { });
        var absent = new PiSpawn(Path.Combine(directory, "no-such-pi"), directory);
        missing.Begin(absent);
        await missing.StartAsync(absent);
        Require(missing.Header is { Status: ChatStatus.Failed, Error: { } error } && error.Contains("not found", StringComparison.Ordinal), "A missing pi fails the chat with an install hint.");

        // A launch contribution that replaces the executable (central run pi --) starts Pi in place of the command, and a blocked one starts nothing.
        var wrapped = new PiChatSession("ws", "chat3", _ => { }, _ => { }, (_, _) => { });
        var through = new PiSpawn(Path.Combine(directory, "no-such-pi"), directory) { Wrapper = [fake, "--wrapped"] };
        wrapped.Begin(through);
        await wrapped.StartAsync(through);
        await Until(() => wrapped.Header.Status == ChatStatus.Idle, "A wrapper replaces the executable and Pi starts.");
        Require(File.ReadAllLines(Path.Combine(directory, "argv.txt")).Take(3).SequenceEqual(["--wrapped", "--mode", "rpc"]), "The wrapper's words come before Pi's own arguments.");
        await wrapped.CloseAsync();
        var blockedSession = new PiChatSession("ws", "chat4", _ => { }, _ => { }, (_, _) => { });
        var blocked = new PiSpawn(fake, directory) { Blocked = "Central is not signed in." };
        blockedSession.Begin(blocked);
        await blockedSession.StartAsync(blocked);
        Require(blockedSession.Header is { Status: ChatStatus.Failed, Error: "Central is not signed in." }, "A blocked launch contribution stops Pi from starting, with its reason.");

        // The pinned Pi runs on Bun: a Model source that replaces the executable with its own launcher blocks it, naming the source; JetBrains (Air Gateway) adds an extension instead and never blocks.
        var launcher = new AgentLaunchContribution { Wrapper = ["tool", "run", "pi", "--"], ReplacesExecutable = true, Provider = "Some launcher" };
        Require(PiChatHost.ManagedBlock([launcher]) is { } why && why.StartsWith("Some launcher starts Pi itself", StringComparison.Ordinal) && why.Contains("System command", StringComparison.Ordinal)
            && PiChatHost.ManagedBlock([launcher with { Provider = null }])!.StartsWith("The chosen Model source starts Pi itself", StringComparison.Ordinal)
            && PiChatHost.ManagedBlock([new AgentLaunchContribution { Arguments = ["-e", "/x/jetbrains-central.run.ts"], Provider = "JetBrains (Air Gateway)" }]) is null && PiChatHost.ManagedBlock([]) is null,
            "A launcher that replaces the executable blocks the pinned Pi, naming the source; an extension contribution does not.");
        // A contribution's extension words reach Pi after --mode rpc, and the system Pi under such a contribution runs as itself.
        var extended = new PiChatSession("ws", "chat5", _ => { }, _ => { }, (_, _) => { });
        var withExtension = new PiSpawn(fake, directory) { Extra = ["-e", "/x/jetbrains-central.run.ts"] };
        extended.Begin(withExtension);
        await extended.StartAsync(withExtension);
        await Until(() => extended.Header.Status == ChatStatus.Idle, "Pi starts with a contribution's extension.");
        Require(File.ReadAllLines(Path.Combine(directory, "argv.txt")).Take(4).SequenceEqual(["--mode", "rpc", "-e", "/x/jetbrains-central.run.ts"]), "The extension words follow --mode rpc.");
        await extended.CloseAsync();
        Require(new[] { "off", "minimal", "low", "medium", "high", "xhigh", "max" }.SequenceEqual(PiSources.ThinkingLevels.Select(level => level.Id)), "The thinking cards list the levels Pi's docs accept.");

        // The picker leads with the first model of each family: Pi lists oldest first, so only the newest of a family keeps it.
        ChatModel Model(string id, string provider) => new(provider + "/" + id, id) { Provider = provider, Family = new[] { "opus", "sonnet" }.FirstOrDefault(family => id.Contains(family, StringComparison.Ordinal)) };
        var led = PiChatSession.LeadingByFamily([Model("claude-opus-4-5", "anthropic"), Model("claude-opus-4-5-20251101", "anthropic"), Model("claude-opus-5-5", "anthropic"), Model("claude-opus-5", "anthropic"),
            Model("claude-sonnet-4.5", "anthropic"), Model("claude-sonnet-4-6", "anthropic"), Model("claude-opus-4-1", "other"), Model("gpt-5", "openai")]);
        Require(led.Where(model => model.Family is not null).Select(model => model.Id).SequenceEqual(["anthropic/claude-opus-5-5", "anthropic/claude-sonnet-4-6", "other/claude-opus-4-1"]) && led.Count == 8,
            "Only the newest model of each family and provider leads the picker: " + string.Join(", ", led.Where(model => model.Family is not null).Select(model => model.Id)));

        var status = await PiHost.ReadStatusAsync(fake);
        Require(status is { Installed: true, Version: "0.99.1" }, "The version probe reads pi --version.");
        Require(!(await PiHost.ReadStatusAsync(Path.Combine(directory, "none"))).Installed, "A missing pi is reported as not installed.");
    }

    // Every kind of extension UI request against the fixture: dialogs are answered by id, fire-and-forget ones show, unknown ones get no reply.
    internal static async Task ExtensionUi(string root)
    {
        var directory = Path.Combine(root, "ext");
        var fake = FakePi(directory);
        var responses = Path.Combine(directory, "ui-responses.txt");
        if (File.Exists(responses)) File.Delete(responses);
        var pushes = new List<ChatPush>();
        await using var session = new PiChatSession("ws", "chat1", push => { lock (pushes) pushes.Add(push); }, _ => { }, (_, _) => { });
        var spawn = new PiSpawn(fake, directory);
        session.Begin(spawn);
        await session.StartAsync(spawn);
        await Until(() => session.Header.Status == ChatStatus.Idle, "The extension session starts.");
        await session.SendAsync("ui-dialogs", null);
        ChatItem? Item(string id) => session.Snapshot().OfType<ChatItemPush>().Select(push => push.Item).FirstOrDefault(item => item.Id == id);
        await Until(() => Item("xl1") is not null && session.Header.Widgets.Count == 2, "Every request reaches the chat.");

        Require(Item("xs1") is ChatPermissionItem { Prompt: "Allow rm?", Decision: ChatPermissionDecision.Pending } select && select.Options.Select(option => option.Label).SequenceEqual(["Allow", "Block"]) && select.Options[1].Kind == "reject_once", "A select shows as a card with Pi's options.");
        Require(Item("xc1") is ChatPermissionItem { Prompt: "Clear?", Description: "All is lost." }, "A confirm shows its title and message.");
        Require(Item("xi1") is ChatQuestionItem { Questions: [{ Question: "Name?", Placeholder: "type here", Multiline: false }] }, "An input shows as a text question with Pi's hint.");
        Require(Item("xe1") is ChatQuestionItem { Questions: [{ Prefill: "Line 1\nLine 2", Multiline: true }] }, "An editor shows its prefill in a multi-line box.");
        Require(session.Snapshot().OfType<ChatItemPush>().Any(push => push.Item is ChatNoticeItem { Level: ChatNoticeLevel.Warning, Text: "Careful" }), "A notify shows as a notice of its level.");
        Require(session.Header is { Title: "pi - proj" } header && header.Statuses.SequenceEqual([new ChatExtensionStatus("ext", "Turn 3")]) && header.Widgets.Any(widget => widget is { Key: "w1", Below: true } && widget.Lines.SequenceEqual(["A", "B"])) && header.Widgets.Any(widget => widget is { Key: "w2", Below: false }), "Status, widgets (with their placement) and the title reach the header.");
        Require(session.Snapshot().OfType<ChatDraftPush>().Single().Draft is { Text: "prefilled" }, "set_editor_text becomes the composer's draft.");
        Require(session.Snapshot().OfType<ChatItemPush>().All(push => push.Item is not ChatNoticeItem { Level: ChatNoticeLevel.Error }), "An unknown method shows nothing.");

        await Until(() => Item("xt1") is ChatPermissionItem { Decision: ChatPermissionDecision.Denied }, "A dialog with a timeout is settled by the host when it runs out.");
        await session.AnswerAsync("s1", "1");
        await session.AnswerAsync("c1", "yes");
        await session.AnswerAsync("c2", null);
        await session.AnswerQuestionAsync("i1", new Dictionary<string, string> { ["Name?"] = "Ada" }, false);
        await session.AnswerQuestionAsync("e1", new Dictionary<string, string> { ["Edit"] = "" }, false);
        await ManagedAgentChecks.Throws<InvalidOperationException>(() => session.AnswerAsync("s1", "0"));
        Require(Item("xs1") is ChatPermissionItem { Decision: ChatPermissionDecision.Denied } && Item("xc1") is ChatPermissionItem { Decision: ChatPermissionDecision.Allowed } && Item("xi1") is ChatQuestionItem { Outcome: "answered", Decision: ChatPermissionDecision.Allowed }, "Answered cards settle.");
        await session.CloseAsync();
        Require(Item("xl1") is ChatPermissionItem { Decision: ChatPermissionDecision.Denied }, "A dialog still open when the chat closes is settled.");
        await Until(() => File.Exists(responses) && File.ReadAllLines(responses).Length >= 6, "Pi receives the replies.");
        Require(File.ReadAllLines(responses).SequenceEqual([
            """{"type":"extension_ui_response","id":"s1","value":"Block"}""",
            """{"type":"extension_ui_response","id":"c1","confirmed":true}""",
            """{"type":"extension_ui_response","id":"c2","cancelled":true}""",
            """{"type":"extension_ui_response","id":"i1","value":"Ada"}""",
            """{"type":"extension_ui_response","id":"e1","value":""}""",
            """{"type":"extension_ui_response","id":"l1","cancelled":true}"""
        ]), "Each dialog is answered by its id; an empty text is a value; a timed-out or unknown request gets no reply; closing cancels what is open.");
    }

    // The chat view draws the extension's requests, chips and widgets, answers a card, and offers a permission picker only when there is a choice.
    internal static void ExtensionUiView()
    {
        var chat = new UiClient();
        var json = JsonDocument.Parse("{}").RootElement.Clone();
        var modes = new ChatHeader(ChatStatus.Idle) { Model = "fake/m1", PermissionMode = "default", PermissionModes = [new ChatMode("default", "Runs tools freely", "x")], Statuses = [new ChatExtensionStatus("ext", "Turn 3")], Widgets = [new ChatWidget("w2", ["Top"], false), new ChatWidget("w1", ["A", "B"], true)] };
        chat.Snapshot.Add(new ChatItemPush("ws", "c", new ChatPermissionItem("xs1", 1, "s1", "extension", json) { Prompt = "Allow rm?", Options = [new("0", "Allow", "allow_once"), new("1", "Block", "reject_once")] }));
        chat.Snapshot.Add(new ChatHeaderPush("ws", "c", modes));
        chat.Header = modes;
        var view = new Tereditor.Plugins.Chat.UI.ChatView(new Tereditor.Plugins.Chat.UI.ChatEnvironment(chat, PiChat.Agent), "ws", "c");
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            Control? Find(string name) => view.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.Name == name);
            Require(Find("TerminalAgentFact_permission") is null, "One permission mode means no permission picker.");
            Require(Find("TerminalAgentFact_status_ext") is not null, "An extension's status shows as a chip.");
            Require(Find("ChatWidget_w2") is { IsEffectivelyVisible: true } && Find("ChatWidget_w1") is { IsEffectivelyVisible: true }, "Widgets show above and below the composer.");
            Require(Find("ChatWidget_w2")!.TranslatePoint(default, view)!.Value.Y < Find("ChatWidget_w1")!.TranslatePoint(default, view)!.Value.Y, "The above widget sits over the composer and the below one under it.");
            Require(Find("ChatPermOption_1") is Button, "A select card shows Pi's options.");
            Find("ChatPermOption_1")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Frame(window);
            Require(chat.Answers.Count == 1 && chat.Answers[0] is { RequestId: "s1", OptionId: "1" }, "Choosing an option answers the request by its id.");
            chat.Handler!(new ChatItemPush("ws", "c", new ChatPermissionItem("xs1", 1, "s1", "extension", json) { Prompt = "Allow rm?", Decision = ChatPermissionDecision.Denied, Options = [new("0", "Allow", "allow_once"), new("1", "Block", "reject_once")] }));

            chat.Handler!(new ChatItemPush("ws", "c", new ChatQuestionItem("xe1", 2, "e1", [new ChatQuestion("Edit", []) { Prefill = "Line 1\nLine 2", Multiline = true }])));
            Frame(window); Frame(window);
            var other = Find("ChatQuestionOther") as TextBox;
            Require(other is { AcceptsReturn: true, Text: "Line 1\nLine 2" }, "An editor card starts with Pi's prefill in a multi-line box.");
            chat.Header = modes with { PermissionModes = [new ChatMode("default", "Asks first", "x"), new ChatMode("auto", "Runs tools freely", "y")] };
            chat.Handler!(new ChatHeaderPush("ws", "c", chat.Header));
            Frame(window); Frame(window);
            // Pi's host offers one mode and ignores a mode change, so Pi declares no mode chip: even a header with two modes shows no picker.
            Require(Find("TerminalAgentFact_permission") is null, "A Pi chat never shows a permission picker.");
        }
        finally { window.Close(); }
    }

    private sealed class UiClient : Tereditor.Plugins.Chat.UI.IChatClient
    {
        public List<ChatPush> Snapshot { get; } = [];
        public Action<ChatPush>? Handler { get; private set; }
        public List<ChatAnswerParams> Answers { get; } = [];
        public ChatHeader Header { get; set; } = new(ChatStatus.Idle);

        public IDisposable Subscribe(ChatKey key, Action<ChatPush> handler)
        {
            Handler = handler;
            foreach (var push in Snapshot) handler(push);
            return new Release(() => Handler = null);
        }

        private sealed class Release(Action action) : IDisposable { public void Dispose() => action(); }

        public async ValueTask<TResult> RequestAsync<TParams, TResult>(PluginMethod<TParams, TResult> method, TParams parameters, CancellationToken cancellationToken = default)
        {
            if (parameters is ChatAnswerParams answer) Answers.Add(answer);
            await Task.Yield();
            object result = parameters is ChatOpenParams ? Header : new Ack();
            return (TResult)result;
        }
    }

    private static void Frame(Window window)
    {
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        using var frame = window.CaptureRenderedFrame();
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
    }

    // A fixture bun: `install` writes a package whose lock file names the pinned integrity (mode good), another one (bad) or waits (slow, hang);
    // `--bun <script> …` hands over to the fixture pi. It records its arguments, working directory and BUN_INSTALL.
    // The pinned Pi: downloaded once with Bun and checked against the pinned integrity, then run as `bun --bun cli.js`, never the system pi.
    internal static async Task Managed(string root)
    {
        var directory = Path.Combine(root, "pi-managed");
        Directory.CreateDirectory(directory);
        FakePi(directory);
        var bun = ManagedAgentChecks.FakeBun(directory, PiManaged.Package, PiManaged.Version, PiManaged.Integrity, "dist/bundle/cli.js", "pi");
        var calls = () => ManagedAgentChecks.Calls(directory);
        var resolution = ManagedAgentChecks.Resolution(directory);
        var install = Path.Combine(directory, "installs");
        var workspace = Path.Combine(directory, "workspace");
        Directory.CreateDirectory(workspace);
        var managed = new PiManaged(install, (_, _) => Task.FromResult(resolution), (_, _) => Task.FromResult(resolution));
        var empty = () => !Directory.Exists(install) || Directory.GetFileSystemEntries(install).Length == 0;

        Require(managed.Status(PiSources.Managed) is { Installed: false, Source: PiSources.Managed, PinnedVersion: PiManaged.Version, ManagedVersion: "", Installing: false }, "Before a download the managed Pi is pinned and not installed.");
        // A launch never downloads: with nothing downloaded, starting Pi fails with the sentence that points to Download, and Bun is never run.
        var notYet = await ManagedAgentChecks.Throws<InvalidOperationException>(() => managed.PrepareAsync(new PiSpawn("pi", workspace), (_, _) => { }));
        Require(notYet.Message == "Pi is not downloaded yet. Open Settings, choose Pi and press Download." && calls().Length == 0 && empty() && !managed.Running && managed.LastError.Length == 0,
            "Starting Pi with nothing downloaded starts no download and says to press Download: " + notYet.Message);
        Require(new PiSettings().Source == PiSources.System, "A fresh setup runs the system command.");
        Require(new PiSettings().Codemode, "A fresh Pi setting turns codemode on.");

        await ManagedAgentChecks.Download(managed, directory, PiManaged.Package, PiManaged.Version, workspace,
            () => managed.Status(PiSources.Managed) is var status ? (status.Installing, status.Progress, status.Error) : default);
        Require(managed.Status(PiSources.Managed) is { Installed: true, ManagedVersion: PiManaged.Version, Version: PiManaged.Version }, "The status shows the downloaded pinned Pi.");

        // The chat runs the pinned copy through Bun and nothing else.
        var tracked = new List<int>();
        var spawn = await managed.PrepareAsync(new PiSpawn("pi", workspace) { Model = "fake/m1", Codemode = true, Environment = new Dictionary<string, string> { ["PI_CODING_AGENT_DIR"] = Path.Combine(directory, "profile") } }, (runtime, id) => { Require(runtime == resolution, "The process is tracked against the Bun that ran it."); tracked.Add(id); });
        Require(spawn.Command == bun && spawn.Prefix.SequenceEqual(["--bun", managed.EntryPoint]) && spawn.Environment["BUN_INSTALL"] == Path.Combine(directory, "bun-home") && spawn.Environment["PI_CODING_AGENT_DIR"] == Path.Combine(directory, "profile"),
            "The managed launch is bun --bun cli.js with Bun's environment added to the model source's.");
        Require(spawn.Environment["PI_SKIP_VERSION_CHECK"] == "1" && spawn.Environment["PI_SELF_UPDATE_COMMAND"] == PiManaged.SelfUpdateCommand &&
            PiManaged.SelfUpdateCommand.Split(' ') is ["echo", ..] && PiManaged.SelfUpdateCommand.IndexOfAny(['&', '|', '<', '>', '^', '"', '{', '}', '%']) < 0,
            "The managed Pi checks for no newer version, and pi update only prints a sentence, on Windows too.");
        await using var session = new PiChatSession("ws", "managed", _ => { }, _ => { }, (_, _) => { });
        session.Begin(spawn);
        await session.StartAsync(spawn);
        await Until(() => session.Header.Status == ChatStatus.Idle, "The pinned Pi starts through Bun and the chat goes idle.");
        Require(calls().Contains($"--bun {managed.EntryPoint} --mode rpc --model fake/m1 --tools +codemode") && tracked.Count == 1, "Bun gets the script first and Pi's own arguments after it, and the process is tracked.");
        Require(File.ReadAllLines(Path.Combine(directory, "argv.txt")).Take(6).SequenceEqual(["--mode", "rpc", "--model", "fake/m1", "--tools", "+codemode"]), "Pi itself sees only its own arguments, codemode included.");
        await session.CloseAsync();

        var blocked = new PiSpawn("pi", workspace) { Blocked = "Central is not signed in." };
        Require(await managed.PrepareAsync(blocked, (_, _) => throw new InvalidOperationException("tracked")) == blocked, "A blocked launch is passed on unchanged, so it fails with its reason and starts no Bun.");

        var noBun = new PiManaged(install, (_, _) => throw new InvalidOperationException("A launch must not download Bun."), (_, _) => Task.FromResult(RuntimeResolution.Unavailable(RuntimeKind.Bun, PiManaged.NoBun)));
        var missing = await ManagedAgentChecks.Throws<InvalidOperationException>(() => noBun.PrepareAsync(new PiSpawn("pi", workspace), (_, _) => { }));
        Require(missing.Message == PiManaged.NoBun && missing.Message.Contains("Runtimes", StringComparison.Ordinal), "Without Bun the chat fails with the sentence that points to Runtimes and never falls back to the system Pi.");
        managed.Remove();
        Require(!Directory.Exists(install) && managed.InstalledVersion().Length == 0, "Remove deletes the downloaded Pi.");

        // The system source is unchanged.
        Require((await PiHost.ReadStatusAsync(new PiSettings { Command = FakePiPath(directory) }, managed)) is { Installed: true, Version: "0.99.1", Source: PiSources.System, PinnedVersion: PiManaged.Version }, "The system source still reads pi --version, and also reports the pin.");
    }

    private static string FakePiPath(string directory) => Path.Combine(directory, "pi");

    private static async Task Until(Func<bool> condition, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new InvalidOperationException("pi: " + message);
            await Task.Delay(25);
        }
    }

    internal static void Sessions(string root)
    {
        var sessions = Path.Combine(root, "pi-sessions");
        var cwd = "/work/project";
        var directory = Path.Combine(sessions, "--work-project--");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "a.jsonl"), "{\"type\":\"session\",\"id\":\"a\"}\n{\"type\":\"message\",\"message\":{\"role\":\"user\",\"content\":\"fix the build\"}}\n");
        File.WriteAllText(Path.Combine(directory, "b.jsonl"), "{\"type\":\"session\",\"id\":\"b\"}\n{\"type\":\"session_info\",\"name\":\"Named\"}\n");
        File.SetLastWriteTimeUtc(Path.Combine(directory, "a.jsonl"), DateTime.UtcNow.AddMinutes(-5));
        var host = new PiChatHost(null!, () => sessions);
        var list = host.ListSessions(cwd).Sessions;
        Require(list.Select(session => session.Title).SequenceEqual(["Named", "fix the build"]), "Past sessions list newest first, titled by name or first prompt.");
        Require(host.ListSessions("/elsewhere").Sessions.Count == 0, "A directory with no sessions lists none.");
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    // The pane's reads against a fixture home and project: which files a session loads, the trust gate, the nearest trust decision and the scope labels.
    // The Account tab shows the version and the trust state; the early-support badge is in the pane header. The chat header already shows the model.
    internal static void Account()
    {
        var snapshot = new PiConfigSnapshot("/work", "/agent", "not decided", "/agent/trust.json", [], [], [], false);
        var panel = PiConfigPanel.AccountSurface(snapshot, new PiStatus(true, "pi") { Version = "1.9.0" });
        var texts = panel.GetVisualDescendants().OfType<TextBlock>().ToArray();
        Require(!texts.Any(text => (text.Text ?? "").StartsWith("Model", StringComparison.Ordinal) || (text.Text ?? "").StartsWith("Thinking", StringComparison.Ordinal)),
            "The Account tab has no model or thinking row; the chat header shows them.");
        Require(Shown(panel, "PiVersion") == "1.9.0", "The Account tab shows the Pi version as omp's does.");
        var pinned = PiConfigPanel.AccountSurface(snapshot, new PiStatus(true, "managed") { Version = "1.7.0", Source = PiSources.Managed });
        Require(Shown(pinned, "PiVersion") == "1.7.0 (pinned, managed by tereditor)", "The pinned Pi's version says so, as omp's does.");
        var absent = PiConfigPanel.AccountSurface(snapshot, new PiStatus(false, "pi") { Detail = "pi was not found." }).GetLogicalDescendants().OfType<Control>().ToArray();
        Require(absent.OfType<TextBlock>().Single(text => text.Name == "PiMissingText").Text == "Pi is not installed. pi was not found." &&
            absent.OfType<TextBlock>().Any(text => text.Text == "tereditor uses the pi on your PATH and does not install it.") && absent.Any(control => control.Name == "PiInstall"),
            "A missing Pi reads as omp's missing state: the reason, where it comes from and the install link.");
        Require(!texts.Any(text => text.Text == "Early support"), "The Account tab no longer carries the early-support badge.");
        var pane = new PiConfigPanel(new AgentContextChecks.Fixture().Context(), "workspace");
        Require(pane.GetVisualDescendants().OfType<Border>().Count(border => border.Name == "PiEarlyBadge") == 1 && pane.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "Early support"),
            "The pane header shows the early-support badge above every tab, as omp's does.");
        Require(Shown(panel, "PiAccountTrust") == "not decided" && texts.Any(text => text.Text == "Set the trust with /trust in a Pi chat."), "The Account tab shows the trust state and where to change it.");
    }

    // The value of an Account row.
    private static string? Shown(Control root, string name) =>
        root.GetLogicalDescendants().OfType<Control>().Single(control => control.Name == name).GetLogicalDescendants().OfType<TextBlock>().Last().Text;

    internal static void Config(string root)
    {
        var fixture = Path.Combine(root, "config");
        if (Directory.Exists(fixture)) Directory.Delete(fixture, true);
        var home = Path.Combine(fixture, "home");
        var agent = Path.Combine(home, ".pi", "agent");
        var repo = Path.Combine(fixture, "repo");
        var cwd = Path.Combine(repo, "sub");
        Write(Path.Combine(agent, "AGENTS.md"), "user");
        Write(Path.Combine(agent, "CLAUDE.md"), "not read: AGENTS.md wins in one directory");
        Write(Path.Combine(agent, "extensions", "ext1.ts"), "");
        Write(Path.Combine(agent, "skills", "s1", "SKILL.md"), "");
        Write(Path.Combine(agent, "prompts", "p1.md"), "");
        Write(Path.Combine(agent, "mcp.json"), """{"mcpServers":{"docs":{}}}""");
        Write(Path.Combine(agent, "settings.json"), """{"defaultProjectTrust":"ask","packages":["npm:@user/pkg"]}""");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        Write(Path.Combine(repo, "AGENTS.override.md"), "repo");
        Write(Path.Combine(cwd, ".pi", "extensions", "pext.ts"), "");
        Write(Path.Combine(cwd, ".pi", "prompts", "pp.md"), "");
        Write(Path.Combine(cwd, ".pi", "mcp.json"), """{"mcpServers":{"proj":{}}}""");
        Write(Path.Combine(cwd, ".pi", "settings.json"), """{"packages":[{"source":"git:github.com/x/y"}],"theme":"dark"}""");
        Write(Path.Combine(repo, ".agents", "skills", "a1", "SKILL.md"), "");
        Directory.CreateDirectory(cwd);
        var trustFile = Path.Combine(agent, "trust.json");
        var roots = new PiConfigRoots(agent, home, cwd);

        PiConfigSnapshot Read(Dictionary<string, bool> decisions, bool chat = false)
        {
            File.WriteAllText(trustFile, System.Text.Json.JsonSerializer.Serialize(decisions));
            var commands = new[] { new PiConfigCommand("review", "prompt", "Review") };
            return PiConfigReader.Read(roots, chat ? commands : [], chat);
        }
        // Only what sits under this fixture, so a machine's own parent directories never change the answer.
        IEnumerable<PiConfigItem> Under(PiConfigSnapshot snapshot, string kind) => snapshot.Items.Where(item => item.Kind == kind && item.Path.StartsWith(fixture, StringComparison.Ordinal));
        string Names(IEnumerable<PiConfigItem> items) => string.Join(",", items.Select(item => item.Name + "/" + item.Scope + "/" + item.Loaded));

        var trusted = Read(new() { [repo] = true }, chat: true);
        Require(trusted.Trust == "trusted" && trusted.ChatOpen && trusted.Commands.Single().Name == "review",
            "A trusted project reads as trusted, and the open chat's model, thinking level and commands come with it.");
        Require(Names(Under(trusted, PiConfigKinds.Context)) == "AGENTS.md/user/True,AGENTS.override.md/project/True",
            "One context file per directory, the agent directory's first, and the project's override in its own directory.");
        Require(Names(Under(trusted, PiConfigKinds.Extension)) == "ext1.ts/user/True,pext.ts/project/True", "Extensions come from the agent directory and from .pi, when the project is trusted.");
        Require(Names(Under(trusted, PiConfigKinds.Skill)) == "s1/user/True,a1/project/True", "Skills come from the agent directory and from .agents/skills up to the repository root.");
        Require(Names(Under(trusted, PiConfigKinds.Prompt)) == "p1/user/True,pp/project/True", "Prompt templates come from the agent directory and from .pi/prompts.");
        Require(Names(Under(trusted, PiConfigKinds.Mcp)) == "docs/user/True,proj/project/True", "MCP servers come from both mcp.json files.");
        Require(Names(Under(trusted, PiConfigKinds.Package)) == "npm:@user/pkg/user/True,git:github.com/x/y/project/True", "Packages come from both settings files.");
        Require(trusted.Settings.Any(setting => setting.Key == "theme" && setting.Scope == PiScopes.Project && setting.Loaded), "A project setting is listed once the project is trusted.");

        var declined = Read(new() { [repo] = false });
        Require(declined.Trust == "not trusted", "A declined project reads as not trusted.");
        Require(Under(declined, PiConfigKinds.Extension).Single(item => item.Name == "pext.ts") is { Loaded: false, Detail: "Not loaded: this project is not trusted." },
            "A declined project's extension is listed as not loaded.");
        Require(Under(declined, PiConfigKinds.Mcp).Single(item => item.Path.Contains(Path.Combine(".pi", "mcp.json"), StringComparison.Ordinal)) is { Loaded: false, Name: "mcp.json" }, "A declined project's mcp.json is listed as not loaded, with none of its servers.");
        Require(Under(declined, PiConfigKinds.Context).Single(item => item.Name == "AGENTS.override.md") is { Loaded: true }, "Context files load regardless of trust.");
        Require(declined.Settings.Any(setting => setting.Key == "theme" && !setting.Loaded), "A declined project's setting is not loaded.");

        var undecided = Read(new());
        Require(undecided.Trust == "not decided" && Under(undecided, PiConfigKinds.Skill).Any(item => item.Name == "a1" && item.Detail.StartsWith("Not loaded until the project is trusted", StringComparison.Ordinal)),
            "With no decision, the project's resources wait for /trust.");

        // The closest decision wins: a parent's trust covers the project unless the project has its own.
        var inherited = Read(new() { [fixture] = true });
        Require(inherited.Trust == "trusted", "A parent directory's trust decision applies to the project below it.");
        var nearer = Read(new() { [fixture] = true, [repo] = false });
        Require(nearer.Trust == "not trusted", "The nearest decision wins over a parent's.");

        Require(PiScopes.Label(PiScopes.Project) == "PROJECT" && PiScopes.Label(PiScopes.User) == "USER" && PiScopes.Label(PiScopes.Tereditor) == "TEREDITOR", "Scope labels are USER, PROJECT and TEREDITOR; -l maps to PROJECT.");
        var contributed = new Dictionary<string, string> { ["PI_CODING_AGENT_DIR"] = "/contributed" };
        Require(PiConfigReader.AgentDir(contributed, "/environment", home) == "/contributed"
            && PiConfigReader.AgentDir(new Dictionary<string, string>(), "/environment", home) == "/environment"
            && PiConfigReader.AgentDir(new Dictionary<string, string>(), null, home) == agent,
            "The agent directory follows the model source, then PI_CODING_AGENT_DIR, then ~/.pi/agent.");
        File.Delete(trustFile);
    }

    // Install and remove argument building, and one run of a fake pi that records its arguments and working directory.
    internal static async Task Packages(string root)
    {
        Require(PiPackages.ValidSource("npm:@s/p") && !PiPackages.ValidSource("-x") && !PiPackages.ValidSource("a b") && !PiPackages.ValidSource(""), "A package source is one argument and not a flag.");
        Require(PiPackages.Arguments("install", "npm:@s/p", false).SequenceEqual(["install", "npm:@s/p"])
            && PiPackages.Arguments("remove", "npm:@s/p", true).SequenceEqual(["remove", "npm:@s/p", "-l"]), "Install and remove take the source, and -l for the project.");
        var dir = Path.Combine(root, "packages");
        Directory.CreateDirectory(dir);
        var script = Path.Combine(dir, "pi");
        File.WriteAllText(script, """
            #!/bin/sh
            printf '%s\n' "$@" > "$(dirname "$0")/argv.txt"
            pwd > "$(dirname "$0")/cwd.txt"
            if [ "$2" = "npm:fail" ]; then echo "no such package"; exit 3; fi
            echo "installed"
            """);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var done = await PiPackages.RunAsync(new PiSpawn(script, dir), PiPackages.Arguments("install", "npm:@s/p", true), CancellationToken.None);
        Require(done.Ok && done.Output == "installed", "A successful install reports its output.");
        Require(File.ReadAllText(Path.Combine(dir, "argv.txt")) == "install\nnpm:@s/p\n-l\n", "The install runs pi with the verb, the source and -l, and nothing else.");
        Require(Path.GetFileName(File.ReadAllText(Path.Combine(dir, "cwd.txt")).Trim()) == "packages", "Pi runs in the workspace directory.");
        var failed = await PiPackages.RunAsync(new PiSpawn(script, dir), PiPackages.Arguments("install", "npm:fail", false), CancellationToken.None);
        Require(!failed.Ok && failed.Output.Contains("no such package", StringComparison.Ordinal), "A failed install reports pi's message and is not ok.");
        var blocked = await PiPackages.RunAsync(new PiSpawn(script, dir) { Blocked = "Blocked by the model source." }, PiPackages.Arguments("remove", "npm:@s/p", false), CancellationToken.None);
        Require(!blocked.Ok && blocked.Output == "Blocked by the model source.", "A blocked launch runs nothing and says why.");

        // One change at a time through the agents' shared runner; Cancel and the time bound kill the process tree.
        File.WriteAllText(script, """
            #!/bin/sh
            printf '%s\n' "$@" >> "$(dirname "$0")/calls.txt"
            if [ "$2" = "hang-source" ]; then sleep 271; fi
            echo "done $1 $2"
            """);
        var changes = new Tereditor.Plugins.Agent.Host.AgentChanges();
        Task<PiPackageResult> Change(string source) => changes.RunAsync(cancel => PiPackages.RunAsync(new PiSpawn(script, dir), PiPackages.Arguments("install", source, false), cancel),
            busy => new PiPackageResult(false, busy), canceled => new PiPackageResult(false, canceled), CancellationToken.None);
        var hanging = Change("hang-source");
        await Until(() => File.Exists(Path.Combine(dir, "calls.txt")) && File.ReadAllText(Path.Combine(dir, "calls.txt")).Contains("hang-source", StringComparison.Ordinal), "the hanging install started");
        Require(changes.Busy && await Change("other") is { Ok: false, Output: "Another change is still running." }, "One package change runs at a time.");
        Require(!File.ReadAllText(Path.Combine(dir, "calls.txt")).Contains("other", StringComparison.Ordinal), "A refused second change starts no Pi.");
        changes.Cancel();
        var canceled = await hanging;
        Require(canceled is { Ok: false, Output: "Canceled." } && !changes.Busy, "Cancel stops a running install: " + canceled.Output);
        Require(!SleepRuns("sleep 271"), "The canceled Pi's process tree is gone.");
        var limit = PiPackages.Limit;
        PiPackages.Limit = TimeSpan.FromSeconds(1);
        try
        {
            var stopped = await Change("hang-source");
            Require(!stopped.Ok && stopped.Output == "Pi ran past 1 second and was stopped.", "The time bound stops a hanging install: " + stopped.Output);
        }
        finally { PiPackages.Limit = limit; }
        Require(!SleepRuns("sleep 271"), "The stopped Pi's process tree is gone.");
    }

    internal static bool SleepRuns(string line)
    {
        try
        {
            using var ps = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ps", ["-eo", "args"]) { RedirectStandardOutput = true })!;
            var text = ps.StandardOutput.ReadToEnd();
            ps.WaitForExit(5000);
            return text.Split('\n').Any(row => row.Trim() == line);
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    // A Context row opens its file from its path link only.
    internal static void ContextRows()
    {
        const string file = "/ws/AGENTS.md";
        var opened = new List<string>();
        var editors = DispatchProxy.Create<IPluginEditors, Stub>();
        ((Stub)(object)editors).Handle = (method, args) => { opened.Add((string)args![1]!); return Activator.CreateInstance(method.ReturnType); };
        var snapshot = new PiConfigSnapshot("/ws", "/agent", "trusted", "/agent/trust.json",
            [new PiConfigItem(PiConfigKinds.Context, PiScopes.User, "AGENTS.md", file, true, "")], [], [], false);
        var notices = new List<string>();
        var context = DispatchProxy.Create<IPluginUIContext, Stub>();
        ((Stub)(object)context).Handle = (method, args) =>
        {
            if (method.Name == "get_Editors") return editors;
            if (method.Name == nameof(IPluginUIContext.Notify)) { notices.Add((string)args![1]!); return null; }
            if (method.ReturnType == typeof(IDisposable)) return Stream.Null; // A subscription that never reports.
            if (method.ReturnType.IsGenericType && method.ReturnType.GetGenericArguments()[0] == typeof(PiConfigSnapshot)) return Activator.CreateInstance(method.ReturnType, snapshot);
            if (method.Name == nameof(IPluginUIContext.Host)) return AgentPaneChecks.NoHost();
            return Activator.CreateInstance(method.ReturnType);
        };
        var panel = new PiConfigPanel(context, "ws");
        var host = new Window { Width = 400, Height = 300, Content = panel };
        host.Show();
        try
        {
            static void Pump(Func<bool>? ready = null)
            {
                for (var pass = 0; pass < 300 && !(ready?.Invoke() ?? false); pass++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
                Dispatcher.UIThread.RunJobs();
            }
            Pump(() => panel.GetLogicalDescendants().OfType<DockPanel>().Any(candidate => candidate.Name == "PiConfigItem"));
            var row = panel.GetLogicalDescendants().OfType<DockPanel>().Single(candidate => candidate.Name == "PiConfigItem");
            Require(panel.GetLogicalDescendants().OfType<TextBlock>().Any(block => block.Text == "Click a file path to open it"),
                "The Context hint reads \"Click a file path to open it\".");
            var title = row.GetVisualDescendants().OfType<TextBlock>().First(text => text.Text == "AGENTS.md");
            var point = title.TranslatePoint(new Point(2, 2), host)!.Value;
            host.MouseDown(point, MouseButton.Left);
            host.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Require(opened.Count == 0, "A click on a Context row outside its path opens nothing.");
            LinkHitArea.Check(host, row.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "SourcePath"), () => opened.Count, "A Pi Context row");
            Require(opened.SequenceEqual([file]), "A click on a Context row's path opens its file.");
            Pump(() => notices.Count > 0);
            // The stand-in editors open nothing.
            Require(notices.SequenceEqual(["Couldn't open " + file]), "A file that cannot be opened is said in a notice.");
        }
        finally { host.Close(); }
    }

    // The pane over the real plugin host and a fixture pi. Opened before any chat, it follows without a click a chat that opens,
    // ends, comes back and closes, and a workspace switch. Its hint wraps.
    internal static void PaneLive(string root)
    {
        if (OperatingSystem.IsWindows()) return;
        UiChecks.EnsureHeadlessApp();
        var directory = Path.Combine(root, "pi-pane");
        var fake = FakePi(directory);
        var project = Path.Combine(directory, "project");
        Directory.CreateDirectory(project);
        var previous = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR");
        Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", Path.Combine(directory, "agent"));
        var stateDirectory = Path.Combine(directory, "state");
        var state = new HostStateStore(stateDirectory);
        var runtime = new PluginRuntime(new()
        {
            StateDirectory = stateDirectory,
            State = state,
            Builtins = [(PiManifest.Manifest, new PiHost())],
            Worktrees = (_, _) => Task.FromResult<IReadOnlyList<WorktreeInfo>>([]),
            Log = (_, _, _) => { }
        });
        static void Off(Func<Task> work) => Task.Run(work).GetAwaiter().GetResult();
        async Task<T> Ask<P, T>(PluginMethod<P, T> method, P parameters) =>
            PluginJson.Convert<T>(await runtime.CallAsync(new("pi", method.Name, parameters, "pane-check")));
        T Call<P, T>(PluginMethod<P, T> method, P parameters) => Task.Run(() => Ask(method, parameters)).GetAwaiter().GetResult();
        var listening = new List<CancellationTokenSource>();
        var versionReads = 0;
        var context = DispatchProxy.Create<IPluginUIContext, Stub>();
        ((Stub)(object)context).Handle = (method, args) =>
        {
            if (method.Name == nameof(IPluginUIContext.Subscribe))
                return typeof(PiChecks).GetMethod(nameof(Relay), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(method.GetGenericArguments()).Invoke(null, [runtime, listening, args![0], args[1]]);
            if (args is [_, PiConfigParams config, ..]) return new ValueTask<PiConfigSnapshot>(Ask(PiContract.Config, config));
            if (args is [_, PiNoParams none, ..]) { Interlocked.Increment(ref versionReads); return new ValueTask<PiStatus>(Ask(PiContract.Status, none)); }
            return null;
        };
        Window? window = null;
        try
        {
            Off(async () =>
            {
                await state.ChangeAsync([HostStateChange.OpenProject(project)]);
                await runtime.Start();
                await state.ChangeAsync([HostStateChange.PluginSettings("pi", JsonSerializer.Serialize(new { enabled = true, command = fake }))]);
                await runtime.Schedule();
            });
            var panel = new PiConfigPanel(context, project);
            panel.ShowTab(AgentPaneTab.Capabilities);
            window = new Window { Width = 300, Height = 600, FontFamily = Ui.InterfaceFont, Content = panel };
            window.Show();
            void Wait(Func<bool> ready, string what)
            {
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (true)
                {
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    if (ready()) return;
                    Require(DateTime.UtcNow < deadline, what);
                    Thread.Sleep(10);
                }
            }
            IEnumerable<TextBlock> Texts() => panel.GetVisualDescendants().OfType<TextBlock>();
            TextBlock? Hint() => Texts().FirstOrDefault(text => text.Text?.StartsWith("Open a Pi chat", StringComparison.Ordinal) == true);
            bool Listed() => Texts().Any(text => text.Text == "/skill:x");
            bool NoChat() => Hint() is not null && !Listed();

            Wait(NoChat, "With no chat the Capabilities tab says to open one.");
            var hint = Hint()!;
            Require(hint.TextWrapping == TextWrapping.Wrap && hint.TextTrimming == TextTrimming.None && hint.Bounds.Height > 24, "The hint wraps instead of ending in an ellipsis.");
            Require(!Texts().Any(text => text.Text == "COMMANDS"), "With no commands there is no COMMANDS band.");
            var versions = Volatile.Read(ref versionReads);

            Call(ChatContract.Open, new ChatOpenParams(project, "chat-pane"));
            Wait(Listed, "A chat that opens lists its commands in the pane already shown.");
            Wait(() => Texts().Any(text => text.Text?.StartsWith("Added by tereditor", StringComparison.Ordinal) == true), "The Capabilities tab shows the open chat's tereditor server.");

            try { Call(ChatContract.Send, new ChatSendParams(project, "chat-pane", "quit-now")); }
            catch (Exception error) when (error is PluginCallException or InvalidOperationException) { }
            Wait(NoChat, "A Pi that ends leaves no commands behind.");
            Call(ChatContract.Open, new ChatOpenParams(project, "chat-pane"));
            Wait(Listed, "A chat opened again, as a restored tab does, lists its commands.");
            Require(Volatile.Read(ref versionReads) == versions, "A chat's changes do not run pi --version again.");

            panel.Retarget(Path.Combine(directory, "other"));
            window.UpdateLayout();
            Require(!Listed(), "A switch to another workspace drops the old commands at once.");
            Wait(NoChat, "A workspace without a chat says to open one.");
            panel.Retarget(project);
            Wait(Listed, "Switching back lists the open chat's commands.");

            Call(ChatContract.Close, new ChatKey(project, "chat-pane"));
            Wait(NoChat, "A closed chat leaves no commands behind.");
            window.Content = null;
            Dispatcher.UIThread.RunJobs();
            Require(listening.Count > 0 && listening.All(stop => stop.IsCancellationRequested), "A pane taken off screen stops listening.");
        }
        finally
        {
            window?.Close();
            Off(async () => await runtime.DisposeAsync());
            Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", previous);
        }
    }

    // A plugin channel of the real host, as the UI's subscription would deliver it.
    private static IDisposable Relay<T>(PluginRuntime runtime, List<CancellationTokenSource> listening, PluginChannelSpec channel, Action<T> handler)
    {
        var stop = new CancellationTokenSource();
        listening.Add(stop);
        var pushes = runtime.SubscribeAsync(new("pi", channel.Name, null, "pane-check"), stop.Token);
        _ = Task.Run(async () =>
        {
            try { await foreach (var payload in pushes) handler(PluginJson.Convert<T>(payload!)); }
            catch (OperationCanceledException) { }
        });
        return new Unsubscribe(stop);
    }

    private sealed class Unsubscribe(CancellationTokenSource stop) : IDisposable
    {
        public void Dispose() => stop.Cancel();
    }

    internal class Stub : DispatchProxy
    {
        internal Func<MethodInfo, object?[]?, object?>? Handle { get; set; }
        // The host view is never null in the app: a check that scripts none gets an empty window.
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            Handle!(method!, args) ?? (method!.Name == nameof(IPluginUIContext.Host) ? AgentPaneChecks.NoHost() : null);
    }

    internal static async Task Run(string root)
    {
        Manifest();
        Fold();
        Sessions(root);
        await Session(root);
        await ExtensionUi(root);
        await Managed(root);
        Config(root);
        await Packages(root);
        await TabLink();
    }

    // A browser tab's Pi runs in the page: the chat hands it the variables launch contributions set (Model providers names the key
    // store there), and a command setting left from elsewhere does not cost it the contributions.
    internal static async Task TabLink()
    {
        Require(PiChatHost.TakesContributions(false, "pi") && PiChatHost.TakesContributions(true, "/opt/own-pi") && !PiChatHost.TakesContributions(false, "/opt/own-pi"),
            "Off a tab, only the plain pi and the pinned Pi take launch contributions.");
        var previous = PiLinks.InTab;
        IReadOnlyDictionary<string, string>? received = null;
        PiLinks.InTab = (_, _, _, _, environment, _) => { received = environment; throw new InvalidOperationException("The check's tab has no Pi."); };
        try
        {
            Require(PiChatHost.TakesContributions(false, "/opt/own-pi"), "A tab's Pi takes the launch contributions whatever the command setting says.");
            var session = new PiChatSession("ws", "tab-chat", _ => { }, _ => { }, (_, _) => { });
            var spawn = new PiSpawn("/opt/own-pi", "/workspace/project") { Environment = new Dictionary<string, string> { ["PI_TAB_PROVIDER_KEYS"] = "/home/web_user/.tereditor/providers/keys" } };
            session.Begin(spawn);
            await session.StartAsync(spawn);
            Require(received is { } seen && seen.GetValueOrDefault("PI_TAB_PROVIDER_KEYS") == "/home/web_user/.tereditor/providers/keys", "The tab's Pi receives the contributed variables.");
        }
        finally { PiLinks.InTab = previous; }
    }

    // Every text row of the Context tab starts at its row title's left edge, and the heading and notes sit at the pane's inset of 8.
    internal static void ContextInsets()
    {
        UiChecks.EnsureHeadlessApp();
        var snapshot = new PiConfigSnapshot("/work", "/home/agent", "not decided", "/home/agent/trust.json",
            [
                new PiConfigItem(PiConfigKinds.Context, PiScopes.User, "AGENTS.md", "/home/agent/AGENTS.md", true, ""),
                new PiConfigItem(PiConfigKinds.Skill, PiScopes.Project, "a1", "/work/.agents/skills/a1/SKILL.md", false, "Not loaded until the project is trusted.")
            ], [], [], false);
        var panel = new PiConfigPanel(ConfigContext.For(snapshot), "workspace");
        var window = new Window { Width = 420, Height = 600, Content = panel };
        window.Show();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!panel.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "AGENTS.md") && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        double LeftOf(Visual visual) => visual.TranslatePoint(default, panel)!.Value.X;
        var body = panel.GetVisualDescendants().OfType<ScrollViewer>().Single(scroll => scroll.Name == "PiConfigBody");
        var rows = panel.GetVisualDescendants().OfType<DockPanel>().Where(row => row.Name == "PiConfigItem").ToList();
        Require(rows.Count == 1, "The Context tab lists the instruction files only; the skill is on the Capabilities tab.");
        foreach (var row in rows)
        {
            var title = row.GetVisualDescendants().OfType<TextBlock>().First(text => DockPanel.GetDock(text) != Dock.Right);
            foreach (var text in row.GetVisualDescendants().OfType<TextBlock>())
            {
                if (text == title || DockPanel.GetDock(text) == Dock.Right) continue;
                if (text.GetVisualAncestors().TakeWhile(ancestor => ancestor != row).OfType<WrapPanel>().Any()) continue;
                Require(Math.Abs(LeftOf(text) - LeftOf(title)) < 0.5,
                    $"The text \"{text.Text}\" starts at {LeftOf(text)}, not under its row title \"{title.Text}\" at {LeftOf(title)}.");
            }
        }
        var inRows = rows.SelectMany(row => row.GetVisualDescendants().OfType<TextBlock>()).ToHashSet();
        foreach (var text in body.GetVisualDescendants().OfType<TextBlock>().Where(text => !string.IsNullOrEmpty(text.Text) && !inRows.Contains(text)))
            Require(Math.Abs(LeftOf(text) - 8) < 0.5, $"The text \"{text.Text}\" starts at {LeftOf(text)}, not at the pane's inset of 8.");
        window.Close();
    }

    // A stand-in for the host: answers the config read with a fixed snapshot and the version probe with nothing.
    private class ConfigContext : DispatchProxy
    {
        private PiConfigSnapshot? snapshot;

        internal static IPluginUIContext For(PiConfigSnapshot snapshot)
        {
            var proxy = (ConfigContext)(object)DispatchProxy.Create<IPluginUIContext, ConfigContext>()!;
            proxy.snapshot = snapshot;
            return (IPluginUIContext)(object)proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == nameof(IPluginUIContext.RequestAsync) && method.ReturnType.IsGenericType)
            {
                var result = method.ReturnType.GetGenericArguments()[0];
                var value = result == typeof(PiConfigSnapshot) ? snapshot : null;
                return Activator.CreateInstance(method.ReturnType, new object?[] { value });
            }
            if (method?.Name == nameof(IPluginUIContext.Host)) return AgentPaneChecks.NoHost();
            return null;
        }
    }
}