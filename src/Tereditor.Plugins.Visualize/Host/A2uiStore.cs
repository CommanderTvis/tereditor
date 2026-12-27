using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.A2ui;
using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Visualize.Host;

/// <summary>
/// The A2UI surfaces of every agent tab, keyed by workspace and tab key. The host engine validates and stores what an
/// agent sends, answers its renderer function calls and keeps the data model the UI edits; clients render the
/// published snapshot and patch it with each batch. An action goes to a waiting <c>a2ui</c> call, else back to the
/// client that pressed the button, which sends it to the agent when it is idle at an empty prompt. Without such a
/// client it is typed into the agent's terminal unsent.
/// </summary>
internal sealed class A2uiStore
{
    static A2uiStore() => PluginJson.Register(VisualizeHostJson.Default);

    internal const string StateName = "surfaces";

    /// <summary>Messages the agent has not seen yet, per tab; older ones drop first.</summary>
    internal const int MaxInbox = 50;

    /// <summary>The longest action text typed into a prompt; a longer one is cut and points at a2ui_read.</summary>
    internal const int MaxPromptChars = 4000;

    internal const int MaxWaitSeconds = 600;

    /// <summary>
    /// What a Text shows beyond plain words, our extensions included. The system prompt (<see cref="VisualizeHost.Guidance"/>)
    /// and the tool description both carry this one text, so every agent hears the same thing: Pi, omp and some ACP agents get no
    /// instructions from us and see only the tool descriptions.
    /// </summary>
    internal const string TextFeatures =
        "A Text takes simple Markdown (# headings, - and 1. lists, **bold**, *italic*, `code`, [label](https://…) links) and our " +
        "extensions: Markdown tables (a header row, then a |---|---| row), fenced code blocks (``` or ~~~, shown monospaced) and " +
        "```mermaid blocks, drawn as diagrams (a broken one shows its source). Text shows no HTML and no images: use Image.";

    /// <summary>Where Image, Video and AudioPlayer may read from; the system prompt and the tool description both carry it.</summary>
    internal const string MediaRules =
        "Media takes an https URL or a local path inside the workspace or your working folder (at most 10 MB); web media " +
        "shows only after the user clicks it unless they chose otherwise.";

    internal const string ToolDescription =
        "Show an interactive A2UI 1.0 surface (forms, cards, lists, tabs, buttons, inputs, images) in the tereditor workbench, " +
        "in a pane beside this terminal or chat. Send `messages`: createSurface (surfaceId, catalogId " +
        "\"https://a2ui.org/specification/v1_0/catalogs/basic/catalog.json\", optional sendDataModel), updateComponents (a flat " +
        "list with ids and one \"root\"), updateDataModel (path, value), deleteSurface, callRendererFunction or agentFunctionResponse; " +
        "every message has \"version\": \"1.0\". Bind values with {\"@path\": \"/x\"}, call functions with {\"@call\": \"name\", \"args\": {}}. " +
        "Components: Text, Image, Icon, Video, AudioPlayer, Row, Column, List, Card, Tabs, Modal, Divider, Button, TextField, CheckBox, " +
        "ChoicePicker, Slider, DateTimeInput. Later calls patch the same surfaces in place. The result lists errors (VALIDATION_FAILED, " +
        "INTEGRITY_ERROR, …), renderer function responses and what the user did since your last call. Set `waitSeconds` (at most 600) to wait for the " +
        "user's next action (a Button event) and get it in the result. Without a waiting call, the user's button press is sent to you " +
        "as a prompt line starting with [A2UI action, once you are idle (it waits while you work or show a dialog, and goes into the " +
        "prompt unsent when the user has a draft there; where tereditor cannot see your prompt, it is typed in unsent). " + TextFeatures + " " +
        MediaRules + " Links open only after the user confirms. When the user selects text in a surface, you see it as your current " +
        "selection, as for a file. `a2ui_read` returns the surfaces with the values the user entered.";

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

