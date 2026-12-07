using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.A2ui;
using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.A2ui.Host;

/// <summary>
/// The A2UI surfaces of every agent tab, keyed by workspace and tab key. The host engine validates and stores what an
/// agent sends, answers its renderer function calls and keeps the data model the UI edits; clients render the
/// published snapshot and patch it with each batch. An action goes to a waiting <c>a2ui</c> call, else into the
/// agent's prompt (typed into its terminal, or put in its chat's composer by the client), never sent on its own.
/// </summary>
internal sealed class A2uiStore
{
    static A2uiStore() => PluginJson.Register(A2uiHostJson.Default);

    internal const string StateName = "surfaces";

    /// <summary>Messages the agent has not seen yet, per tab; older ones drop first.</summary>
    internal const int MaxInbox = 50;

    /// <summary>The longest action text typed into a prompt; a longer one is cut and points at a2ui_read.</summary>
    internal const int MaxPromptChars = 4000;

    internal const int MaxWaitSeconds = 600;

    internal const string ToolDescription =
        "Show an interactive A2UI 1.0 surface (forms, cards, lists, tabs, buttons, inputs, images) in the tereditor workbench, " +
        "in a pane beside this terminal or chat. Send `messages`: createSurface (surfaceId, catalogId " +
        "\"https://a2ui.org/specification/v1_0/catalogs/basic/catalog.json\", optional sendDataModel), updateComponents (a flat " +
        "list with ids and one \"root\"), updateDataModel (path, value), deleteSurface, callRendererFunction or agentFunctionResponse; " +
        "every message has \"version\": \"1.0\". Bind values with {\"@path\": \"/x\"}, call functions with {\"@call\": \"name\", \"args\": {}}. " +
        "Components: Text, Image, Icon, Video, AudioPlayer, Row, Column, List, Card, Tabs, Modal, Divider, Button, TextField, CheckBox, " +
        "ChoicePicker, Slider, DateTimeInput. Later calls patch the same surfaces in place. The result lists errors (VALIDATION_FAILED, " +
        "INTEGRITY_ERROR, …), renderer function responses and what the user did since your last call. Set `waitSeconds` to wait for the " +
        "user's next action (a Button event) and get it in the result; without a waiting call, the action is typed into your prompt " +
        "unsent. Web images show only after the user clicks them unless they chose otherwise; links open only after the user confirms.";

    internal const string ReadDescription =
        "Read this tab's A2UI surfaces as JSON: each surface's id, catalog, components and current data model (with the user's edits), " +
        "and the renderer messages you have not seen yet (actions, errors, agent function calls). Only this tab's own surfaces are readable.";

    internal interface IPersistence
    {
        Dictionary<string, Dictionary<string, A2uiStoredTab>> Read();
        void Write(Dictionary<string, Dictionary<string, A2uiStoredTab>> value);
    }

    private sealed class Nowhere : IPersistence
    {
        public Dictionary<string, Dictionary<string, A2uiStoredTab>> Read() => [];
        public void Write(Dictionary<string, Dictionary<string, A2uiStoredTab>> value) { }
    }

    private sealed class Tab(string title)
    {
        public A2uiSession Session { get; } = new();
        public string Title { get; set; } = title;
        public long Seq { get; set; }
        public JsonArray? Batch { get; set; }
        public string? Cwd { get; set; }
        public List<JsonObject> Inbox { get; } = [];
        public TaskCompletionSource<JsonObject>? Waiter { get; set; }
    }

    private readonly Lock gate = new();
    private readonly Dictionary<(string Workspace, string Tab), Tab> tabs = [];
    private Action<A2uiChanged>? publish;
    private Func<string, string, bool> isTerminal = (_, _) => false;
    private Action<TerminalRef, string>? typeInto;
    private IPersistence persisted = new Nowhere();
    private bool loaded;

