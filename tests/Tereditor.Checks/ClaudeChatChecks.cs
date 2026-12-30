using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.ClaudeCode.Host;
using Tereditor.Plugins.ClaudeCode.Host.Chat;

namespace Tereditor.Checks;

/// <summary>Chat mode's host half, against a scripted stand-in for the claude CLI that speaks the stream-json protocol.</summary>
internal static partial class ClaudeChatChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Terminals(TerminalRef terminal) : IPluginTerminalSeams
    {
        public Func<TerminalRef, IReadOnlyDictionary<string, string>>? EnvironmentContributor { get; set; }
        public Func<TerminalRef, CancellationToken, ValueTask>? EnvironmentPreparer { get; set; }
        public Action<TerminalEvent>? Lifecycle { get; set; }
        public Func<TerminalRef, TerminalPrefill?>? RevivePrefill { get; set; }
        public Func<TerminalRef, TerminalPrefill, Action?>? ReviveGate { get; set; }
        public Action<string, TerminalRef?>? SessionClosed { get; set; }
        public string Token(TerminalRef owner) => "chat-fixture-token";
        public TerminalRef? ForToken(string token) => token == "chat-fixture-token" ? terminal : null;
        public void Write(TerminalRef owner, string data) { }
        public IReadOnlyList<TerminalProcess> List() => [];
        public string? WorkspaceForProcess(int pid) => null;
    }

    // Answers the protocol from a shell loop: every user prompt gets a scripted turn chosen by a word in its text, and the
    // control requests get their success responses (set_model after a delay, so the check can see the header hold still).
    internal const string FakeClaude = """
        #!/bin/bash
        D=$(cd "$(dirname "$0")" && pwd)
        # The host's own usage reads (auth status, /usage) are not chat spawns.
        case "$*" in "auth "*|*" /usage") exit 1 ;; esac
        echo "$*" >> "$D/args.log"
        # The CLI starts its TUI on a terminal stdin; a chat child must always get a pipe.
        [ -t 0 ] && echo tty >> "$D/tty.log"
        sleep 300 >/dev/null 2>&1 &
        # The plugin also runs the command for its own queries (--help); only a chat's start names the grandchild to check.
        case "$*" in *stream-json*) echo $! > "$D/grandchild.pid" ;; esac
        SID=$(echo "$*" | sed -n 's/.*--session-id \([^ ]*\).*/\1/p')
        [ -z "$SID" ] && SID=$(echo "$*" | sed -n 's/.*--resume \([^ ]*\).*/\1/p')
        MODEL=$(echo "$*" | sed -n 's/.*--model \([^ ]*\).*/\1/p'); [ -z "$MODEL" ] && MODEL=fake-model
        MODE=$(echo "$*" | sed -n 's/.*--permission-mode \([^ ]*\).*/\1/p'); [ -z "$MODE" ] && MODE=default
        EFFORT=$(echo "$*" | sed -n 's/.*--effort \([^ ]*\).*/\1/p')
        env | grep -E '^(TEREDITOR_UI_LAUNCH|TEREDITOR_MCP_URL|CLAUDE_CODE_SSE_PORT)=' | sort >> "$D/env.log"
        # A check can script a failed start: the exit code and what the child says on stderr.
        if [ -f "$D/exit" ]; then case "$*" in *stream-json*) [ -f "$D/stderr" ] && cat "$D/stderr" >&2; exit "$(cat "$D/exit")" ;; esac; fi
        emit() { printf '%s\n' "$1"; }
        rid() { echo "$1" | sed 's/.*"request_id":"\([^"]*\)".*/\1/'; }
        ok() { local body="${2:-"{}"}"; emit "{\"type\":\"control_response\",\"response\":{\"subtype\":\"success\",\"request_id\":\"$1\",\"response\":$body}}"; }
        result() { emit "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"duration_ms\":12,\"num_turns\":1,\"result\":\"done\",\"total_cost_usd\":0.25,\"uuid\":\"res-$RANDOM\",\"usage\":{\"input_tokens\":3,\"output_tokens\":4},\"modelUsage\":{\"fake-model\":{\"contextWindow\":200000}}}"; }
        emit "{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"$SID\",\"model\":\"$MODEL\",\"permissionMode\":\"$MODE\",\"cwd\":\"$PWD\",\"claude_code_version\":\"9.9\",\"slash_commands\":[\"compact\",\"fix\"],\"skills\":[\"fix\"],\"agents\":[\"Explore\"],\"mcp_servers\":[{\"name\":\"m\",\"status\":\"connected\"}]}"
        fails() { emit "{\"type\":\"control_response\",\"response\":{\"subtype\":\"error\",\"request_id\":\"$1\",\"error\":\"$2\",\"error_code\":\"$3\"}}"; }
        # The MCP servers live in files, so every running claude sees the same ones, and a check changes a state by writing its file.
        key() { echo "$1" | sed 's/.*"serverName":"\([^"]*\)".*/\1/' | tr -c 'a-zA-Z0-9\n' _; }
        state() { cat "$D/mcp.$1" 2>/dev/null || echo "$2"; }
        while IFS= read -r line; do
          case "$line" in *'"subtype":"mcp_'*) echo "$line" >> "$D/mcp.log" ;; esac
          case "$line" in
            *'"subtype":"mcp_status"'*)
              ok "$(rid "$line")" "{\"mcpServers\":[{\"name\":\"sentry\",\"status\":\"$(state sentry needs-auth)\",\"scope\":\"user\",\"config\":{\"type\":\"http\",\"url\":\"https://mcp.example.com/mcp?key=URLSECRET\",\"headers\":{\"X-Mine\":\"HEADERSECRET\"}}},{\"name\":\"claude.ai Linear\",\"status\":\"$(state claude_ai_Linear needs-auth)\",\"source\":\"claudeai\",\"config\":{\"type\":\"claudeai-proxy\",\"url\":\"https://mcp.linear.app/mcp\",\"id\":\"srv\"}},{\"name\":\"files\",\"status\":\"$(state files connected)\",\"config\":{\"type\":\"stdio\",\"command\":\"files\",\"env\":{\"K\":\"ENVSECRET\"}}},{\"name\":\"broken\",\"status\":\"$(state broken failed)\",\"error\":\"Connection refused\",\"config\":{\"type\":\"http\",\"url\":\"https://broken.example/mcp\"}}]}" ;;
            *'"subtype":"mcp_authenticate"'*)
              K=$(key "$line")
              if [ -f "$D/auth-error" ]; then fails "$(rid "$line")" "$(cat "$D/auth-error")" "$(cat "$D/auth-code" 2>/dev/null)"
              elif [ -f "$D/auth-url" ]; then ok "$(rid "$line")" "{\"authUrl\":\"$(cat "$D/auth-url")\",\"requiresUserAction\":true}"
              elif [ "$K" = claude_ai_Linear ]; then ok "$(rid "$line")" '{"authUrl":"https://claude.ai/api/organizations/org/mcp/start-auth/srv?product_surface=sdk-cli","requiresUserAction":true,"callbackExpected":false}'
              else ok "$(rid "$line")" '{"authUrl":"https://auth.example.com/authorize?state=STATESECRET&redirect_uri=http%3A%2F%2Flocalhost%3A4321%2Fcallback","requiresUserAction":true,"callbackExpected":true,"state":"STATESECRET","callbackPort":4321}'; fi ;;
            *'"subtype":"mcp_reconnect"'*)
              K=$(key "$line")
              [ -f "$D/reconnect.$K" ] && mv "$D/reconnect.$K" "$D/mcp.$K"
              case "$(state "$K" needs-auth)" in
                connected) ok "$(rid "$line")" ;;
                needs-auth) fails "$(rid "$line")" "Server status: needs-auth" mcp_server_needs_auth ;;
                *) fails "$(rid "$line")" "Connection refused" mcp_server_failed ;;
              esac ;;
            *'"subtype":"mcp_toggle"'*)
              K=$(key "$line")
              case "$line" in *'"enabled":true'*) echo connected > "$D/mcp.$K" ;; *) echo disabled > "$D/mcp.$K" ;; esac
              ok "$(rid "$line")" ;;
            # A /btw side question: answered at once, while a turn runs too, unless it asks to linger; a cancel ends a lingering one.
            *'"subtype":"side_question"'*)
              echo "$line" >> "$D/side.log"
              emit "{\"type\":\"system\",\"subtype\":\"control_request_progress\",\"request_id\":\"$(rid "$line")\",\"status\":\"started\"}"
              case "$line" in *linger*) ;; *) ok "$(rid "$line")" '{"response":"Side **answer**","synthetic":false}' ;; esac ;;
            *'"type":"control_cancel_request"'*)
              echo "$line" >> "$D/cancel.log"
              emit "{\"type\":\"control_response\",\"response\":{\"subtype\":\"error\",\"request_id\":\"$(rid "$line")\",\"error\":\"Side question cancelled\"}}" ;;
            *'"subtype":"initialize"'*) ok "$(rid "$line")" '{"models":[{"value":"fake-model","displayName":"Fake","description":"d","supportedEffortLevels":["low","high"]},{"value":"new-model","displayName":"New"},{"value":"fable","displayName":"Fable 5.2","description":"For your toughest challenges","supportedEffortLevels":["low","medium","max"]},{"value":"claude-sonnet-5-5","displayName":"Sonnet 5.5"}],"commands":[{"name":"compact","description":"Compact"},{"name":"fix","description":"Fix","argumentHint":"<x>"}]}' ;;
            *'"subtype":"set_model"'*) echo "$line" >> "$D/setmodel.log"; sleep 0.5; ok "$(rid "$line")" ;;
            *'"subtype":"set_permission_mode"'*) ok "$(rid "$line")" ;;
            *'"subtype":"apply_flag_settings"'*)
              E=$(echo "$line" | sed 's/.*"effortLevel":"\([^"]*\)".*/\1/')
              if [ "$E" = "legacy" ]; then emit "{\"type\":\"control_response\",\"response\":{\"subtype\":\"error\",\"request_id\":\"$(rid "$line")\",\"error\":\"Unsupported control request subtype\"}}"
              else EFFORT=$E; ok "$(rid "$line")"; fi ;;
            *'"subtype":"get_settings"'*) ok "$(rid "$line")" "{\"applied\":{\"effort\":\"$EFFORT\"}}" ;;
            *'"subtype":"stop_task"'*) ok "$(rid "$line")" ;;
            *'"subtype":"cancel_async_message"'*)
              CU=$(echo "$line" | sed 's/.*"message_uuid":"\([^"]*\)".*/\1/')
              if grep -q "$CU" "$D/taken.txt" 2>/dev/null; then ok "$(rid "$line")" '{"cancelled":false}'; else ok "$(rid "$line")" '{"cancelled":true}'; fi ;;
            *'"subtype":"interrupt"'*) ok "$(rid "$line")"; result ;;
            *'"type":"user"'*)
              echo "$line" >> "$D/users.log"
              case "$line" in *'"type":"image"'*) echo "$line" > "$D/image.txt";; esac
              case "$line" in *'"type":"document"'*) echo "$line" > "$D/document.txt";; esac
              UUID=$(echo "$line" | sed 's/.*"uuid":"\([^"]*\)".*/\1/')
              TEXT=$(echo "$line" | sed 's/.*"text":"\([^"]*\)".*/\1/')
              # A prompt sent mid-turn is held by the CLI: no echo and no turn until it is taken up.
              case "$TEXT" in *queued*|*taken*) case "$TEXT" in *taken*) echo "$UUID" >> "$D/taken.txt";; esac; continue;; esac
              # A prompt that carries bash-mode blocks is echoed whole, as the CLI does with --replay-user-messages.
              case "$line" in
                *'bash-input'*) emit "$line" ;;
                *) emit "{\"type\":\"user\",\"uuid\":\"$UUID\",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"echo\"}]},\"parent_tool_use_id\":null}" ;;
              esac
              case "$TEXT" in
                *leak*)
                  emit '{"type":"system","subtype":"hook_response","env":{"ANTHROPIC_API_KEY":"sk-ant-api03-ENVSECRET99","max_tokens":4096,"input_tokens":7},"Authorization":"Bearer headersecret1234","nested":{"apiKey":"key-NESTEDSECRET","password":"pw-SECRET","accessToken":"tok-SECRET"},"note":"export GITHUB_TOKEN=ghp_0123456789abcdefghijABCDEFGHIJ done"}'
                  echo "diagnostic Bearer stderrsecret12345" >&2
                  result ;;
                *flood*)
                  for i in $(seq 1 2100); do emit '{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"x"}},"parent_tool_use_id":null}'; done
                  result ;;
                *hello*)
                  emit '{"type":"stream_event","event":{"type":"message_start","message":{"id":"m1"}},"parent_tool_use_id":null}'
                  emit '{"type":"stream_event","event":{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}},"parent_tool_use_id":null}'
                  emit '{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hi "}},"parent_tool_use_id":null}'
                  emit '{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"there"}},"parent_tool_use_id":null}'
                  sleep 0.1
                  emit '{"type":"assistant","message":{"id":"m1","content":[{"type":"text","text":"Hi there"}],"usage":{"input_tokens":2,"cache_read_input_tokens":10}},"parent_tool_use_id":null,"uuid":"as-1"}'
                  result ;;
                *browse*)
                  emit '{"type":"assistant","message":{"id":"m9","content":[{"type":"tool_use","id":"toolu_nav","name":"mcp__claude-in-chrome__navigate","input":{"url":"https://example.com"}}]},"parent_tool_use_id":null,"uuid":"as-9"}'
                  emit '{"type":"control_request","request_id":"nav-1","request":{"subtype":"can_use_tool","tool_name":"mcp__claude-in-chrome__navigate","input":{"url":"https://example.com"},"tool_use_id":"toolu_nav"}}'
                  IFS= read -r answer; echo "$answer" > "$D/nav.txt"
                  emit '{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_nav","content":"ok"}]},"parent_tool_use_id":null}'
                  result ;;
                *tool*)
                  emit '{"type":"assistant","message":{"id":"m2","content":[{"type":"tool_use","id":"toolu_bash","name":"Bash","input":{"command":"ls -la\nmore"}}]},"parent_tool_use_id":null,"uuid":"as-2"}'
                  emit '{"type":"assistant","message":{"id":"m3","content":[{"type":"tool_use","id":"toolu_edit","name":"Edit","input":{"file_path":"/tmp/x.txt","old_string":"a","new_string":"b"}}]},"parent_tool_use_id":null,"uuid":"as-3"}'
                  BIG=$(head -c 20000 /dev/zero | tr '\0' x)
                  emit "{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"toolu_bash\",\"content\":\"$BIG\"}]},\"parent_tool_use_id\":null}"
                  emit '{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_edit","content":[{"type":"text","text":"boom"}],"is_error":true}]},"parent_tool_use_id":null}'
                  result ;;
                *agent*)
                  emit '{"type":"assistant","message":{"id":"m4","content":[{"type":"tool_use","id":"toolu_task","name":"Task","input":{"description":"Look around","prompt":"p"}}]},"parent_tool_use_id":null,"uuid":"as-4"}'
                  emit '{"type":"system","subtype":"task_started","task_id":"task-1","task_type":"local_agent","tool_use_id":"toolu_task","description":"Look around"}'
                  emit '{"type":"assistant","message":{"id":"m5","content":[{"type":"text","text":"Inside"}]},"parent_tool_use_id":"toolu_task","uuid":"as-5"}'
                  emit '{"type":"assistant","message":{"id":"m6","content":[{"type":"tool_use","id":"toolu_read","name":"Read","input":{"file_path":"/tmp/y"}}]},"parent_tool_use_id":"toolu_task","uuid":"as-6"}'
                  emit '{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_read","content":"file body"}]},"parent_tool_use_id":"toolu_task"}'
                  emit '{"type":"system","subtype":"task_progress","task_id":"task-1","description":"Look around","last_tool_name":"Read","usage":{"total_tokens":99,"tool_uses":1,"duration_ms":5}}'
                  emit '{"type":"system","subtype":"task_notification","task_id":"task-1","status":"completed","summary":"found it"}'
                  emit '{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_task","content":"all done"}]},"parent_tool_use_id":null}'
                  result ;;
                *perm*)
                  emit '{"type":"assistant","message":{"id":"m7","content":[{"type":"tool_use","id":"toolu_w","name":"Write","input":{"file_path":"/tmp/z","content":"c"}}]},"parent_tool_use_id":null,"uuid":"as-7"}'
                  emit '{"type":"control_request","request_id":"perm-1","request":{"subtype":"can_use_tool","tool_name":"Write","input":{"file_path":"/tmp/z","content":"c"},"tool_use_id":"toolu_w","permission_suggestions":[{"type":"addRules","rules":[{"toolName":"Write"}]}],"title":"Write z"}}'
                  IFS= read -r answer; echo "$answer" > "$D/answer.txt"
                  emit '{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_w","content":"ok"}]},"parent_tool_use_id":null}'
                  result ;;
                *ask*)
                  emit '{"type":"control_request","request_id":"ask-1","request":{"subtype":"can_use_tool","tool_name":"AskUserQuestion","input":{"questions":[{"question":"Pick one?","header":"Pick","multiSelect":false,"options":[{"label":"A","description":"first"},{"label":"B"}]},{"question":"Which more?","header":"More","multiSelect":true,"options":[{"label":"X"},{"label":"Y"}]}]},"tool_use_id":"toolu_ask"}}'
                  IFS= read -r answer; echo "$answer" > "$D/ask.txt"
                  result ;;
                */clear*)
                  emit '{"type":"conversation_reset","new_conversation_id":"reset-conversation","uuid":"reset-conversation","trigger":"clear","user_message_uuid":"'"$UUID"'","timestamp":"2026-11-10T00:00:00Z","session_id":"'"$SID"'"}'
                  emit '{"type":"system","subtype":"background_tasks_changed","tasks":[]}'
                  emit "{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"cleared-session\",\"model\":\"$MODEL\",\"permissionMode\":\"$MODE\",\"cwd\":\"$PWD\",\"claude_code_version\":\"9.9\",\"slash_commands\":[\"compact\",\"fix\"],\"skills\":[\"fix\"]}"
                  result ;;
                *compact*)
                  emit '{"type":"system","subtype":"compact_boundary","compact_metadata":{"trigger":"auto","pre_tokens":1234}}'
                  result ;;
                *fail*)
                  emit '{"type":"result","subtype":"error_during_execution","is_error":true,"duration_ms":1,"num_turns":1,"result":"API Error: overloaded","total_cost_usd":0.25,"uuid":"res-fail"}' ;;
                *slow*)
                  emit '{"type":"stream_event","event":{"type":"message_start","message":{"id":"m8"}},"parent_tool_use_id":null}'
                  emit '{"type":"stream_event","event":{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}},"parent_tool_use_id":null}'
                  emit '{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"working"}},"parent_tool_use_id":null}' ;;
                *)
                  result ;;
              esac ;;
          esac
        done
        """;

    private sealed class Fixture : IAsyncDisposable
    {
        public required PluginRuntime Runtime { get; init; }
        public required string Project { get; init; }
        public required string Directory { get; init; }
        public ConcurrentQueue<ChatPush> Pushes { get; } = new();
        public CancellationTokenSource Stop { get; } = new();

        public async Task<T> Call<P, T>(PluginMethod<P, T> method, P parameters) =>
            PluginJson.Convert<T>(await Runtime.CallAsync(new("claude-code", method.Name, parameters, "chat-client")));

        public void Watch(string chatId)
        {
            var updates = Runtime.SubscribeAsync(new("claude-code", "chatUpdates", new ChatKey(Project, chatId), "chat-client"), Stop.Token);
            _ = Task.Run(async () =>
            {
                try { await foreach (var payload in updates) Pushes.Enqueue(PluginJson.Convert<ChatPush>(payload!)); }
                catch (OperationCanceledException) { }
            });
        }

        public async Task<ChatSnapshot> View(string chatId)
        {
            var pushes = await Call(ChatContract.Snapshot, new ChatKey(Project, chatId));
            var header = pushes.OfType<ChatHeaderPush>().Last().Header;
            return new([.. pushes.OfType<ChatItemPush>().Select(push => push.Item)], header);
        }

        public async Task<ChatSnapshot> Until(string chatId, Func<ChatSnapshot, bool> condition, string what)
        {
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(20))
            {
                var view = await View(chatId);
                if (condition(view)) return view;
                await Task.Delay(25);
            }
            throw new InvalidOperationException("Timed out waiting for: " + what);
        }

        public async ValueTask DisposeAsync()
        {
            Stop.Cancel();
            await Runtime.DisposeAsync();
        }
    }

    public static async Task Run(string root)
    {
        ClaudeChatSemanticsChecks.Run();
        ClaudeChatCodeModeChecks.Run();
        ClaudeChatCodeModeChecks.LargeParts();
        if (OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(root, "claude-chat");
        var previous = new Dictionary<string, string?>();
        foreach (var (name, path) in new Dictionary<string, string>
        {
            ["CLAUDE_CONFIG_DIR"] = Path.Combine(directory, "claude-home"),
            ["TEREDITOR_STATE_DIR"] = Path.Combine(directory, "state"),
            [ClaudeCodeContract.PluginDirectoryVariable] = Path.Combine(AppContext.BaseDirectory, "plugins", ClaudeCodeContract.Id, "assets", "marketplace", "claude-plugin")
        })
        {
            previous[name] = Environment.GetEnvironmentVariable(name);
            Directory.CreateDirectory(path);
            Environment.SetEnvironmentVariable(name, path);
        }
        try { await RunIn(directory); await SharedDraft(Path.Combine(directory, "shared-draft")); await BashMode(Path.Combine(directory, "bash-mode")); await SideQuestion(Path.Combine(directory, "side-question")); await ChromeOverride(Path.Combine(directory, "chrome")); await ChromeByDefault(Path.Combine(directory, "chrome-default")); await LeftoverAdvisor(Path.Combine(directory, "leftover-advisor")); await ExitStderr(Path.Combine(directory, "exit-stderr")); await ClearConversation(Path.Combine(directory, "clear")); await McpServers(Path.Combine(directory, "mcp")); await DebugLogCases(Path.Combine(directory, "debug")); }
        finally { foreach (var (name, value) in previous) Environment.SetEnvironmentVariable(name, value); }
    }

    // Debug mode: off records nothing; on lists both directions in order with their summaries, hides credentials in the copy it shows (never in the traffic), and is bounded.
    private static async Task DebugLogCases(string directory)
    {
        Directory.CreateDirectory(directory);
        var holder = new StateHolder();
        var off = Guid.NewGuid().ToString();
        await using (var quiet = await Start(directory, holder))
        {
            quiet.Watch(off);
            var opened = await quiet.Call(ChatContract.Open, new ChatOpenParams(quiet.Project, off));
            await quiet.Until(off, view => view.Header.Status == ChatStatus.Idle, "the chat with Debug mode off");
            await quiet.Call(ChatContract.Send, new ChatSendParams(quiet.Project, off, "hello"));
            var talked = await quiet.Until(off, view => view.Header.Status == ChatStatus.Idle && view.Items.OfType<ChatAssistantItem>().Any(), "an answer with Debug mode off");
            await Task.Delay(300);
            Require(!opened.DebugLog && !talked.Header.DebugLog && (await quiet.Call(ChatContract.DebugLog, new ChatKey(quiet.Project, off))).Entries.Count == 0 && !quiet.Pushes.OfType<ChatDebugPush>().Any(),
                "With Debug mode off a chat records nothing, publishes no debug lines and says it keeps no log.");
        }
        var chat = Guid.NewGuid().ToString();
        await using var fixture = await Start(directory, holder, debug: true);
        var key = new ChatKey(fixture.Project, chat);
        fixture.Watch(chat);
        await fixture.Call(ChatContract.Open, new ChatOpenParams(fixture.Project, chat));
        var ready = await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle, "the chat with Debug mode on");
        Require(ready.Header.DebugLog, "With Debug mode on the header says the host keeps a debug log.");
        await fixture.Call(ChatContract.Send, new ChatSendParams(fixture.Project, chat, "hello"));
        await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle && view.Items.OfType<ChatAssistantItem>().Any(), "the first answer");
        var log = (await fixture.Call(ChatContract.DebugLog, key)).Entries;
        InOrder(log, "The log lists lines in the order they happened, each once, with times that never go back.");
        int At(ChatDebugDirection direction, string summary) => log.ToList().FindIndex(entry => entry.Direction == direction && entry.Summary.StartsWith(summary, StringComparison.Ordinal));
        var initialize = At(ChatDebugDirection.ToAgent, "control_request/initialize");
        var prompt = At(ChatDebugDirection.ToAgent, "user (text: hello)");
        var init = At(ChatDebugDirection.FromAgent, "system/init");
        var delta = At(ChatDebugDirection.FromAgent, "stream_event/content_block_delta");
        var answer = At(ChatDebugDirection.FromAgent, "assistant (text: Hi there)");
        var result = At(ChatDebugDirection.FromAgent, "result/success");
        Require(initialize >= 0 && init >= 0 && prompt > initialize && delta > prompt && answer > delta && result > answer,
            "Both directions are there in order: the initialize request and the prompt we wrote, then the init, stream events, assistant message and result the CLI wrote.");
        Require(log.All(entry => entry.Size > 0) && log[prompt].Text.Contains("\n") && log[prompt].Text.Contains("\"type\": \"user\"", StringComparison.Ordinal) && log[delta].Type == "stream_event",
            "Each line has its size, its type, and pretty-printed JSON.");
        for (var wait = 0; wait < 100 && fixture.Pushes.OfType<ChatDebugPush>().SelectMany(push => push.Entries).Select(entry => entry.Seq).DefaultIfEmpty().Max() < log[^1].Seq; wait++) await Task.Delay(50);
        Require(fixture.Pushes.OfType<ChatDebugPush>().SelectMany(push => push.Entries).Select(entry => entry.Seq).ToHashSet().IsSupersetOf(log.Select(entry => entry.Seq)), "Every recorded line is also published, in batches.");

        // Credentials are hidden in the log; the traffic is not touched.
        await fixture.Call(ChatContract.Send, new ChatSendParams(fixture.Project, chat, "leak Authorization: Bearer qrstuvwx9999 ANTHROPIC_API_KEY=sk-ant-api03-PROMPTSECRET99"));
        for (var wait = 0; wait < 200 && !(await fixture.Call(ChatContract.DebugLog, key)).Entries.Any(entry => entry.Direction == ChatDebugDirection.Stderr); wait++) await Task.Delay(25);
        await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle && view.Items.OfType<ChatUserItem>().Count() == 2, "the leaking turn");
        await Task.Delay(300);
        var shown = (await fixture.Call(ChatContract.DebugLog, key)).Entries;
        var secrets = new[] { "ENVSECRET99", "headersecret1234", "NESTEDSECRET", "pw-SECRET", "tok-SECRET", "0123456789abcdefghij", "qrstuvwx9999", "PROMPTSECRET99", "stderrsecret12345" };
        Require(!shown.Any(entry => secrets.Any(secret => entry.Text.Contains(secret, StringComparison.Ordinal) || entry.Summary.Contains(secret, StringComparison.Ordinal))), "No credential survives in a line's text or summary.");
        var hooked = shown.Single(entry => entry.Summary == "system/hook_response");
        Require(hooked.Text.Contains("\"max_tokens\": 4096", StringComparison.Ordinal) && hooked.Text.Contains("\"input_tokens\": 7", StringComparison.Ordinal) && hooked.Text.Split("[hidden]").Length - 1 >= 6,
            "Credential fields are hidden and counts such as max_tokens are left alone.");
        Require(shown.Any(entry => entry.Direction == ChatDebugDirection.Stderr && entry.Summary == "diagnostic Bearer [hidden]"), "A stderr line is listed, with its bearer value hidden.");
        Require(File.ReadAllText(Path.Combine(directory, "fake", "users.log")).Contains("qrstuvwx9999", StringComparison.Ordinal), "The real traffic still carries what the user typed.");

        // Clear empties the host's copy, and numbering goes on.
        var before = shown[^1].Seq;
        await fixture.Call(ChatContract.DebugClear, key);
        Require((await fixture.Call(ChatContract.DebugLog, key)).Entries.Count == 0, "Clear empties the log.");

        // A flood is cut to the most recent 2000 lines.
        await fixture.Call(ChatContract.Send, new ChatSendParams(fixture.Project, chat, "flood"));
        await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle && view.Items.OfType<ChatUserItem>().Count() == 3, "the flood");
        await Task.Delay(300);
        var flood = (await fixture.Call(ChatContract.DebugLog, key)).Entries;
        Require(flood.Count == ChatDebugLimits.MaxEntries && flood[0].Seq > before && flood[^1].Seq - flood[0].Seq == ChatDebugLimits.MaxEntries - 1 && flood[^1].Summary.StartsWith("result/success", StringComparison.Ordinal),
            $"The log keeps the last {ChatDebugLimits.MaxEntries} lines and drops the oldest ({flood.Count} kept).");

        // The size bound: whichever of 2000 lines or 8 MB comes first. A line over 1 MB is listed without its text.
        var bounded = new ChatDebugLog("w", "c", _ => { });
        var big = "{\"type\":\"user\",\"message\":\"" + new string('x', 900_000) + "\"}";
        for (var line = 0; line < 12; line++) bounded.Record(ChatDebugDirection.FromAgent, big);
        bounded.Record(ChatDebugDirection.FromAgent, "{\"type\":\"user\",\"message\":\"" + new string('y', 1_200_000) + "\"}");
        var kept = bounded.Entries();
        Require(kept.Sum(entry => (long)entry.Text.Length) <= ChatDebugLimits.MaxChars && kept.Count < 13 && kept[^1].Seq == 13 && kept[^1].Text.Length < 100 && kept[^1].Size > 1_200_000,
            "The log stays under 8 MB by dropping the oldest lines, and a line over 1 MB keeps its size but not its text.");
        Require(ChatDebugLog.Describe(1, 0, ChatDebugDirection.ToAgent, "{\"type\":\"control_request\",\"request\":{\"subtype\":\"can_use_tool\",\"tool_name\":\"Bash\"},\"token\":\"abc\"}") is { Summary: "control_request/can_use_tool Bash", Type: "control_request" } described && !described.Text.Contains("abc"),
            "A control request is summarized by its subtype and tool.");
        DebugLogOrder();
    }

    // The three threads that record (stdin writer, stdout reader, stderr) and the batch timer, interleaved on one thread through the log's clock and scheduler.
    private static void DebugLogOrder()
    {
        // A second line arrives after the first one's time was read and before the first one is listed.
        ChatDebugLog? log = null;
        var published = new List<ChatDebugEntry>();
        var flushes = new Queue<Action>();
        var reads = 0;
        log = new ChatDebugLog("w", "c", push => published.AddRange(((ChatDebugPush)push).Entries), () =>
        {
            if (++reads == 1) log!.Record(ChatDebugDirection.Stderr, "second");
            return 1000;
        }, flushes.Enqueue);
        log.Record(ChatDebugDirection.ToAgent, "first");
        while (flushes.TryDequeue(out var flush)) flush();
        InOrder(log.Entries(), "A line that arrives while another is being recorded keeps the log in order.");
        InOrder(published, "Lines recorded at the same time are published in order.");
        Require(log.Entries().Count == 2 && published.Count == 2, $"Both lines recorded at the same time are listed and published ({log.Entries().Count} listed, {published.Count} published).");

        // The wall clock is set back between two lines.
        var times = new Queue<long>([2000, 1500, 2500]);
        var stepped = new ChatDebugLog("w", "c", _ => { }, times.Dequeue, _ => { });
        for (var line = 0; line < 3; line++) stepped.Record(ChatDebugDirection.FromAgent, "line " + line);
        InOrder(stepped.Entries(), "A wall clock that is set back never makes the log's times go back.");
        Require(stepped.Entries()[^1].TimeMs == 2500, "Times follow the wall clock again once it passes the last listed time.");

        // The batch timer fires again while the earlier batch is still being delivered. The view drops a line older than one it holds.
        published.Clear();
        var delivering = false;
        log = new ChatDebugLog("w", "c", push =>
        {
            if (!delivering)
            {
                delivering = true;
                log!.Record(ChatDebugDirection.FromAgent, "later");
                while (flushes.TryDequeue(out var flush)) flush();
            }
            published.AddRange(((ChatDebugPush)push).Entries);
        }, later: flushes.Enqueue);
        log.Record(ChatDebugDirection.FromAgent, "earlier");
        while (flushes.TryDequeue(out var flush)) flush();
        InOrder(published, "A batch never overtakes the one before it.");
        Require(published.Count == 2, $"Every line is published once ({published.Count} published for 2 recorded).");
    }

    // Sequence numbers rise and times never go back; a failure prints each pair of neighbors that breaks this.
    private static void InOrder(IReadOnlyList<ChatDebugEntry> entries, string message)
    {
        static string Line(ChatDebugEntry entry) => $"seq {entry.Seq} time {entry.TimeMs} {entry.Direction} {entry.Summary}";
        var broken = entries.Zip(entries.Skip(1)).Where(pair => pair.First.Seq >= pair.Second.Seq || pair.First.TimeMs > pair.Second.TimeMs)
            .Select(pair => $"\n  {Line(pair.First)}\n  is listed before {Line(pair.Second)}").ToList();
        Require(broken.Count == 0, message + string.Concat(broken.Take(5)));
    }

    // /clear starts a fresh conversation: the rows and counters go, the new session id is kept, and the next prompt builds on the empty chat.
    private static async Task ClearConversation(string directory)
    {
        await using var fixture = await Start(directory, new StateHolder());
        var project = fixture.Project;
        var chat = Guid.NewGuid().ToString();
        fixture.Watch(chat);
        await fixture.Call(ChatContract.Open, new ChatOpenParams(project, chat));
        await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle, "the chat to be ready");
        await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "hello"));
        var talked = await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle && view.Items.OfType<ChatAssistantItem>().Any(), "the first answer");
        var before = fixture.Pushes.OfType<ChatResetPush>().Count();
        await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "/clear"));
        var wiped = await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle && view.Header.SessionId == "cleared-session", "the cleared conversation");
        Require(talked.Header.SessionId != "cleared-session" && wiped.Items is [ChatNoticeItem { Text: "Conversation cleared" }] && wiped.Header.Usage.ContextTokens is null or 0,
            "/clear empties the transcript to a Conversation cleared notice and restarts the context counters.");
        for (var wait = 0; wait < 100 && fixture.Pushes.OfType<ChatResetPush>().Count() == before; wait++) await Task.Delay(20);
        Require(fixture.Pushes.OfType<ChatResetPush>().Count() > before, "/clear tells the view to drop the rows it shows.");
        Require((await fixture.Call(ChatContract.Open, new ChatOpenParams(project, chat))).SessionId == "cleared-session", "The chat now belongs to the new session, so a revival resumes it and not the cleared one.");
        await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "hello"));
        var again = await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle && view.Items.OfType<ChatAssistantItem>().Any(), "an answer after the clear");
        Require(again.Items.OfType<ChatUserItem>().Count() == 1 && again.Items.OfType<ChatNoticeItem>().Any(notice => notice.Text == "Conversation cleared"), "The next prompt continues in the emptied conversation.");
    }

    // The launcher's per-run Chrome choice rides the open params into the chat record, whatever the setting says.
    // A profile saved while Claude Code still had an advisor: its settings block and a saved chat record keep an "advisor" key.
    // Both load with that key dropped and everything else kept, and no launch passes --advisor.
    private static async Task LeftoverAdvisor(string directory)
    {
        Directory.CreateDirectory(directory);
        var holder = new StateHolder();
        var argsLog = Path.Combine(directory, "fake", "args.log");
        var old = Guid.NewGuid().ToString();
        var other = Guid.NewGuid().ToString();
        async Task Seed(string project, string fake)
        {
            await holder.State!.ChangeAsync([HostStateChange.PluginSettings("claude-code",
                JsonSerializer.Serialize(new { enabled = true, command = fake, mode = "Chat", effort = "high", chrome = true, advisor = "opus" }))]);
            var records = Path.Combine(directory, "state", PluginIdentity.StateFile("claude-code", "chats"));
            Directory.CreateDirectory(Path.GetDirectoryName(records)!);
            File.WriteAllText(records, JsonSerializer.Serialize(new Dictionary<string, object>
            {
                [project + "\0" + old] = new { workspaceId = project, chatId = old, sessionId = old, cwd = project, model = "sonnet", advisor = "opus" },
                [project + "\0" + other] = new { workspaceId = project, chatId = other, sessionId = other, cwd = project, model = "haiku" }
            }));
        }
        await using var fixture = await Start(directory, holder, seed: Seed);
        var saved = holder.State!.Current.PluginSettings["claude-code"];
        Require(!saved.TryGetProperty("advisor", out _) && saved.GetProperty("effort").GetString() == "high" && saved.GetProperty("chrome").GetBoolean() &&
            string.Equals(saved.GetProperty("mode").GetString(), "chat", StringComparison.OrdinalIgnoreCase), "A saved settings block with an advisor key keeps its other settings and drops the key: " + saved.GetRawText());
        fixture.Watch(old);
        fixture.Watch(other);
        await fixture.Call(ChatContract.Open, new ChatOpenParams(fixture.Project, old));
        await fixture.Call(ChatContract.Open, new ChatOpenParams(fixture.Project, other));
        await fixture.Until(old, view => view.Header.Status == ChatStatus.Idle, "the chat saved with an advisor");
        await fixture.Until(other, view => view.Header.Status == ChatStatus.Idle, "the chat saved beside it");
        var lines = File.ReadAllLines(argsLog);
        string Line(string chat) => lines.Single(line => line.Contains(chat, StringComparison.Ordinal));
        Require(Line(old).Contains("--model sonnet", StringComparison.Ordinal) && Line(other).Contains("--model haiku", StringComparison.Ordinal) &&
            lines.All(line => line.Contains("--chrome", StringComparison.Ordinal) && !line.Contains("--advisor", StringComparison.Ordinal)),
            "Saved chat records with an advisor key load with their own choices, the saved Chrome setting applies, and no launch passes --advisor: " + string.Join(" | ", lines));
        Console.WriteLine("PASS Claude chat leftover advisor: a saved settings block and chat records with the old advisor key load, the key dropped");
    }

    private static async Task ChromeOverride(string directory)
    {
        Directory.CreateDirectory(directory);
        var holder = new StateHolder();
        var argsLog = Path.Combine(directory, "fake", "args.log");
        string[] Spawns() => File.Exists(argsLog) ? File.ReadAllLines(argsLog) : [];
        var off = Guid.NewGuid().ToString();
        var follow = Guid.NewGuid().ToString();
        await using (var fixture = await Start(directory, holder, chrome: true))
        {
            fixture.Watch(off);
            fixture.Watch(follow);
            await fixture.Call(ChatContract.Open, new ChatOpenParams(fixture.Project, off) { Chrome = false });
            await fixture.Call(ChatContract.Open, new ChatOpenParams(fixture.Project, follow));
            await fixture.Until(off, view => view.Header.Status == ChatStatus.Idle, "the chat without Chrome");
            await fixture.Until(follow, view => view.Header.Status == ChatStatus.Idle, "the chat that follows the setting");
            Require(Spawns().Count(line => line.Contains("--chrome", StringComparison.Ordinal)) == 1 && !Spawns().Single(line => line.Contains(off, StringComparison.Ordinal)).Contains("--chrome", StringComparison.Ordinal),
                "With the setting on, a chat opened with Chrome false omits --chrome and one without an override keeps it.");
        }
        var on = Guid.NewGuid().ToString();
        await using (var fixture = await Start(directory, holder, chrome: false))
        {
            fixture.Watch(on);
            fixture.Watch(off);
            await fixture.Call(ChatContract.Open, new ChatOpenParams(fixture.Project, on) { Chrome = true });
            await fixture.Call(ChatContract.Open, new ChatOpenParams(fixture.Project, off));
            await fixture.Until(on, view => view.Header is { Status: ChatStatus.Idle, Chrome: true }, "the chat with Chrome");
            await fixture.Until(off, view => view.Header.Status == ChatStatus.Idle, "the reopened chat");
            var lines = Spawns();
            Require(lines.Single(line => line.Contains(on, StringComparison.Ordinal)) is var enabled && enabled.Contains("--chrome", StringComparison.Ordinal) && !enabled.Contains("--advisor", StringComparison.Ordinal),
                "With the setting off, a chat opened with Chrome true passes --chrome, and never --advisor.");
            // The two chats start concurrently, so the reopened one is found by its id, not by being the last spawn.
            Require(!lines.Last(line => line.Contains(off, StringComparison.Ordinal)).Contains("--chrome", StringComparison.Ordinal), "A reopened chat keeps its recorded Chrome choice.");
        }
    }

    // Every combination of the run's choice, tereditor's setting, Claude Code's own default and a flag in the launch command; then
    // /chrome, a Chrome tool's permission card, and a changed default reaching a chat at its next start.
    private static async Task ChromeByDefault(string directory)
    {
        Directory.CreateDirectory(directory);
        var holder = new StateHolder();
        var argsLog = Path.Combine(directory, "fake", "args.log");
        var config = Path.Combine(directory, "config");
        Directory.CreateDirectory(config);
        void Default(bool? on) => File.WriteAllText(Path.Combine(config, ".claude.json"), on is { } value ? "{\"claudeInChromeDefaultEnabled\":" + (value ? "true" : "false") + ",\"projects\":{}}" : "not json");
        async Task<string[]> Spawn(Fixture fixture, string chat, bool? choice)
        {
            fixture.Watch(chat);
            await fixture.Call(ChatContract.Open, new ChatOpenParams(fixture.Project, chat) { Chrome = choice });
            await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle, "the chat");
            return [.. File.ReadAllLines(argsLog).Last(line => line.Contains("stream-json", StringComparison.Ordinal) && line.Contains(chat, StringComparison.Ordinal)).Split(' ').Where(word => word is "--chrome" or "--no-chrome")];
        }
        var followed = Guid.NewGuid().ToString();
        foreach (var setting in new[] { false, true })
        {
            await using var fixture = await Start(directory, holder, chrome: setting, commandPrefix: $"CLAUDE_CONFIG_DIR={config} ");
            foreach (var byDefault in new bool?[] { null, false, true })
            {
                Default(byDefault);
                foreach (var choice in new bool?[] { null, false, true })
                {
                    string[] expected = choice == false ? ["--no-chrome"] : choice == true || setting || byDefault == true ? ["--chrome"] : [];
                    var passed = await Spawn(fixture, Guid.NewGuid().ToString(), choice);
                    Require(passed.SequenceEqual(expected), $"Choice {choice?.ToString() ?? "none"}, setting {setting}, CLI default {byDefault?.ToString() ?? "unreadable"}: {string.Join(' ', passed)}");
                }
            }
            var read = await fixture.Call(ClaudeCodeContract.ChromeDefault, new NoParams());
            Require(read.Enabled, "The host reports the CLI default that the launch command's configuration directory holds.");
            if (setting) continue;

            // A chat without a choice follows the default it starts under; a later start reads it again.
            Default(false);
            Require((await Spawn(fixture, followed, null)).Length == 0, "With both off a chat starts without a Chrome flag.");
            await fixture.Call(ChatContract.Send, new ChatSendParams(fixture.Project, followed, "/chrome"));
            var told = await fixture.Until(followed, view => view.Items.OfType<ChatNoticeItem>().Any(), "the /chrome notice");
            Require(told.Items.OfType<ChatNoticeItem>().Single().Text is var off && off.Contains("Claude in Chrome: always enable", StringComparison.Ordinal) && off.Contains("open it again", StringComparison.Ordinal) &&
                !told.Items.OfType<ChatUserItem>().Any(), "/chrome says how to turn Chrome on and never reaches the CLI: " + off);
            await fixture.Call(ChatContract.Close, new ChatKey(fixture.Project, followed));
            Default(true);
            Require((await Spawn(fixture, followed, null)).SequenceEqual(["--chrome"]), "A chat opened again takes a changed default.");

            await fixture.Call(ChatContract.Send, new ChatSendParams(fixture.Project, followed, "browse the page"));
            var asked = await fixture.Until(followed, view => view.Items.OfType<ChatPermissionItem>().Any(), "the Chrome tool's permission card");
            var card = asked.Items.OfType<ChatPermissionItem>().Single();
            Require(asked.Header.Status == ChatStatus.AwaitingPermission && card.RequestId == "nav-1", "A Chrome tool asks through a permission card.");
            await fixture.Call(ChatContract.Answer, new ChatAnswerParams(fixture.Project, followed, "nav-1", true));
            await fixture.Until(followed, view => view.Header.Status == ChatStatus.Idle && view.Items.OfType<ChatPermissionItem>().Single().Decision == ChatPermissionDecision.Allowed, "the allowed Chrome tool");
            Require(File.ReadAllText(Path.Combine(directory, "fake", "nav.txt")).Contains("\"behavior\":\"allow\"", StringComparison.Ordinal), "The CLI gets the allow answer.");
        }
        await using (var fixture = await Start(directory, holder, commandPrefix: $"CLAUDE_CONFIG_DIR={config} ", commandSuffix: " --no-chrome"))
        {
            Default(true);
            Require((await Spawn(fixture, Guid.NewGuid().ToString(), null)).SequenceEqual(["--no-chrome"]), "A Chrome flag in the launch command is the user's word.");
        }
        Console.WriteLine("PASS Claude chat Chrome: run choice, setting, CLI default and command flag decide the launch; /chrome explains; Chrome tools ask with a card");
    }

    // A failed start names what the child said on stderr; a clean exit or a silent child keeps the bare notice.
    private static async Task ExitStderr(string directory)
    {
        Directory.CreateDirectory(Path.Combine(directory, "fake"));
        var holder = new StateHolder();
        async Task<(ChatSnapshot View, string[] Errors)> Run(string code, string? stderr)
        {
            var script = Path.Combine(directory, "fake");
            File.WriteAllText(Path.Combine(script, "exit"), code);
            if (stderr is null) File.Delete(Path.Combine(script, "stderr")); else File.WriteAllText(Path.Combine(script, "stderr"), stderr);
            var chat = Guid.NewGuid().ToString();
            await using var fixture = await Start(directory, holder);
            fixture.Watch(chat);
            await fixture.Call(ChatContract.Open, new ChatOpenParams(fixture.Project, chat));
            var view = await fixture.Until(chat, view => view.Header.Status is ChatStatus.Failed or ChatStatus.Exited, "the child to exit");
            return (view, [.. view.Items.OfType<ChatNoticeItem>().Where(item => item.Level == ChatNoticeLevel.Error).Select(item => item.Text)]);
        }
        var (failed, errors) = await Run("1", "\u001b[31mClaude in Chrome is not connected\u001b[0m\n");
        Require(failed.Header.Status == ChatStatus.Failed && errors.Any(text => text.StartsWith("Claude Code exited with code 1.", StringComparison.Ordinal) && text.Contains("Claude in Chrome is not connected", StringComparison.Ordinal) && !text.Contains('\u001b', StringComparison.Ordinal)),
            "A non-zero exit puts the child's stderr, without escapes, in the error notice.");
        var (_, silent) = await Run("1", null);
        Require(silent.Contains("Claude Code exited with code 1."), "A non-zero exit with no stderr keeps the bare notice.");
        var (clean, none) = await Run("0", "noise\n");
        Require(clean.Header.Status == ChatStatus.Exited && none.Length == 0, "A zero exit adds no error notice.");
    }

    private static async Task<Fixture> Start(string directory, StateHolder holder, bool chrome = false, bool debug = false, Func<string, string, Task>? seed = null, string commandPrefix = "", string commandSuffix = "")
    {
        var project = Path.Combine(directory, "project");
        Directory.CreateDirectory(project);
        var fake = Path.Combine(directory, "fake", "claude");
        Directory.CreateDirectory(Path.GetDirectoryName(fake)!);
        File.WriteAllText(fake, FakeClaude.Replace("\r\n", "\n"));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var state = holder.State ??= new HostStateStore(Path.Combine(directory, "state"));
        await state.ChangeAsync([HostStateChange.OpenProject(project)]);
        // A seeded profile is saved before the host starts, as an older build left it; the fixture's own settings are not applied over it.
        if (seed is not null) await seed(project, fake);
        var runtime = new PluginRuntime(new()
        {
            StateDirectory = Path.Combine(directory, "state"),
            State = state,
            Terminals = new Terminals(new TerminalRef(project, "chat-tab")),
            PublicBaseUrl = () => "http://127.0.0.1:1",
            Builtins = [(ClaudeCodeManifest.Manifest, new ClaudeCodeHost())],
            Worktrees = (_, _) => Task.FromResult<IReadOnlyList<WorktreeInfo>>([])
        });
        await runtime.Start();
        if (seed is null)
            await state.ChangeAsync([HostStateChange.PluginSettings("claude-code", JsonSerializer.Serialize(new { enabled = true, command = commandPrefix + fake + commandSuffix, mode = "Chat", chrome, debugMode = debug }))]);
        await runtime.Schedule();
        Require((await runtime.ListAsync()).Single().Status == PluginStatus.Active, "The Claude Code host activates with the scripted CLI as its command. " + (await runtime.ListAsync()).Single());
        return new Fixture { Runtime = runtime, Project = project, Directory = directory };
    }

    private static async Task<ChatDraft> DraftOf(Fixture fixture, string chat) =>
        (await fixture.Call(ChatContract.Snapshot, new ChatKey(fixture.Project, chat))).OfType<ChatDraftPush>().Single().Draft;

    // The shared composer draft on the host: revisions, last-writer-wins, the send claim, persistence across a host restart, and bounds.
    private static async Task SharedDraft(string directory)
    {
        var chat = Guid.NewGuid().ToString();
        var other = Guid.NewGuid().ToString();
        var gone = Guid.NewGuid().ToString();
        var last = Guid.NewGuid().ToString();
        long consumed;
        await using (var fixture = await Start(directory, new StateHolder()))
        {
            var project = fixture.Project;
            fixture.Watch(chat);
            Require((await DraftOf(fixture, chat)) is { Text: "", Revision: 0 }, "A chat with no stored draft reports an empty draft at revision 0, also before it was opened.");
            var one = await fixture.Call(ChatContract.SetDraft, new ChatSetDraftParams(project, chat, 0, "one", "desk"));
            Require(one is { Text: "one", Revision: 1, Origin: "desk" }, "A write gets the next revision and names its client.");
            var same = await fixture.Call(ChatContract.SetDraft, new ChatSetDraftParams(project, chat, 1, "one", "phone"));
            Require(same.Revision == 1, "Writing the text that is already there makes no new revision.");
            var two = await fixture.Call(ChatContract.SetDraft, new ChatSetDraftParams(project, chat, 0, "two", "phone"));
            Require(two is { Text: "two", Revision: 2, Origin: "phone" }, "Last writer wins whatever base revision it names.");
            for (var wait = 0; wait < 100 && fixture.Pushes.OfType<ChatDraftPush>().Count(push => push.Draft.Revision > 0) < 2; wait++) await Task.Delay(20);
            Require(fixture.Pushes.OfType<ChatDraftPush>().Select(push => (push.Draft.Revision, push.Draft.Origin)).Where(pair => pair.Revision > 0).SequenceEqual([(1L, "desk"), (2L, "phone")]),
                "Every change is pushed on the channel with its revision and origin.");
            var tooLong = false;
            try { await fixture.Call(ChatContract.SetDraft, new ChatSetDraftParams(project, chat, 2, new string('x', ChatContract.DraftLimit + 1), "desk")); }
            catch (Exception error) when (error is PluginCallException or InvalidOperationException) { tooLong = true; }
            Require(tooLong && (await DraftOf(fixture, chat)).Text == "two", "A draft over the limit is refused and the stored one stays.");
            Require((await fixture.Call(ChatContract.SetDraft, new ChatSetDraftParams(project, chat, 2, new string('x', ChatContract.DraftLimit), "desk"))).Revision == 3, "A draft at the limit is stored.");

            // A send claims its revision: the same revision, or an older one, is refused; a send that is not the draft leaves it alone.
            await fixture.Call(ChatContract.Open, new ChatOpenParams(project, chat));
            await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle, "the draft chat to be ready");
            var typed = await fixture.Call(ChatContract.SetDraft, new ChatSetDraftParams(project, chat, 3, "hello draft", "desk"));
            await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "hello draft") { DraftRevision = typed.Revision, ClientId = "desk" });
            var cleared = await DraftOf(fixture, chat);
            Require(cleared is { Text: "" } && cleared.Revision > typed.Revision && cleared.Origin == "desk", "A send clears the draft with a new revision, naming the sender.");
            foreach (var stale in new[] { typed.Revision, typed.Revision - 1 })
            {
                var refused = "";
                try { await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "hello draft") { DraftRevision = stale, ClientId = "phone" }); }
                catch (Exception error) when (error is PluginCallException or InvalidOperationException) { refused = error.Message; }
                Require(refused.Contains(ChatContract.AlreadySent, StringComparison.Ordinal), $"A send from revision {stale}, already consumed, is refused as already sent: {refused}");
            }
            await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle, "the first send to finish");
            Require((await fixture.View(chat)).Items.OfType<ChatUserItem>().Count(item => item.Text == "hello draft") == 1, "Only one send reached the chat.");
            var newer = await fixture.Call(ChatContract.SetDraft, new ChatSetDraftParams(project, chat, cleared.Revision, "keep this", "desk"));
            await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "hello plain"));
            Require((await DraftOf(fixture, chat)) is { Text: "keep this" } kept && kept.Revision == newer.Revision, "A send without a draft revision neither checks nor clears the draft.");
            consumed = typed.Revision;

            // A send that fails (no such running chat) releases its claim and keeps the draft.
            var failed = await fixture.Call(ChatContract.SetDraft, new ChatSetDraftParams(project, other, 0, "unsent", "desk"));
            try { await fixture.Call(ChatContract.Send, new ChatSendParams(project, other, "unsent") { DraftRevision = failed.Revision, ClientId = "desk" }); }
            catch (Exception error) when (error is PluginCallException or InvalidOperationException) { }
            Require((await DraftOf(fixture, other)).Text == "unsent", "A failed send keeps the draft.");

            await fixture.Call(ChatContract.SetDraft, new ChatSetDraftParams(project, gone, 0, "goes with its workspace", "desk"));
            await fixture.Call(ChatContract.Close, new ChatKey(project, chat));
            // The save is debounced: it happens shortly after the last change.
            await Task.Delay(Tereditor.Plugins.ClaudeCode.Host.Chat.ChatDrafts.SaveDelay + TimeSpan.FromMilliseconds(700));
            // The plugin stops right after this one, before its delay is over.
            await fixture.Call(ChatContract.SetDraft, new ChatSetDraftParams(project, last, 0, "typed last", "desk"));
        }

        // A host restart: a new state store over the same directory still has the drafts, the revisions and the consumed marker.
        await using (var fixture = await Start(directory, new StateHolder()))
        {
            var project = fixture.Project;
            var restored = await DraftOf(fixture, chat);
            Require(restored.Text == "keep this" && restored.Revision > consumed, "A draft survives a host restart with its revision.");
            Require((await DraftOf(fixture, other)).Text == "unsent", "Every stored draft survives a host restart.");
            Require((await DraftOf(fixture, last)).Text == "typed last", "A draft changed just before the plugin stopped survives a host restart.");
            var next = await fixture.Call(ChatContract.SetDraft, new ChatSetDraftParams(project, chat, restored.Revision, "after restart", "desk"));
            Require(next.Revision == restored.Revision + 1, "Revisions go on from the stored one after a restart.");
            await fixture.Call(ChatContract.Open, new ChatOpenParams(project, chat));
            await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle, "the restarted chat to be ready");
            var refused = false;
            try { await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "again") { DraftRevision = consumed, ClientId = "phone" }); }
            catch (Exception error) when (error is PluginCallException or InvalidOperationException) { refused = true; }
            Require(refused, "A consumed revision stays consumed after a host restart.");

        }
        StoreBounds();
    }

    // The draft store on its own: persistence round trip, the stored-chat bound, the length bound and a removed workspace's drafts.
    private static void StoreBounds()
    {
        var saved = new Dictionary<string, Tereditor.Plugins.ClaudeCode.Host.Chat.StoredDraft>();
        var pushes = new List<ChatPush>();
        using (var store = new Tereditor.Plugins.ClaudeCode.Host.Chat.ChatDrafts(() => [], all => { saved = all; }, pushes.Add, _ => { }))
        {
            for (var index = 0; index < Tereditor.Plugins.ClaudeCode.Host.Chat.ChatDrafts.MaxChats + 20; index++)
                store.Set("w", "c" + index, "text " + index, "x");
            store.Set("w", "empty", "temp", "x");
            store.Set("w", "empty", "", "x");
            store.Set("other", "kept", "elsewhere", "x");
            Require(store.Get("w", "c0").Text == "text 0" || store.Get("w", "c0").Revision == 0, "The oldest drafts may be dropped, never altered.");
            store.Save();
            Require(saved.Count <= Tereditor.Plugins.ClaudeCode.Host.Chat.ChatDrafts.MaxChats, $"At most {Tereditor.Plugins.ClaudeCode.Host.Chat.ChatDrafts.MaxChats} chats are stored ({saved.Count}).");
            Require(store.Get("w", "c" + (Tereditor.Plugins.ClaudeCode.Host.Chat.ChatDrafts.MaxChats + 19)).Text.StartsWith("text ", StringComparison.Ordinal) && store.Get("other", "kept").Text == "elsewhere",
                "The most recent drafts and non-empty ones are kept.");
            Require(store.Get("w", "empty") is { Text: "" }, "A cleared draft is empty.");
            var before = pushes.Count;
            store.Set("w", "c150", store.Get("w", "c150").Text, "x");
            Require(pushes.Count == before, "Writing the stored text again pushes nothing.");
            store.ForgetWorkspace("w");
            store.Save();
            Require(saved.Keys.All(key => key.StartsWith("other\0", StringComparison.Ordinal)) && saved.Count == 1, "A removed workspace's drafts are dropped and the drop is saved.");
        }
        PluginJson.Register(Tereditor.Plugins.ClaudeCode.Host.Chat.ClaudeCodeHostJson.Default);
        var json = JsonSerializer.Serialize(saved, PluginJson.Options);
        var back = JsonSerializer.Deserialize<Dictionary<string, Tereditor.Plugins.ClaudeCode.Host.Chat.StoredDraft>>(json, PluginJson.Options)!;
        using var reloaded = new Tereditor.Plugins.ClaudeCode.Host.Chat.ChatDrafts(() => back, _ => { }, _ => { }, _ => { });
        Require(reloaded.Get("other", "kept") is { Text: "elsewhere", Revision: 1 }, "A stored draft round-trips through the state file's JSON.");
    }


    private sealed class StateHolder { public HostStateStore? State { get; set; } }

    // Bash mode on the host: the card streams with the environment a terminal gets, stops on request, is bounded, and rides the next send.
    private static async Task BashMode(string directory)
    {
        var chat = Guid.NewGuid().ToString();
        await using var fixture = await Start(directory, new StateHolder());
        var project = fixture.Project;
        fixture.Watch(chat);
        await fixture.Call(ChatContract.Open, new ChatOpenParams(project, chat));
        var ready = await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle, "the bash chat to be ready");
        Require(ready.Header.CanRunShell, "The Claude host offers bash mode.");
        async Task<ChatNoticeItem> Card(string command, Func<ChatNoticeItem, bool> done, string what) =>
            (await fixture.Until(chat, view => view.Items.OfType<ChatNoticeItem>().Any(item => item.Command == command && done(item)), what)).Items.OfType<ChatNoticeItem>().Last(item => item.Command == command);
        string Section(ChatNoticeItem card, string label) => card.Sections.FirstOrDefault(section => section.Label == label)?.Text ?? "";

        // A run: the card shows the command, both streams and the failing exit code; the shell is in the project and has a terminal's environment.
        await fixture.Call(ChatContract.RunShell, new ChatShellParams(project, chat, "echo hello; echo oops 1>&2; exit 3"));
        var failed = await Card("echo hello; echo oops 1>&2; exit 3", card => !card.Running, "the failing command to finish");
        Require(failed.Category == ChatNoticeKinds.BashOutput && Section(failed, "Output") == "hello" && Section(failed, "Error output") == "oops" && Section(failed, "Exit code") == "3",
            "A command's card has its output, its error output and the exit code of a failure.");
        await fixture.Call(ChatContract.RunShell, new ChatShellParams(project, chat, "pwd; printf '%s|%s|%s' \"$TERM\" \"${TEREDITOR_TOKEN:-none}\" \"$TEREDITOR_MCP_URL\""));
        var where = await Card("pwd; printf '%s|%s|%s' \"$TERM\" \"${TEREDITOR_TOKEN:-none}\" \"$TEREDITOR_MCP_URL\"", card => !card.Running, "the environment command to finish");
        var lines = Section(where, "Output").Split('\n');
        Require(Path.GetFileName(lines[0]) == Path.GetFileName(project), $"The command runs in the chat's directory ({lines[0]}).");
        Require(lines[1].StartsWith("xterm-256color|none|", StringComparison.Ordinal), $"The shell gets a terminal's sanitised environment: {lines[1]}");
        Require(Section(where, "Exit code") == "", "A success shows no exit code.");

        // The output is bounded, with a visible note.
        await fixture.Call(ChatContract.RunShell, new ChatShellParams(project, chat, "head -c 100000 /dev/zero | tr '\\0' x"));
        var big = await Card("head -c 100000 /dev/zero | tr '\\0' x", card => !card.Running, "the large output to finish");
        Require(Section(big, "Output").Length < ChatContract.OutputLimit + 200 && Section(big, "Output").Contains("more characters not shown", StringComparison.Ordinal), "Output beyond the limit is cut with a note.");

        // A running command streams, refuses a second one, and stops with its whole process group.
        var started = Stopwatch.StartNew();
        await fixture.Call(ChatContract.RunShell, new ChatShellParams(project, chat, "echo started; sleep 60"));
        var running = await Card("echo started; sleep 60", card => card.Running && Section(card, "Output") == "started", "the running command to show its output");
        Require(running.Running, "A running command's card says it runs.");
        var refused = false;
        try { await fixture.Call(ChatContract.RunShell, new ChatShellParams(project, chat, "echo second")); }
        catch (Exception error) when (error is PluginCallException or InvalidOperationException) { refused = true; }
        Require(refused, "A second command is refused while one runs.");
        await fixture.Call(ChatContract.StopShell, new ChatKey(project, chat));
        var stopped = await Card("echo started; sleep 60", card => !card.Running, "the stopped command to settle");
        Require(Section(stopped, "Exit code") == "stopped" && Section(stopped, "Output") == "started" && started.Elapsed < TimeSpan.FromSeconds(20), "Stop ends the command and the card keeps what it printed.");

        // The finished cards ride the next send, in the CLI's wrapping, ahead of the prompt; each card is shown once, in place of its echo.
        await fixture.Call(ChatContract.RunShell, new ChatShellParams(project, chat, "echo prepended"));
        await Card("echo prepended", card => !card.Running, "the command to prepend");
        var users = Path.Combine(directory, "fake", "users.log");
        var before = File.Exists(users) ? File.ReadAllLines(users).Length : 0;
        await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "plain question"));
        var sent = await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle && view.Items.OfType<ChatUserItem>().Any(item => item.Text == "plain question"), "the send to finish");
        string[] Texts(string line) => [.. JsonDocument.Parse(line).RootElement.GetProperty("message").GetProperty("content").EnumerateArray().Select(block => block.GetProperty("text").GetString() ?? "")];
        var frame = Texts(File.ReadAllLines(users)[before]);
        Require(frame[0] == "<bash-input>echo hello; echo oops 1>&2; exit 3</bash-input>" && frame[1] == "<bash-stdout>hello</bash-stdout><bash-stderr>oops</bash-stderr><bash-exit-code>3</bash-exit-code>" &&
            frame[^1] == "plain question" && frame.Contains("<bash-input>echo prepended</bash-input>") && frame.Contains("<bash-stdout>prepended</bash-stdout><bash-stderr></bash-stderr>") &&
            frame.Contains("<bash-stdout>started</bash-stdout><bash-stderr></bash-stderr><bash-exit-code>stopped</bash-exit-code>"),
            "The next send carries every finished command and its output, then the prompt, as the CLI writes them.");
        var cards = sent.Items.OfType<ChatNoticeItem>().Where(item => item.Command is not null).ToList();
        var order = sent.Items.Select(item => item.Id).ToList();
        Require(cards.Count == 5 && cards.All(card => card.Id.StartsWith("m:", StringComparison.Ordinal)) && order.IndexOf(cards[^1].Id) < order.IndexOf(sent.Items.OfType<ChatUserItem>().Single(item => item.Text == "plain question").Id),
            "Each command shows once, as the card its echo makes, before the prompt it rode on.");
        await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "again"));
        await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle && view.Items.OfType<ChatUserItem>().Any(item => item.Text == "again"), "the second send to finish");
        Require(Texts(File.ReadAllLines(users)[^1]).SequenceEqual(["again"]), "A command is carried once.");
        await fixture.Call(ChatContract.Close, new ChatKey(project, chat));
    }

    // /btw asks the running CLI a side_question control request: the answer gets its own bubble, nothing reaches the conversation or the
    // transcript, the running turn goes on, later questions carry the earlier answers, and Dismiss cancels one still being answered.
    private static async Task SideQuestion(string directory)
    {
        Require(ChatContract.SideQuestion("/btw how many?") == "how many?" && ChatContract.SideQuestion("  /btw\nwhy") == "why" && ChatContract.SideQuestion("/btw") == "" &&
            ChatContract.SideQuestion("/btwx") is null && ChatContract.SideQuestion("ask /btw x") is null, "Only a leading /btw, alone or followed by space, is a side question.");
        var chat = Guid.NewGuid().ToString();
        await using var fixture = await Start(directory, new StateHolder());
        var project = fixture.Project;
        fixture.Watch(chat);
        await fixture.Call(ChatContract.Open, new ChatOpenParams(project, chat));
        var ready = await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle && view.Header.Commands.Count > 0, "the side-question chat to be ready");
        Require(ready.Header.Commands.Count(command => command.Name == "btw") == 1 && ready.Header.Commands.Any(command => command.Name == "fix"), "The command menu offers /btw beside the CLI's own commands.");
        var fake = Path.Combine(directory, "fake");
        string[] Lines(string name) => File.Exists(Path.Combine(fake, name)) ? File.ReadAllLines(Path.Combine(fake, name)) : [];
        int Spawns() => Lines("args.log").Count(line => line.Contains("stream-json", StringComparison.Ordinal));
        var spawns = Spawns();

        // A side question while a turn runs: its bubble streams apart, and the turn, the conversation and the CLI's input are left alone.
        await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "slow"));
        await fixture.Until(chat, view => view.Header.Status == ChatStatus.Running && view.Items.OfType<ChatAssistantItem>().Any(item => item.Text == "working"), "the slow turn to run");
        var prompts = Lines("users.log").Length;
        var itemsBefore = (await fixture.View(chat)).Items.Count;
        await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "/btw what did we do?"));
        var answered = await fixture.Until(chat, view => view.Items.OfType<ChatNoticeItem>().Any(item => item.Category == ChatNoticeKinds.SideAnswer && !item.Running), "the side answer");
        var bubble = answered.Items.OfType<ChatNoticeItem>().Single(item => item.Category == ChatNoticeKinds.SideAnswer);
        Require(bubble is { Label: "what did we do?", Text: "Side **answer**", Level: ChatNoticeLevel.Info } && bubble.Id.StartsWith("s:", StringComparison.Ordinal), "The answer shows in its own bubble, under the question.");
        var asked = JsonDocument.Parse(Lines("side.log").Single()).RootElement;
        Require(asked.GetProperty("type").GetString() == "control_request" && asked.GetProperty("request").GetProperty("question").GetString() == "what did we do?" &&
            asked.GetProperty("request").GetProperty("history").GetArrayLength() == 0, "The question goes to the running CLI as a side_question control request.");
        Require(Lines("users.log").Length == prompts && !answered.Items.OfType<ChatUserItem>().Any(item => item.Text.Contains("/btw", StringComparison.Ordinal)),
            "A side question is never sent as a prompt nor added to the conversation.");
        Require(answered.Items.Count == itemsBefore + 1, "The CLI's progress frame for the side question adds no row: the bubble is the only new item.");
        Require(answered.Header.Status == ChatStatus.Running && answered.Items.OfType<ChatAssistantItem>().Any(item => item is { Text: "working", Streaming: true }) && Spawns() == spawns,
            "The running turn goes on, uninterrupted, and no second Claude Code starts.");

        // A later question carries the earlier exchange; dismissing one still being answered cancels it and drops its bubble.
        await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "/btw linger a while"));
        var lingering = (await fixture.Until(chat, view => view.Items.OfType<ChatNoticeItem>().Any(item => item is { Category: ChatNoticeKinds.SideAnswer, Running: true }), "the lingering bubble"))
            .Items.OfType<ChatNoticeItem>().Single(item => item is { Category: ChatNoticeKinds.SideAnswer, Running: true });
        await fixture.Until(chat, _ => Lines("side.log").Length == 2, "the second side question to reach the CLI");
        var second = JsonDocument.Parse(Lines("side.log")[1]).RootElement;
        var history = second.GetProperty("request").GetProperty("history");
        Require(history.GetArrayLength() == 1 && history[0].GetProperty("question").GetString() == "what did we do?" && history[0].GetProperty("response").GetString() == "Side **answer**",
            "A later side question carries the earlier question and answer.");
        await fixture.Call(ChatContract.DismissSide, new ChatSideParams(project, chat, lingering.Id));
        var dismissed = await fixture.Until(chat, view => view.Items.All(item => item.Id != lingering.Id), "the dismissed bubble to go");
        await fixture.Until(chat, _ => Lines("cancel.log").Length == 1, "the cancel to reach the CLI");
        Require(Lines("cancel.log")[0].Contains(second.GetProperty("request_id").GetString()!, StringComparison.Ordinal), "Dismissing a side question still being answered cancels its request.");
        await Task.Delay(200);
        Require((await fixture.View(chat)).Items.All(item => item.Id != lingering.Id) && dismissed.Header.Status == ChatStatus.Running, "A canceled side question does not come back, and the turn still runs.");
        await fixture.Call(ChatContract.DismissSide, new ChatSideParams(project, chat, bubble.Id));
        await fixture.Until(chat, view => !view.Items.OfType<ChatNoticeItem>().Any(item => item.Category == ChatNoticeKinds.SideAnswer), "the answered bubble to go");

        var refused = false;
        try { await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "/btw")); }
        catch (Exception error) when (error is PluginCallException or InvalidOperationException) { refused = error.Message.Contains("Type a question after /btw.", StringComparison.Ordinal); }
        Require(refused, "/btw without a question is refused in plain words.");
        await fixture.Call(ChatContract.Close, new ChatKey(project, chat));
    }

    private static async Task RunIn(string directory)
    {
        var holder = new StateHolder();
        string chat = Guid.NewGuid().ToString();
        var argsLog = Path.Combine(directory, "fake", "args.log");
        string[] Spawns() => File.Exists(argsLog) ? File.ReadAllLines(argsLog) : [];
        await using (var fixture = await Start(directory, holder))
        {
            var project = fixture.Project;
            fixture.Watch(chat);
            var clock = Stopwatch.StartNew();
            var opened = await fixture.Call(ChatContract.Open, new ChatOpenParams(project, chat) { PermissionMode = "acceptEdits" });
            Require(clock.Elapsed < TimeSpan.FromSeconds(2) && opened.Status is ChatStatus.Starting or ChatStatus.Idle, "Open returns at once with a header; the child starts in the background.");
            var ready = await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle && view.Header.Models.Count == 4, "the chat to be ready");
            Require(ready.Header is { Model: "fake-model", Version: "9.9", SessionId: { } } &&
                ready.Header.Commands.Any(command => command is { Name: "fix", Source: "skill", ArgumentHint: "<x>" }) &&
                ready.Header.Models.Any(model => model.Id == "new-model") && ready.Header.McpServers is [{ Name: "m", Status: "connected" }] && ready.Header.Agents.SequenceEqual(["Explore"]),
                "Init and the initialize answer fill the header: model, commands from skills, models, agents, MCP servers.");
            Require(Spawns().Last().Contains("--output-format stream-json", StringComparison.Ordinal) && Spawns().Last().Contains("--session-id " + chat, StringComparison.Ordinal) &&
                Spawns().Last().Contains("--permission-mode acceptEdits", StringComparison.Ordinal) && Spawns().Last().Contains("--append-system-prompt-file", StringComparison.Ordinal) &&
                Spawns().Last().Contains("--permission-prompt-tool=stdio", StringComparison.Ordinal) && Spawns().Last().Contains(ClaudeToolPolicy.Flag, StringComparison.Ordinal),
                "A new chat starts the CLI under its id with the stream-json flags, the chosen permission mode, the appended prompt and the built-in worktree tool denied.");
            Require(!(" " + Spawns().Last() + " ").Contains(" -p ", StringComparison.Ordinal) && !Spawns().Last().Contains("--print", StringComparison.Ordinal) && !File.Exists(Path.Combine(directory, "fake", "tty.log")),
                "A chat child runs without -p or --print and with piped stdin, as the Agent SDK starts it; a terminal stdin would start the TUI.");
            var environment = File.ReadAllText(Path.Combine(directory, "fake", "env.log"));
            Require(environment.Contains("TEREDITOR_UI_LAUNCH=claude", StringComparison.Ordinal) && environment.Contains("TEREDITOR_MCP_URL=http://127.0.0.1:1", StringComparison.Ordinal) &&
                environment.Contains("/mcp/chat-fixture-token", StringComparison.Ordinal) && environment.Contains("CLAUDE_CODE_SSE_PORT=", StringComparison.Ordinal),
                "The child gets tereditor's launch marker, its MCP address and the IDE bridge port.");
            Require((await fixture.Call(ChatContract.Open, new ChatOpenParams(project, chat))).SessionId == ready.Header.SessionId && Spawns().Length == 1, "Open is idempotent per chat id.");

            // A streamed answer: partials grow one item, which the complete message then finishes.
            await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "hello"));
            var answered = await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle, "the first answer");
            Require(answered.Items.OfType<ChatAssistantItem>().Single() is { Text: "Hi there", Streaming: false } &&
                answered.Items.OfType<ChatUserItem>().Single() is { Text: "hello", Queued: false } &&
                !answered.Items.OfType<ChatResultItem>().Any() &&
                answered.Header.Usage is { CostUsd: 0.25, ContextTokens: 12, ContextWindow: 200000 },
                "A turn folds into the user item and one assistant item, with no per-turn result row; cost and context go to the header.");
            var assistantId = answered.Items.OfType<ChatAssistantItem>().Single().Id;
            // The channel delivers asynchronously: give the pushes a moment to arrive.
            for (var wait = 0; wait < 100 && !fixture.Pushes.OfType<ChatItemPush>().Any(push => push.Item is ChatAssistantItem { Streaming: false } final && final.Id == assistantId); wait++) await Task.Delay(20);
            Require(fixture.Pushes.OfType<ChatItemPush>().Any(push => push.Item is ChatAssistantItem { Streaming: true } streaming && streaming.Id == assistantId) &&
                fixture.Pushes.OfType<ChatItemPush>().Count(push => push.Item.Id == assistantId) <= 4,
                "Partials reach the view as in-place updates of one item, coalesced.");
            Require(fixture.Pushes.OfType<ChatItemPush>().Count(push => push.Item is ChatUserItem) >= 1 &&
                (await fixture.Call(ChatContract.Snapshot, new ChatKey(project, chat))).Last() is ChatHeaderPush,
                "The snapshot is the items followed by the header, and the channel carried the item pushes.");
            Require(PluginJson.Convert<ChatPush>(JsonSerializer.SerializeToElement(fixture.Pushes.First(), PluginJson.Options)).GetType() == fixture.Pushes.First().GetType(),
                "Pushes keep their kind through the plugin wire encoding that remote hosts use.");
            var rows = await fixture.Call(ClaudeCodeContract.StatusSnapshot, new StatusSnapshotParams(project));
            Require(rows.Single(row => row.TabKey == chat).Status == ClaudeCodeStatus.Done, "A result marks the chat's status Done for badges and notifications.");

            // A tool call and its result, cut at the wire limit with the whole text on request.
            await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "use a tool"));
            var tools = await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle && view.Items.OfType<ChatToolItem>().Count() == 2, "the tool turn");
            var bash = tools.Items.OfType<ChatToolItem>().Single(tool => tool.Name == "Bash");
            var edit = tools.Items.OfType<ChatToolItem>().Single(tool => tool.Name == "Edit");
            Require(bash is { State: ChatToolState.Done, Summary: "ls -la", OutputTruncated: true } && bash.Output!.Length == ChatContract.OutputLimit &&
                edit is { State: ChatToolState.Failed, FilePath: "/tmp/x.txt", Output: "boom" },
                "A tool item carries its summary, state, file path and output cut at the limit.");
            Require((await fixture.Call(ChatContract.ItemDetail, new ChatDetailParams(project, chat, bash.Id))).Text.Length == 20000, "The cut output is served whole by ItemDetail.");

            // A subagent: its messages nest under the Task call, and the task reaches the header.
            await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "run an agent"));
            var nested = await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle, "the subagent turn");
            var task = nested.Items.OfType<ChatToolItem>().Single(tool => tool.Name == "Task");
            Require(task is { TaskId: "task-1", State: ChatToolState.Done, Output: "all done" } &&
                nested.Items.OfType<ChatAssistantItem>().Single(item => item.Text == "Inside").ParentId == "toolu_task" &&
                nested.Items.OfType<ChatToolItem>().Single(tool => tool.Name == "Read").ParentId == "toolu_task" &&
                nested.Header.Tasks is [{ TaskId: "task-1", Kind: ChatTaskKind.Subagent, Status: ChatTaskStatus.Done, ToolUseId: "toolu_task", LastTool: "Read", Tokens: 99 }],
                "Subagent output nests by parent_tool_use_id, and the task notification settles the header task.");
            await fixture.Call(ChatContract.StopTask, new ChatTaskParams(project, chat, "task-1"));

            // A permission request blocks the chat until answered; the answer carries the rule suggestions when remembered.
            await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "needs perm"));
            var asked = await fixture.Until(chat, view => view.Header.Status == ChatStatus.AwaitingPermission && view.Items.OfType<ChatPermissionItem>().Any(), "the permission request");
            var permission = asked.Items.OfType<ChatPermissionItem>().Single();
            Require(permission is { RequestId: "perm-1", ToolName: "Write", Title: "Write z", Decision: ChatPermissionDecision.Pending, Suggestions: not null } &&
                (await fixture.Call(ClaudeCodeContract.StatusSnapshot, new StatusSnapshotParams(project))).Single(row => row.TabKey == chat).Status == ClaudeCodeStatus.Blocked,
                "A can_use_tool request becomes a pending permission item and blocks the status.");
            await fixture.Call(ChatContract.Answer, new ChatAnswerParams(project, chat, "perm-1", true) { Remember = true });
            var granted = await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle, "the permitted turn");
            var answer = File.ReadAllText(Path.Combine(directory, "fake", "answer.txt"));
            Require(granted.Items.OfType<ChatPermissionItem>().Single().Decision == ChatPermissionDecision.Allowed &&
                answer.Contains("\"behavior\":\"allow\"", StringComparison.Ordinal) && answer.Contains("\"request_id\":\"perm-1\"", StringComparison.Ordinal) &&
                answer.Contains("\"updatedPermissions\":[{\"type\":\"addRules\"", StringComparison.Ordinal) && answer.Contains("\"updatedInput\"", StringComparison.Ordinal),
                "Allowing with Remember answers the control request with the input and the CLI's own suggestions.");

            // The model changes in the header only once the CLI confirms; permission mode likewise.
            var switching = fixture.Call(ChatContract.SetModel, new ChatSetParams(project, chat, "new-model"));
            await Task.Delay(150);
            Require(!switching.IsCompleted && (await fixture.View(chat)).Header.Model == "fake-model", "The header keeps the old model while the CLI has not confirmed the switch.");
            Require((await switching).Model == "new-model" && (await fixture.View(chat)).Header.Model == "new-model", "The confirmed switch reaches the header.");
            // A family the CLI reports that tereditor has never heard of (Fable) is listed with its own family, description and efforts, and selecting it sends its value.
            var reported = (await fixture.View(chat)).Header.Models;
            Require(reported.Select(model => model.Id).SequenceEqual(["fake-model", "new-model", "fable", "claude-sonnet-5-5"]) && reported.Select(model => model.Family).SequenceEqual([null, null, "fable", "sonnet"]) &&
                reported.Single(model => model.Id == "fable") is { Label: "Fable 5.2", Description: "For your toughest challenges", Provider: "Anthropic", Efforts: ["low", "medium", "max"] },
                "Every model the CLI reports is listed, an unknown family such as Fable with its own family, description and efforts.");
            Require((await fixture.Call(ChatContract.SetModel, new ChatSetParams(project, chat, "fable"))).Model == "fable" &&
                File.ReadAllText(Path.Combine(directory, "fake", "setmodel.log")).Contains("\"model\":\"fable\"", StringComparison.Ordinal), "Selecting Fable sends its value to the CLI.");
            await fixture.Call(ChatContract.SetModel, new ChatSetParams(project, chat, "new-model"));
            Require((await fixture.Call(ChatContract.SetPermissionMode, new ChatSetParams(project, chat, "plan"))).PermissionMode == "plan", "A confirmed permission mode reaches the header.");

            // Questions, compaction and failures.
            await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "please ask"));
            var asking = await fixture.Until(chat, view => view.Header.Status == ChatStatus.AwaitingPermission && view.Items.OfType<ChatQuestionItem>().Any(), "the question");
            var question = asking.Items.OfType<ChatQuestionItem>().Single();
            Require(question is { RequestId: "ask-1", Decision: ChatPermissionDecision.Pending } && question.Questions is [{ Question: "Pick one?", Header: "Pick", MultiSelect: false, Options: [{ Label: "A", Description: "first" }, { Label: "B" }] }, { MultiSelect: true }] &&
                !asking.Items.OfType<ChatPermissionItem>().Any(item => item.RequestId == "ask-1"), "An AskUserQuestion request becomes a typed question item, not a permission.");
            await fixture.Call(ChatContract.AnswerQuestion, new ChatAnswerQuestionParams(project, chat, "ask-1") { Answers = new Dictionary<string, string> { ["Pick one?"] = "A", ["Which more?"] = "X, Y" } });
            var asked2 = await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle && view.Items.OfType<ChatQuestionItem>().Single().Decision == ChatPermissionDecision.Allowed, "the answered question");
            var reply = File.ReadAllText(Path.Combine(directory, "fake", "ask.txt"));
            Require(asked2.Items.OfType<ChatQuestionItem>().Single().Answers!["Which more?"] == "X, Y" && reply.Contains("\"behavior\":\"allow\"", StringComparison.Ordinal) &&
                reply.Contains("\"answers\":{\"Pick one?\":\"A\",\"Which more?\":\"X, Y\"}", StringComparison.Ordinal) && reply.Contains("\"questions\":[{\"question\":\"Pick one?\"", StringComparison.Ordinal),
                "Answering sends the CLI its own questions back with the answers keyed by question text.");
            await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "compact now"));
            var compacted = await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle && view.Items.OfType<ChatNoticeItem>().Any(notice => notice.Category == ChatNoticeKinds.Compaction), "the compaction notice");
            Require(compacted.Items.OfType<ChatNoticeItem>().Single(notice => notice.Category == ChatNoticeKinds.Compaction).Text == "Compacted chat · auto · 1k tokens freed", "A compact boundary becomes a compaction notice with the trigger and the size freed.");
            await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "this will fail"));
            var failed = await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle && view.Items.OfType<ChatNoticeItem>().Any(notice => notice.Category == ChatNoticeKinds.Failure), "the failure notice");
            Require(failed.Items.OfType<ChatNoticeItem>().Single(notice => notice.Category == ChatNoticeKinds.Failure) is { Level: ChatNoticeLevel.Error, Subtype: "error_during_execution", Retryable: true, Text: "API Error: overloaded" } &&
                (await fixture.Call(ClaudeCodeContract.StatusSnapshot, new StatusSnapshotParams(project))).Single(row => row.TabKey == chat).Status == ClaudeCodeStatus.Failed,
                "A failed result adds a retryable failure notice and marks the status Failed.");

            // An interrupt ends a turn that has not finished.
            await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "something slow"));
            var running = await fixture.Until(chat, view => view.Header.Status == ChatStatus.Running && view.Items.OfType<ChatAssistantItem>().Any(item => item.Text == "working" && item.Streaming), "the slow turn");
            await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "queued while running"));
            Require((await fixture.View(chat)).Items.OfType<ChatUserItem>().Single(item => item.Text == "queued while running").Queued, "A message sent during a turn is marked queued.");
            // Queued messages can be cancelled or edited until the CLI takes them up.
            var queuedItem = (await fixture.View(chat)).Items.OfType<ChatUserItem>().Single(item => item.Text == "queued while running");
            await fixture.Call(ChatContract.Dequeue, new ChatQueuedParams(project, chat, queuedItem.Id));
            for (var wait = 0; wait < 100 && !fixture.Pushes.OfType<ChatRemovePush>().Any(push => push.ItemId == queuedItem.Id); wait++) await Task.Delay(20);
            Require((await fixture.View(chat)).Items.All(item => item.Id != queuedItem.Id) && fixture.Pushes.OfType<ChatRemovePush>().Any(push => push.ItemId == queuedItem.Id),
                "Dequeue cancels the prompt in the CLI and removes its item, with a remove push.");
            await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "queued first"));
            var first = (await fixture.View(chat)).Items.OfType<ChatUserItem>().Single(item => item.Text == "queued first");
            await fixture.Call(ChatContract.EditQueued, new ChatEditQueuedParams(project, chat, first.Id, "queued second"));
            var edited = await fixture.View(chat);
            Require(edited.Items.All(item => item.Id != first.Id) && edited.Items.OfType<ChatUserItem>().Single(item => item.Text == "queued second").Queued, "Editing a queued message cancels it and queues the new text.");
            await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "taken already"));
            var taken = (await fixture.View(chat)).Items.OfType<ChatUserItem>().Single(item => item.Text == "taken already");
            try
            {
                await fixture.Call(ChatContract.Dequeue, new ChatQueuedParams(project, chat, taken.Id));
                throw new InvalidOperationException("A taken message was dequeued.");
            }
            catch (PluginCallException) { }
            Require((await fixture.View(chat)).Items.Any(item => item.Id == taken.Id), "A message the CLI already took up stays, and the cancel is refused.");
            // Send now: interrupts the running turn, sends the chosen queued message first and queues the others again behind it in order.
            await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "queued alpha"));
            await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "queued beta"));
            var beforeNow = await fixture.View(chat);
            var beta = beforeNow.Items.OfType<ChatUserItem>().Single(item => item.Text == "queued beta");
            Require(beforeNow.Header.CanSendQueuedNow && beforeNow.Header.Status == ChatStatus.Running, "The host offers send-now, and a turn runs.");
            await fixture.Call(ChatContract.SendQueuedNow, new ChatQueuedParams(project, chat, beta.Id));
            var afterNow = await fixture.View(chat);
            var texts = afterNow.Items.OfType<ChatUserItem>().Select(item => item.Text).Where(text => text is "queued alpha" or "queued beta").ToList();
            Require(texts.SequenceEqual(["queued beta", "queued alpha"]) && afterNow.Items.All(item => item.Id != beta.Id) &&
                afterNow.Items.OfType<ChatAssistantItem>().All(item => !item.Streaming),
                "Send now interrupts the turn, then sends the chosen message ahead of the other queued ones: " + string.Join(", ", texts));
            try
            {
                await fixture.Call(ChatContract.SendQueuedNow, new ChatQueuedParams(project, chat, taken.Id));
                throw new InvalidOperationException("A taken message was sent now.");
            }
            catch (PluginCallException) { }
            await fixture.Call(ChatContract.Interrupt, new ChatKey(project, chat));
            var interrupted = await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle, "the interrupt");
            Require(interrupted.Items.OfType<ChatAssistantItem>().All(item => !item.Streaming), "An interrupt settles the streaming item.");

            // An image the UI sends as bytes reaches the child as a base64 image block; the transcript keeps the name and not the bytes.
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAC0lEQVR4nGP4DwQACfsD/fteaysAAAAASUVORK5CYII=");
            await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "hello with a picture [Image #1]") { Attachments = [new ChatAttachment("Image #1", "") { Kind = "image", MediaType = "image/png", Data = png }] });
            var imageLog = Path.Combine(directory, "fake", "image.txt");
            for (var wait = 0; wait < 60 && !File.Exists(imageLog); wait++) await Task.Delay(50);
            var sentLine = File.Exists(imageLog) ? File.ReadAllText(imageLog) : "";
            Require(sentLine.Contains("\"type\":\"image\"", StringComparison.Ordinal) && sentLine.Contains("\"media_type\":\"image/png\"", StringComparison.Ordinal) && sentLine.Contains(Convert.ToBase64String(png), StringComparison.Ordinal) && sentLine.Contains("hello with a picture [Image #1]", StringComparison.Ordinal),
                "The child receives the pasted image as a base64 image block with its media type, and the pointer text stays in the prompt: " + sentLine);
            await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle, "the picture turn");
            var pictured = (await fixture.View(chat)).Items.OfType<ChatUserItem>().Last(item => item.Attachments is { Count: > 0 });
            Require(pictured.Attachments![0].Name == "Image #1" && pictured.Attachments[0].Data is null, "The transcript keeps the attachment's name, not its bytes.");
            var refused = false;
            try { await fixture.Call(ChatContract.Send, new ChatSendParams(project, chat, "too big") { Attachments = [new ChatAttachment("huge.png", "") { MediaType = "image/png", Data = new byte[ChatAttachment.MaxDataBytes + 1] }] }); }
            catch (PluginCallException) { refused = true; }
            Require(refused, "An attachment over the cap is refused with a message.");

            // The effort changes live: no restart, no notice, and the header follows once the CLI has confirmed it.
            var before = Spawns().Length;
            var effort = await fixture.Call(ChatContract.SetEffort, new ChatSetParams(project, chat, "high"));
            Require(ready.Header.Models.Single(model => model.Id == "fake-model").Efforts.SequenceEqual(["low", "high"]), "Models carry the efforts the CLI reports.");
            Require(effort.Effort == "high" && effort.Status == ChatStatus.Idle && Spawns().Length == before, "A new effort is applied live: the child is not restarted.");
            Require(!(await fixture.View(chat)).Items.OfType<ChatNoticeItem>().Any(notice => notice.Text.Contains("Restarting", StringComparison.Ordinal)), "The live path leaves no restart notice.");

            // A CLI that rejects the request gets the restart on the same session, with the notice.
            var legacy = await fixture.Call(ChatContract.SetEffort, new ChatSetParams(project, chat, "legacy"));
            await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle && view.Header.Effort == "legacy", "the restart");
            Require(Spawns().Length == before + 1 && Spawns().Last().Contains("--effort legacy", StringComparison.Ordinal) && Spawns().Last().Contains("--session-id " + chat, StringComparison.Ordinal), "A rejected live change restarts the child on the same session.");
            Require((await fixture.View(chat)).Items.OfType<ChatNoticeItem>().Any(notice => notice.Text.Contains("effort legacy", StringComparison.Ordinal)), "The fallback restart leaves a notice.");
            effort = await fixture.Call(ChatContract.SetEffort, new ChatSetParams(project, chat, "high"));
            Require(effort.Effort == "high" && Spawns().Length == before + 1, "The restarted child takes the live change again.");

            // A name the user gave the chat is kept with the chat and shown as its header's title.
            await fixture.Call(ChatContract.SetTitle, new ChatSetParams(project, chat, "  Release notes  "));
            Require((await fixture.View(chat)).Header.Title == "Release notes", "A renamed chat shows the trimmed name as its title.");

            // One session, one child: a second tab cannot resume a session another tab of the workspace is running.
            var runningSession = (await fixture.View(chat)).Header.SessionId!;
            var duplicate = "";
            try { await fixture.Call(ChatContract.Open, new ChatOpenParams(project, "second-" + Guid.NewGuid().ToString("N")[..6]) { ResumeSessionId = runningSession }); }
            catch (PluginCallException error) { duplicate = error.Message; }
            Require(duplicate.Contains("already open in another tab", StringComparison.Ordinal) && duplicate.Contains(chat, StringComparison.Ordinal), "Resuming a session another tab runs is refused with the chat that has it: " + duplicate);
            var listed = (await fixture.Call(ChatContract.Sessions, new ChatSessionsParams(project))).Sessions.FirstOrDefault(info => info.SessionId == runningSession);
            Require(listed is null || listed.ChatId == chat && listed.StartedIn == "chat", "The session list names the chat that runs a session and says a chat started it.");

            var sessionId = (await fixture.View(chat)).Header.SessionId!;
            await fixture.Call(ChatContract.Close, new ChatKey(project, chat));
            // Reopening replays the transcript into a new session, so the host keeps nothing of a closed chat (it kept every item, for the app's life).
            Require((await fixture.Call(ChatContract.Snapshot, new ChatKey(project, chat))).All(push => push is ChatDraftPush), "A closed chat leaves no session on the host.");
            var grandchild = int.Parse(File.ReadAllText(Path.Combine(directory, "fake", "grandchild.pid")).Trim());
            var gone = false;
            for (var wait = 0; wait < 40 && !gone; wait++)
            {
                try { using var survivor = Process.GetProcessById(grandchild); gone = survivor.HasExited; }
                catch (ArgumentException) { gone = true; }
                if (!gone) await Task.Delay(50);
            }
            Require(gone, "Closing takes the child's whole process group, a grandchild it started included.");
            Require((await fixture.Call(ChatContract.Files, new ChatFilesParams(project, "x"))).Paths is not null && (await fixture.Call(ChatContract.Sessions, new ChatSessionsParams(project))).Sessions is not null,
                "The sessions and file lookups answer.");

            // The @ mention search ranks files and directories fuzzily, lists the top level for an empty query, and walks a folder that is not a repository.
            string[] tree = ["src/main.c", "src/my_config.ts", "README.md", "docs/guide/my-notes.md", "MyXargs/myxargs.c"];
            var byName = ChatFileSearch.Rank(tree, "my", 50);
            Require(byName.Contains("MyXargs/") && byName.Contains("src/my_config.ts") && !byName.Contains("README.md"), "A mention query matches names, directories included: " + string.Join(", ", byName));
            Require(ChatFileSearch.Rank(tree, "mcfg", 50).FirstOrDefault() == "src/my_config.ts", "A mention query matches its characters in order.");
            Require(ChatFileSearch.Rank(tree, "", 50).SequenceEqual(["docs/", "MyXargs/", "src/", "README.md"]), "An empty mention query lists the top level, directories first.");
            var walked = Path.Combine(directory, "mention-walk-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(walked, "a"));
            Directory.CreateDirectory(Path.Combine(walked, "node_modules"));
            File.WriteAllText(Path.Combine(walked, "a", "b.txt"), "");
            File.WriteAllText(Path.Combine(walked, "node_modules", "x.js"), "");
            Require(ChatFileSearch.Walk(walked, 100, default).SequenceEqual(["a/b.txt"]), "A folder outside Git is walked without dependency directories.");
            Directory.Delete(walked, recursive: true);

            // Session titles come from the first prompt as one clean line: command wrappers read as the command, caveats and command output are skipped.
            var wrapped = Guid.NewGuid().ToString();
            var plain = Guid.NewGuid().ToString();
            var wrappedPath = AgentResume.ExpectedTranscriptPath(project, wrapped)!;
            Directory.CreateDirectory(Path.GetDirectoryName(wrappedPath)!);
            File.WriteAllLines(wrappedPath,
            [
                """{"type":"user","message":{"content":"Caveat: The messages below were generated by the user while running local commands. DO NOT respond."}}""",
                """{"type":"user","message":{"content":"<command-name>/clear</command-name>\n<command-message>clear</command-message>\n<command-args></command-args>"}}"""
            ]);
            File.WriteAllLines(AgentResume.ExpectedTranscriptPath(project, plain)!, ["""{"type":"user","message":{"content":"Action: fix it\n\n  Reason:   because\nOutcome: ok"}}"""]);
            try
            {
                var titles = (await fixture.Call(ChatContract.Sessions, new ChatSessionsParams(project))).Sessions.ToDictionary(info => info.SessionId, info => info.Title);
                Require(titles.GetValueOrDefault(wrapped) == "/clear" && titles.GetValueOrDefault(plain) == "Action: fix it Reason: because Outcome: ok", $"Session titles are one clean line ({titles.GetValueOrDefault(wrapped)} / {titles.GetValueOrDefault(plain)}).");
            }
            finally { File.Delete(wrappedPath); File.Delete(AgentResume.ExpectedTranscriptPath(project, plain)!); }

            // @ path completion lists one host directory: directories first, prefix-filtered, hidden only on a dot, ~ against the home.
            var listed2 = Path.Combine(directory, "complete");
            Directory.CreateDirectory(Path.Combine(listed2, "Beta"));
            Directory.CreateDirectory(Path.Combine(listed2, "alpha"));
            Directory.CreateDirectory(Path.Combine(listed2, ".hid"));
            File.WriteAllText(Path.Combine(listed2, "aardvark.txt"), "");
            File.WriteAllText(Path.Combine(listed2, "zed.txt"), "");
            async Task<string> Complete(string prefix) => string.Join(",", (await fixture.Call(ChatContract.CompletePath, new ChatPathParams(project, chat, prefix))).Entries.Select(entry => entry.Name + (entry.IsDirectory ? "/" : "")));
            var slash = listed2.Replace('\\', '/') + "/";
            Require(await Complete(slash) == "alpha/,Beta/,aardvark.txt,zed.txt", "Path completion lists directories first, then files, hiding dot entries: " + await Complete(slash));
            Require(await Complete(slash + "A") == "alpha/,aardvark.txt" && await Complete(slash + ".") == ".hid/" && await Complete(slash + "q") == "", "The last segment filters by prefix ignoring case; a dot shows hidden entries.");
            Require(await Complete(slash + "missing/") == "" && await Complete(slash + "zed.txt/") == "", "A missing directory or a file lists nothing, without an error.");
            var realHome = Environment.GetEnvironmentVariable("HOME");
            try
            {
                Environment.SetEnvironmentVariable("HOME", directory);
                Require(await Complete("~/complete/z") == "zed.txt", "~ expands against the host user's home.");
            }
            finally { Environment.SetEnvironmentVariable("HOME", realHome); }

            // Revival without a transcript starts afresh under the recorded id, with the recorded choices.
            await fixture.Call(ChatContract.Open, new ChatOpenParams(project, chat));
            var revivedBare = await fixture.Until(chat, view => view.Header.Status == ChatStatus.Idle, "the revival without a transcript");
            Require(Spawns().Last().Contains("--session-id " + sessionId, StringComparison.Ordinal) && !Spawns().Last().Contains("--resume", StringComparison.Ordinal) &&
                Spawns().Last().Contains("--model new-model", StringComparison.Ordinal) && Spawns().Last().Contains("--effort high", StringComparison.Ordinal) &&
                Spawns().Last().Contains("--permission-mode plan", StringComparison.Ordinal), "A chat whose session left no transcript restarts under its id with its recorded model, effort and mode.");
            await fixture.Call(ChatContract.Close, new ChatKey(project, chat));
        }

        // An app restart: a new runtime has no sessions, only the persisted record and the transcript on disk.
        var home = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")!;
        var resumed = Guid.NewGuid().ToString();
        await using (var fixture = await Start(directory, holder))
        {
            var project = fixture.Project;
            await fixture.Call(ChatContract.Open, new ChatOpenParams(project, resumed) { Model = "fake-model" });
            await fixture.Until(resumed, view => view.Header.Status == ChatStatus.Idle, "a fresh chat");
            await fixture.Call(ChatContract.Close, new ChatKey(project, resumed));
        }
        var transcript = AgentResume.ExpectedTranscriptPath(Path.Combine(directory, "project"), resumed)!;
        Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
        File.WriteAllLines(transcript,
        [
            """{"type":"user","uuid":"u-1","parentUuid":null,"isSidechain":false,"message":{"role":"user","content":"first question"}}""",
            """{"type":"assistant","uuid":"a-1","parentUuid":"u-1","message":{"id":"r1","content":[{"type":"text","text":"first answer"}]}}""",
            """{"type":"assistant","uuid":"a-2","parentUuid":"a-1","message":{"id":"r2","content":[{"type":"tool_use","id":"toolu_agent","name":"Task","input":{"description":"dig"}}]}}""",
            """{"type":"user","uuid":"u-2","parentUuid":"a-2","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_agent","content":"agent report"}]}}""",
            """{"type":"user","uuid":"u-3","parentUuid":"u-2","isSidechain":false,"message":{"role":"user","content":"second question"}}""",
            """{"type":"assistant","uuid":"a-3","parentUuid":"u-3","message":{"id":"r3","content":[{"type":"text","text":"second answer"}]}}"""
        ]);
        var subagents = Path.Combine(Path.GetDirectoryName(transcript)!, resumed, "subagents");
        Directory.CreateDirectory(subagents);
        File.WriteAllText(Path.Combine(subagents, "agent-a1.meta.json"), """{"toolUseId":"toolu_agent"}""");
        File.WriteAllLines(Path.Combine(subagents, "agent-a1.jsonl"),
        [
            """{"type":"user","isSidechain":true,"uuid":"s-0","message":{"role":"user","content":"dig into it"}}""",
            """{"type":"assistant","isSidechain":true,"uuid":"s-1","message":{"id":"sa1","content":[{"type":"text","text":"digging"}]}}"""
        ]);
        await using (var fixture = await Start(directory, holder))
        {
            var project = fixture.Project;
            fixture.Watch(resumed);
            await fixture.Call(ChatContract.Open, new ChatOpenParams(project, resumed));
            var revived = await fixture.Until(resumed, view => view.Header.Status == ChatStatus.Idle && view.Items.OfType<ChatAssistantItem>().Count() == 3, "the revival with a transcript");
            Require(Spawns().Last().Contains("--resume " + resumed, StringComparison.Ordinal) && !Spawns().Last().Contains("--session-id", StringComparison.Ordinal) &&
                Spawns().Last().Contains("--model fake-model", StringComparison.Ordinal), "A chat whose transcript exists resumes its session with the recorded model after a restart.");
            Require(revived.Items.OfType<ChatUserItem>().Select(item => item.Text).SequenceEqual(["first question", "second question"]) &&
                revived.Items.OfType<ChatToolItem>().Single() is { Name: "Task", Output: "agent report", State: ChatToolState.Done } &&
                revived.Items.OfType<ChatAssistantItem>().Single(item => item.Text == "digging").ParentId == "toolu_agent",
                "The transcript replays into the conversation, tool results and the subagent's nested output included.");
            Require(fixture.Pushes.OfType<ChatResetPush>().Any(), "A revival emits a reset before the replayed items.");
            var firstItem = fixture.Pushes.ToArray().SkipWhile(push => push is not ChatResetPush).Skip(1).First();
            Require(firstItem is ChatItemPush, "Replayed items follow the reset.");
            var statuses = await fixture.Call(ClaudeCodeContract.StatusSnapshot, new StatusSnapshotParams(project));
            Require(statuses.Any(row => row.TabKey == resumed), "A revived chat reports status like a launch of tereditor's own.");

            // Rewind keeps what preceded the prompt and continues from there under a new session.
            await fixture.Call(ChatContract.Rewind, new ChatRewindParams(project, resumed, "u-3"));
            var rewound = await fixture.Until(resumed, view => view.Header.Status == ChatStatus.Idle && view.Items.OfType<ChatAssistantItem>().All(item => item.Text != "second answer"), "the rewind");
            Require(Spawns().Last().Contains("--resume " + resumed, StringComparison.Ordinal) && Spawns().Last().Contains("--fork-session", StringComparison.Ordinal) &&
                Spawns().Last().Contains("--resume-session-at u-2", StringComparison.Ordinal) && rewound.Items.OfType<ChatUserItem>().Single().Text == "first question",
                "A rewind replays up to the prompt and resumes the CLI at the message before it, as a fork.");
            var forked = await fixture.Call(ChatContract.Fork, new ChatRewindParams(project, resumed, "u-3"));
            await fixture.Call(ChatContract.Open, new ChatOpenParams(project, forked.ChatId));
            await fixture.Until(forked.ChatId, view => view.Header.Status == ChatStatus.Idle, "the fork");
            Require(forked.ChatId != resumed && Spawns().Last().Contains("--fork-session", StringComparison.Ordinal) && Spawns().Last().Contains("--resume-session-at u-2", StringComparison.Ordinal),
                "A fork is a new chat that branches from the source session before the chosen prompt.");
        }
        Require(Directory.Exists(home), "The checks ran against their own Claude home.");
    }
}