    private sealed class Tab
    {
        public A2uiSession Session { get; } = new();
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
                    var tab = new Tab { Cwd = saved.Cwd, Seq = 1 };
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
            if (!tabs.TryGetValue(key, out var tab)) tabs[key] = tab = new Tab();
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

    private static IReadOnlyList<JsonNode?> Messages(IReadOnlyList<JsonObject> messages, out string? error)
    {
        error = null;
        var size = 0L;
        var copies = new List<JsonNode?>(messages.Count);
        foreach (var message in messages)
        {
            var copy = message.DeepClone();
            size += copy.ToJsonString().Length;
            if (size > A2uiProtocol.MaxPayloadBytes) { error = $"The payload is larger than {A2uiProtocol.MaxPayloadBytes} bytes."; return []; }
            copies.Add(copy);
        }
        return copies;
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

    /// <summary>Messages a client's renderer produced. Actions go to a waiting call, else back to a client that delivers them, else into the agent's prompt.</summary>
    internal A2uiSendResult Receive(string workspaceId, string tabKey, JsonElement messages, bool clientDelivers = false)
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
        if (!clientDelivers && isTerminal(workspaceId, tabKey) && typeInto is { } type)
        {
            type(new TerminalRef(workspaceId, tabKey), text);
            return new A2uiSendResult(true) { Typed = true };
        }
        return new A2uiSendResult(delivered) { Prompt = text };
    }

    /// <summary>
    /// One line, so typing it into a terminal never presses Enter. It starts with <c>[</c>, so no agent takes it for a slash or shell command.
    /// </summary>
    internal static string PromptText(JsonObject action)
    {
        var name = action["name"]?.GetValue<string>() ?? "";
        var json = action.ToJsonString();
        var text = $"[A2UI action \"{name}\" on surface {action["surfaceId"]?.GetValue<string>()}] {json}";
        text = new string([.. text.Select(character => char.IsControl(character) ? ' ' : character)]);
        return text.Length <= MaxPromptChars ? text : text[..MaxPromptChars] + "… (cut; call a2ui_read for the full data)";
    }

    internal Ack Edit(string workspaceId, string tabKey, string surfaceId, string path, JsonElement? value)
    {
        lock (gate)
        {
            if (!tabs.TryGetValue((workspaceId, tabKey), out var tab)) return new Ack(false);
            try { return new Ack(tab.Session.Write(surfaceId, path, value is { } element ? JsonNode.Parse(element.GetRawText()) : null)); }
            catch (A2uiException) { return new Ack(false); }
        }
    }

    /// <summary>The user closed a surface: it goes, and the agent hears of it on its next call.</summary>
    internal Ack Close(string workspaceId, string tabKey, string surfaceId)
    {
        A2uiChanged changed;
        lock (gate)
        {
            if (!tabs.TryGetValue((workspaceId, tabKey), out var tab) || tab.Session.Surface(surfaceId) is null) return new Ack(false);
            var delete = new JsonObject { ["version"] = A2uiProtocol.Version, ["deleteSurface"] = new JsonObject { ["surfaceId"] = surfaceId } };
            tab.Session.Process([delete]);
            tab.Seq++;
            tab.Batch = [(JsonNode)delete];
            tab.Inbox.Add(new JsonObject { ["version"] = A2uiProtocol.Version, ["surfaceClosed"] = new JsonObject { ["surfaceId"] = surfaceId, ["by"] = "user" } });
            if (tab.Session.Surfaces.Count == 0) tab.Waiter?.TrySetCanceled(CancellationToken.None);
            changed = Payload(workspaceId);
            Save();
        }
        publish?.Invoke(changed);
        return new Ack(true);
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
        .ToDictionary(entry => entry.Key.Tab, entry => new A2uiTab(entry.Value.Seq, Element(entry.Value.Session.Snapshot()))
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
            stored[tabKey] = new A2uiStoredTab(Element(tab.Session.Snapshot())) { Cwd = tab.Cwd };
        }
        persisted.Write(value);
    }
}