    /// <param name="terminalLookup">Whether a workspace and tab key name a live terminal (an action is typed there); otherwise the tab is a chat.</param>
    /// <param name="writeTerminal">Types text into a terminal without pressing Enter.</param>
    internal void Connect(Action<A2uiChanged>? publisher, Func<string, string, bool>? terminalLookup = null, Action<TerminalRef, string>? writeTerminal = null, IPersistence? persistence = null)
    {
        lock (gate)
        {
            publish = publisher;
            isTerminal = terminalLookup ?? ((_, _) => false);
            typeInto = writeTerminal;
            if (persistence is null) return;
            persisted = persistence;
            if (loaded) return;
            loaded = true;
            foreach (var (workspaceId, stored) in persistence.Read())
                foreach (var (tabKey, saved) in stored)
                {
                    var tab = new Tab(saved.Title) { Cwd = saved.Cwd, Seq = 1 };
                    try { tab.Session.Restore(JsonNode.Parse(saved.Snapshot.GetRawText())); }
                    catch (JsonException) { continue; }
                    if (tab.Session.Surfaces.Count > 0) tabs[(workspaceId, tabKey)] = tab;
                }
        }
    }

    /// <summary>The a2ui tool: processes the messages, publishes the new state and, when asked, waits for an action.</summary>
    internal async ValueTask<PluginToolResult> RunTool(TerminalRef terminal, string? cwd, A2uiToolParams arguments, CancellationToken cancellationToken)
    {
        var messages = Messages(arguments.Messages, out var parseError);
        if (parseError is not null) return new PluginToolResult(new JsonObject { ["errors"] = new JsonArray(Problem(parseError)) }.ToJsonString()) { IsError = true };
        var wait = Math.Clamp(arguments.WaitSeconds ?? 0, 0, MaxWaitSeconds);
        JsonObject result;
        A2uiChanged changed;
        Task<JsonObject>? action = null;
        lock (gate)
        {
            var key = (terminal.WorkspaceId, terminal.TabKey);
            if (!tabs.TryGetValue(key, out var tab)) tabs[key] = tab = new Tab("Agent UI");
            if (cwd is { Length: > 0 }) tab.Cwd = cwd;
            var produced = tab.Session.Process(messages);
            tab.Seq++;
            tab.Batch = new JsonArray([.. messages.Select(message => message?.DeepClone())]);
            result = Outcome(tab, produced);
            if (wait > 0)
            {
                tab.Waiter?.TrySetCanceled(CancellationToken.None);
                tab.Waiter = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
                action = tab.Waiter.Task;
            }
            changed = Payload(terminal.WorkspaceId);
            Save();
        }
        publish?.Invoke(changed);
        if (action is null) return new PluginToolResult(result.ToJsonString());
        try
        {
            result["action"] = await action.WaitAsync(TimeSpan.FromSeconds(wait), cancellationToken);
        }
        catch (TimeoutException) { result["waited"] = $"No action within {wait} seconds."; }
        catch (OperationCanceledException) { result["waited"] = "The wait was canceled."; }
        finally
        {
            lock (gate)
                if (tabs.TryGetValue((terminal.WorkspaceId, terminal.TabKey), out var tab) && tab.Waiter?.Task == action) tab.Waiter = null;
        }
        return new PluginToolResult(result.ToJsonString());
    }

    private static IReadOnlyList<JsonNode?> Messages(JsonElement value, out string? error)
    {
        error = null;
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString() ?? "";
            if (text.Length > A2uiProtocol.MaxPayloadBytes) { error = $"The payload is larger than {A2uiProtocol.MaxPayloadBytes} bytes."; return []; }
            var (parsed, problem) = A2uiProtocol.ParsePayload(text);
            error = problem;
            return parsed;
        }
        var raw = value.GetRawText();
        if (raw.Length > A2uiProtocol.MaxPayloadBytes) { error = $"The payload is larger than {A2uiProtocol.MaxPayloadBytes} bytes."; return []; }
        JsonNode? node;
        try { node = JsonNode.Parse(raw, documentOptions: new JsonDocumentOptions { MaxDepth = 256 }); }
        catch (JsonException failure) { error = "The messages are not valid JSON: " + failure.Message; return []; }
        return node switch
        {
            JsonArray array => [.. array.Select(message => message?.DeepClone())],
            JsonObject single => [single.DeepClone()],
            _ => Fail(out error)
        };

