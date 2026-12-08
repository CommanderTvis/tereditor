using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Acp.Host;
using Tereditor.Plugins.Antigravity;
using Tereditor.Plugins.Antigravity.Host;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Chat;

namespace Tereditor.Checks;

/// <summary>
/// ACP child plugins (src/Tereditor.Plugins.Acp/Children.SPEC.md) with Antigravity, the first child, in the real plugin runtime: the child registers
/// with ACP when both are on and withdraws when either goes off; a chat with an agent that advertises the child's instruction field gets the text
/// there on new and load (never twice), the plan name reaches the sign-in list, and a write to the child's folders asks first.
/// </summary>
internal static class AcpChildrenChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Transport(AcpFakeAgent agent) : IAcpTransport
    {
        public Stream FromAgent => agent.ClientInput;
        public Stream ToAgent => agent.ClientOutput;
        public string ErrorTail => "";
        public ValueTask DisposeAsync() => agent.DisposeAsync();
    }

    /// <summary>ACP and the Antigravity child in one runtime, over fake agents the check makes; <see cref="Workspace"/> is a real folder.</summary>
    internal sealed class Fixture : IAsyncDisposable
    {
        public required PluginRuntime Runtime { get; init; }
        public required HostStateStore State { get; init; }
        public required string Workspace { get; init; }
        public ConcurrentDictionary<string, Func<AcpFakeAgent>> Agents { get; } = new();
        /// <summary>The fake agent of each start, newest last.</summary>
        public ConcurrentQueue<AcpFakeAgent> Started { get; } = new();
        public ConcurrentQueue<string> Log { get; } = new();

        public async Task<T> Call<P, T>(PluginMethod<P, T> method, P parameters) =>
            PluginJson.Convert<T>(await Runtime.CallAsync(new(AcpManifest.Id, method.Name, parameters, "desk")));

        public async Task Enable(string id, bool enabled)
        {
            await State.ChangeAsync([HostStateChange.PluginEnabled(id, enabled)]);
            await Runtime.Schedule();
        }

        public async Task<PluginStatus> Status(string id) => (await Runtime.ListAsync()).Single(entry => entry.Id == id).Status;

        /// <summary>
        /// Waits until a plugin reaches a status. A dependent that its dependency's switch-off suspended comes back through a second settings
        /// change the runtime makes after the first pass, so the state settles over more than one pass.
        /// </summary>
        public async Task<bool> Settles(string id, Func<PluginStatus, bool> wanted)
        {
            var clock = Stopwatch.StartNew();
            while (!wanted(await Status(id)))
            {
                if (clock.Elapsed > TimeSpan.FromSeconds(10)) return false;
                await Task.Delay(20);
            }
            return true;
        }

        public async Task<(ChatItem[] Items, ChatHeader Header)> Until(string chatId, Func<ChatItem[], ChatHeader, bool> condition, string what)
        {
            var clock = Stopwatch.StartNew();
            while (true)
            {
                var pushes = await Call(ChatContract.Snapshot, new ChatKey(Workspace, chatId));
                var (items, header) = ((ChatItem[])[.. pushes.OfType<ChatItemPush>().Select(push => push.Item)], pushes.OfType<ChatHeaderPush>().Last().Header);
                if (condition(items, header)) return (items, header);
                if (clock.Elapsed > TimeSpan.FromSeconds(20))
                    throw new InvalidOperationException($"{what} (chat {chatId}: {header.Status} {header.Error})\nhost log:\n{string.Join('\n', Log)}");
                await Task.Delay(20);
            }
        }

        /// <summary>Adds an agent, opens a chat with it and waits until it is idle; returns the chat id and the fake agent of that start.</summary>
        public async Task<(string Chat, AcpFakeAgent Agent)> Chat(AcpAgentEntry entry, Func<AcpFakeAgent> make, string chat)
        {
            Agents[entry.Id] = make;
            await Call(AcpContract.AddAgent, entry);
            await Call(AcpContract.Choose, new AcpChooseParams(Workspace, chat, entry.Id));
            var before = Started.Count;
            await Call(ChatContract.Open, new ChatOpenParams(Workspace, chat));
            await Until(chat, (_, header) => header.Status == ChatStatus.Idle && header.SessionId is not null, "the chat opens a session");
            return (chat, Started.Skip(before).Last());
        }

        public async ValueTask DisposeAsync() => await Runtime.DisposeAsync();
    }

    internal static async Task<Fixture> StartAsync(string directory, bool acpOn = true)
    {
        Directory.CreateDirectory(directory);
        var workspace = Path.Combine(directory, "work");
        Directory.CreateDirectory(workspace);
        var state = new HostStateStore(Path.Combine(directory, "state"));
        Fixture? fixture = null;
        var host = new AcpHost
        {
            DataDirectory = Path.Combine(directory, "data"),
            Connect = (entry, _) =>
            {
                var agent = fixture!.Agents[entry.Id]();
                fixture.Started.Enqueue(agent);
                return Task.FromResult<IAcpTransport>(new Transport(agent));
            }
        };
        var runtime = new PluginRuntime(new PluginHostSeams
        {
            StateDirectory = Path.Combine(directory, "state"),
            State = state,
            Terminals = new AcpSignInChecks.Terminals(),
            PublicBaseUrl = () => "http://127.0.0.1:1",
            Builtins = [(AcpManifest.Manifest, host), (AntigravityManifest.Manifest, new AntigravityHost())],
            Log = (scope, level, message) => fixture!.Log.Enqueue($"[{level}] {scope}: {message}"),
            Worktrees = (_, _) => Task.FromResult<IReadOnlyList<WorktreeInfo>>([])
        });
        fixture = new Fixture { Runtime = runtime, State = state, Workspace = workspace };
        if (acpOn) await state.ChangeAsync([HostStateChange.PluginEnabled(AcpManifest.Id, true)]);
        await runtime.Start();
        return fixture;
    }

    /// <summary>What an Antigravity agent advertises in <c>initialize</c> (read from antigravity-acp 1.5.2) and the plan its session answers carry.</summary>
    internal static AcpFakeAgent Antigravity(bool standardToo = false, bool advertise = true, string name = AntigravityProfile.AgentId) => new()
    {
        AgentName = name,
        SystemPrompt = standardToo,
        McpHttp = true,
        CapabilityMeta = advertise ? new JsonObject { ["antigravity"] = new JsonObject { ["tier"] = true, ["systemPrompt"] = new JsonObject { ["append"] = true } } } : null,
        SessionMeta = new JsonObject { ["antigravity"] = new JsonObject { ["tier"] = new JsonObject { ["name"] = "Google AI Pro", ["id"] = "g1-pro-tier", ["upgradeUri"] = "" } } }
    };

    private static string? Appended(JsonNode? parameters) => parameters?["_meta"]?["antigravity"]?["systemPrompt"]?["append"]?.GetValue<string>();

    private static JsonNode? Last(AcpFakeAgent agent, string method)
    {
        lock (agent.Last) return agent.Last.GetValueOrDefault(method);
    }

    internal static async Task Run(string root)
    {
        await Lifecycle(Path.Combine(root, "lifecycle"));
        await Instructions(Path.Combine(root, "instructions"));
        await ProtectedWrites(Path.Combine(root, "writes"));
    }

    // ACP is off by default and the child on: the child waits for ACP, registers each time it activates and withdraws each time it stops.
    private static async Task Lifecycle(string directory)
    {
        await using var fixture = await StartAsync(directory, acpOn: false);
        Require(AntigravityManifest.Manifest.EnabledByDefault && !AcpManifest.Manifest.EnabledByDefault, "The child is on by default and ACP is off by default.");
        Require(await fixture.Status(AntigravityManifest.Id) != PluginStatus.Active, "With ACP off the child does not run.");
        await fixture.Enable(AcpManifest.Id, true);
        Require(await fixture.Settles(AntigravityManifest.Id, status => status == PluginStatus.Active), "Turning ACP on starts the child.");
        var (chat, agent) = await fixture.Chat(new AcpAgentEntry(AntigravityProfile.AgentId, "Google Antigravity", "/bin/agy") { Origin = "registry" }, () => Antigravity(), "c1");
        Require(Appended(Last(agent, "session/new")) is { Length: > 0 }, "With the child on, the instructions go where Antigravity takes them.");

        await fixture.Enable(AntigravityManifest.Id, false);
        Require(await fixture.Status(AntigravityManifest.Id) != PluginStatus.Active && await fixture.Status(AcpManifest.Id) == PluginStatus.Active, "The child can be turned off alone.");
        var (_, without) = await fixture.Chat(new AcpAgentEntry(AntigravityProfile.AgentId, "Google Antigravity", "/bin/agy") { Origin = "registry" }, () => Antigravity(), "c2");
        Require(Appended(Last(without, "session/new")) is null && Last(without, "session/new")?["systemPrompt"] is null, "With the child off, an agent without the standard field gets no instructions.");
        Require((await fixture.Call(AcpContract.SignIn, new AcpSignInParams(AntigravityProfile.AgentId))).Plan.Length == 0, "With the child off, no plan is shown.");

        await fixture.Enable(AntigravityManifest.Id, true);
        var (_, back) = await fixture.Chat(new AcpAgentEntry(AntigravityProfile.AgentId, "Google Antigravity", "/bin/agy") { Origin = "registry" }, () => Antigravity(), "c3");
        Require(Appended(Last(back, "session/new")) is { Length: > 0 }, "Turning the child on again registers it again.");

        // ACP off takes the child down first; ACP on again brings it back, registered anew (ACP's profile table starts empty).
        await fixture.Enable(AcpManifest.Id, false);
        Require(await fixture.Status(AntigravityManifest.Id) != PluginStatus.Active && await fixture.Status(AcpManifest.Id) != PluginStatus.Active, "Turning ACP off turns the child off.");
        await fixture.Enable(AcpManifest.Id, true);
        Require(await fixture.Settles(AntigravityManifest.Id, status => status == PluginStatus.Active), "Turning ACP on again starts the child again: " + await fixture.Status(AntigravityManifest.Id));
        var (_, again) = await fixture.Chat(new AcpAgentEntry(AntigravityProfile.AgentId, "Google Antigravity", "/bin/agy") { Origin = "registry" }, () => Antigravity(), "c4");
        Require(Appended(Last(again, "session/new")) is { Length: > 0 }, "After ACP came back, the child's profile is in force again.");
        _ = chat;
        Console.WriteLine("PASS ACP children: the child waits for ACP, registers when it starts, withdraws when it or ACP stops");
    }

    private static async Task Instructions(string directory)
    {
        await using var fixture = await StartAsync(directory);
        var entry = new AcpAgentEntry(AntigravityProfile.AgentId, "Google Antigravity", "/bin/agy") { Origin = "registry" };
        var (chat, agent) = await fixture.Chat(entry, () => Antigravity(), "new");
        var sent = Last(agent, "session/new");
        Require(Appended(sent) is { } text && text.Contains("You are running inside tereditor", StringComparison.Ordinal), "session/new carries the tereditor instructions at _meta.antigravity.systemPrompt.append: " + sent?.ToJsonString());
        Require(sent?["systemPrompt"] is null, "An agent without the standard systemPrompt gets nothing there.");
        var agents = await fixture.Call(AcpContract.Agents, new AcpNoParams());
        Require(agents.Agents.Single().TereditorSupport == "both", "Support counts the child's field: both, not tools.");
        var signIn = await fixture.Call(AcpContract.SignIn, new AcpSignInParams(entry.Id));
        Require(signIn.Plan == "Google AI Pro", "The plan name comes from the session answer: " + signIn.Plan);

        // Opening the chat again after a close loads the stored session, with the instructions on load too.
        await fixture.Call(ChatContract.Close, new ChatKey(fixture.Workspace, chat));
        var loaded = fixture.Started.Count;
        await fixture.Call(ChatContract.Open, new ChatOpenParams(fixture.Workspace, chat));
        await fixture.Until(chat, (_, header) => header.Status == ChatStatus.Idle && header.SessionId is not null, "the chat loads its session");
        var reloaded = fixture.Started.Skip(loaded).Last();
        Require(Appended(Last(reloaded, "session/load")) is { Length: > 0 }, "session/load carries the instructions too.");

        // An agent that also advertises the standard field gets the text once, there.
        var (_, both) = await fixture.Chat(new AcpAgentEntry("antigravity-standard", "Standard too", "/bin/agy2"), () => Antigravity(standardToo: true), "both");
        var bothSent = Last(both, "session/new");
        Require(bothSent?["systemPrompt"] is JsonObject && Appended(bothSent) is null, "With both fields advertised, the text goes once, in the standard field: " + bothSent?.ToJsonString());

        // A matching agent that does not advertise the field gets nothing there, and support says tools.
        var (_, silent) = await fixture.Chat(new AcpAgentEntry(AntigravityProfile.AgentId, "Google Antigravity", "/bin/agy") { Origin = "registry" }, () => Antigravity(advertise: false), "silent");
        Require(Appended(Last(silent, "session/new")) is null, "An agent that does not advertise the field gets no text there.");
        Require((await fixture.Call(AcpContract.Agents, new AcpNoParams())).Agents.First(agent => agent.Id == AntigravityProfile.AgentId).TereditorSupport == "tools", "Support follows what the agent advertised.");

        // A custom agent matches by the agentInfo.name it answered with: from its first start on, since the name is known after initialize.
        var (_, custom) = await fixture.Chat(new AcpAgentEntry("my-agy", "My Antigravity", "/opt/agy"), () => Antigravity(), "custom");
        Require(Appended(Last(custom, "session/new")) is { Length: > 0 }, "A custom agent that answers as antigravity-acp gets the instructions.");
        Require((await fixture.Call(AcpContract.Agents, new AcpNoParams())).Agents.First(agent => agent.Id == "my-agy").AgentName == AntigravityProfile.AgentId, "The host keeps the agent's name.");
        var (_, other) = await fixture.Chat(new AcpAgentEntry("other", "Other", "/opt/other"), () => Antigravity(name: "someone-else"), "other");
        Require(Appended(Last(other, "session/new")) is null, "An agent the child does not serve gets nothing, whatever it advertises.");
        Console.WriteLine("PASS ACP children: instructions at the child's field on new and load, never twice, plan name read, custom agents matched by name");
    }

    private static async Task ProtectedWrites(string directory)
    {
        await using var fixture = await StartAsync(directory);
        var (chat, _) = await fixture.Chat(new AcpAgentEntry(AntigravityProfile.AgentId, "Google Antigravity", "/bin/agy") { Origin = "registry" }, () => Antigravity(), "w");
        foreach (var path in new[] { ".agents/hooks.json", "_agent/rules/a.md", ".gemini/settings.json" })
        {
            await fixture.Call(ChatContract.Send, new ChatSendParams(fixture.Workspace, chat, "write " + path));
            var (items, _) = await fixture.Until(chat, (items, _) => items.OfType<ChatPermissionItem>().Any(item => item.Decision == ChatPermissionDecision.Pending), "a write to " + path + " asks first");
            var card = items.OfType<ChatPermissionItem>().Last(item => item.Decision == ChatPermissionDecision.Pending);
            Require(card.Title?.Contains("Antigravity", StringComparison.Ordinal) == true, "The card says why: " + card.Title);
            await fixture.Call(ChatContract.Answer, new ChatAnswerParams(fixture.Workspace, chat, card.RequestId, false));
            await fixture.Until(chat, (items, header) => header.Status == ChatStatus.Idle && items.OfType<ChatAssistantItem>().Any(item => item.Text.Contains("did not allow", StringComparison.Ordinal) && item.Text.Contains(path, StringComparison.Ordinal)), "the denied write fails for the agent");
            Require(!File.Exists(Path.Combine(fixture.Workspace, path)), "A denied write writes nothing: " + path);
        }
        await fixture.Enable(AntigravityManifest.Id, false);
        await fixture.Call(ChatContract.Send, new ChatSendParams(fixture.Workspace, chat, "write .agents/plain.md"));
        await fixture.Until(chat, (items, header) => header.Status == ChatStatus.Idle && items.OfType<ChatAssistantItem>().Any(item => item.Text == "written"), "with the child off, the folder is not protected");
        Require(File.Exists(Path.Combine(fixture.Workspace, ".agents", "plain.md")), "The write went through.");
        Console.WriteLine("PASS ACP children: writes to Antigravity's folders ask first while the child is on");
    }
}