        static IReadOnlyList<JsonNode?> Fail(out string? error)
        {
            error = "`messages` must be an array of A2UI message objects, one object, or a JSON Lines string.";
            return [];
        }
    }

    private static JsonObject Problem(string message) => new() { ["code"] = "VALIDATION_FAILED", ["message"] = message };

    /// <summary>The tool's answer: the surfaces, the errors and responses this call produced, then what the agent missed.</summary>
    private static JsonObject Outcome(Tab tab, IReadOnlyList<JsonObject> produced)
    {
        var surfaces = new JsonArray();
        var warnings = new JsonArray();
        foreach (var surface in tab.Session.Surfaces)
        {
            surfaces.Add((JsonNode)new JsonObject { ["surfaceId"] = surface.Id, ["components"] = surface.Components.Count, ["hasRoot"] = surface.Components.ContainsKey("root") });
            foreach (var problem in A2uiTree.Integrity(tab.Session, surface).Take(10)) warnings.Add((JsonNode)$"{surface.Id}: {problem}");
        }
        var result = new JsonObject { ["surfaces"] = surfaces, ["messages"] = new JsonArray([.. produced.Select(message => (JsonNode)message.DeepClone())]) };
        if (warnings.Count > 0) result["warnings"] = warnings;
        if (tab.Inbox.Count > 0)
        {
            result["sinceLastCall"] = new JsonArray([.. tab.Inbox.Select(message => message.DeepClone())]);
            tab.Inbox.Clear();
        }
        return result;
    }

    /// <summary>a2ui_read: the tab's surfaces with their data models, and the messages the agent has not seen.</summary>
    internal JsonObject Read(string workspaceId, string tabKey)
    {
        lock (gate)
        {
            if (!tabs.TryGetValue((workspaceId, tabKey), out var tab)) return new JsonObject { ["surfaces"] = new JsonArray() };
            var result = tab.Session.Snapshot();
            result["unseen"] = new JsonArray([.. tab.Inbox.Select(message => (JsonNode)message.DeepClone())]);
            return result;
        }
    }

    /// <summary>Messages a client's renderer produced. Actions go to a waiting call or into the agent's prompt.</summary>
    internal A2uiSendResult Receive(string workspaceId, string tabKey, JsonElement messages)
    {
        if (messages.ValueKind != JsonValueKind.Array || messages.GetRawText().Length > A2uiProtocol.MaxPayloadBytes) return new A2uiSendResult(false);
        var prompts = new List<string>();
        var delivered = false;
        lock (gate)
        {
            if (!tabs.TryGetValue((workspaceId, tabKey), out var tab)) return new A2uiSendResult(false);
            foreach (var message in JsonNode.Parse(messages.GetRawText())!.AsArray().OfType<JsonObject>().Take(A2uiProtocol.MaxMessages))
            {
                if (message["version"]?.GetValueKind() != JsonValueKind.String || message["version"]!.GetValue<string>() != A2uiProtocol.Version) continue;
                if (message["action"] is JsonObject action)
                {
                    if (action["surfaceId"]?.GetValue<string>() is not { } surfaceId || tab.Session.Surface(surfaceId) is null) continue;
                    if (tab.Waiter is { } waiter && waiter.TrySetResult((JsonObject)message.DeepClone()))
                    {
                        tab.Waiter = null;
                        delivered = true;
                    }
                    else prompts.Add(PromptText(action));
                    continue;
                }
                if (message.ContainsKey("error") || message.ContainsKey("callAgentFunction") || message.ContainsKey("rendererFunctionResponse"))
                {
                    tab.Inbox.Add((JsonObject)message.DeepClone());
                    if (tab.Inbox.Count > MaxInbox) tab.Inbox.RemoveAt(0);
                }
            }
        }
        if (prompts.Count == 0) return new A2uiSendResult(delivered);
        var text = string.Join(" ", prompts);
        if (isTerminal(workspaceId, tabKey) && typeInto is { } type)
        {
            type(new TerminalRef(workspaceId, tabKey), text);
            return new A2uiSendResult(true);
        }
        return new A2uiSendResult(delivered) { Prompt = text };
    }

    /// <summary>One line, so typing it into a terminal never presses Enter.</summary>
    internal static string PromptText(JsonObject action)
    {
        var name = action["name"]?.GetValue<string>() ?? "";
        var json = action.ToJsonString();
        var text = $"[A2UI action \"{name}\" on surface {action["surfaceId"]?.GetValue<string>()}] {json}";
        text = new string([.. text.Select(character => char.IsControl(character) ? ' ' : character)]);
        return text.Length <= MaxPromptChars ? text : text[..MaxPromptChars] + "… (cut; call a2ui_read for the full data)";
    }

    internal A2uiAck Edit(string workspaceId, string tabKey, string surfaceId, string path, JsonElement? value)
    {
        lock (gate)
        {
            if (!tabs.TryGetValue((workspaceId, tabKey), out var tab)) return new A2uiAck(false);
            try { return new A2uiAck(tab.Session.Write(surfaceId, path, value is { } element ? JsonNode.Parse(element.GetRawText()) : null)); }
            catch (A2uiException) { return new A2uiAck(false); }
        }
    }

    /// <summary>The user closed a surface: it goes, and the agent hears of it on its next call.</summary>
    internal A2uiAck Close(string workspaceId, string tabKey, string surfaceId)
    {
        A2uiChanged changed;
        lock (gate)
        {
            if (!tabs.TryGetValue((workspaceId, tabKey), out var tab) || tab.Session.Surface(surfaceId) is null) return new A2uiAck(false);
            var delete = new JsonObject { ["version"] = A2uiProtocol.Version, ["deleteSurface"] = new JsonObject { ["surfaceId"] = surfaceId } };
            tab.Session.Process([delete]);
            tab.Seq++;
            tab.Batch = [delete];
            tab.Inbox.Add(new JsonObject { ["version"] = A2uiProtocol.Version, ["surfaceClosed"] = new JsonObject { ["surfaceId"] = surfaceId, ["by"] = "user" } });
            if (tab.Session.Surfaces.Count == 0) tab.Waiter?.TrySetCanceled(CancellationToken.None);
            changed = Payload(workspaceId);
            Save();
        }
        publish?.Invoke(changed);
        return new A2uiAck(true);
    }

    internal string? Cwd(string workspaceId, string tabKey)
    {
        lock (gate) return tabs.GetValueOrDefault((workspaceId, tabKey))?.Cwd;
    }

    internal A2uiChanged ForWorkspace(string workspaceId)
    {
        lock (gate) return Payload(workspaceId);
    }

    private A2uiChanged Payload(string workspaceId) => new(workspaceId, tabs.Where(entry => entry.Key.Workspace == workspaceId && entry.Value.Session.Surfaces.Count > 0)
        .ToDictionary(entry => entry.Key.Tab, entry => new A2uiTab(entry.Value.Title, entry.Value.Seq, Element(entry.Value.Session.Snapshot()))
        {
            Batch = entry.Value.Batch is { } batch ? Element(batch) : null
        }));

    private static JsonElement Element(JsonNode node)
    {
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }

    /// <summary>A closed tab's surfaces go with it.</summary>
    internal void TabClosed(string workspaceId, string tabKey)
    {
        A2uiChanged changed;
        lock (gate)
        {
            if (!tabs.Remove((workspaceId, tabKey), out var tab)) return;
            tab.Waiter?.TrySetCanceled(CancellationToken.None);
            changed = Payload(workspaceId);
            Save();
        }
        publish?.Invoke(changed);
    }

    internal void Forget(string workspaceId)
    {
        lock (gate)
        {
            foreach (var key in tabs.Keys.Where(key => key.Workspace == workspaceId).ToArray())
            {
                tabs[key].Waiter?.TrySetCanceled(CancellationToken.None);
                tabs.Remove(key);
            }
            Save();
        }
    }

    private void Save()
    {
        var value = new Dictionary<string, Dictionary<string, A2uiStoredTab>>();
        foreach (var ((workspaceId, tabKey), tab) in tabs)
        {
            if (tab.Session.Surfaces.Count == 0) continue;
            if (!value.TryGetValue(workspaceId, out var stored)) value[workspaceId] = stored = [];
            stored[tabKey] = new A2uiStoredTab(tab.Title, Element(tab.Session.Snapshot())) { Cwd = tab.Cwd };
        }
        persisted.Write(value);
    }
}