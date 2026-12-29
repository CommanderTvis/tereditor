using Avalonia.Controls;

using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Acp.UI;
using Tereditor.Plugins.Antigravity;
using Tereditor.Plugins.Antigravity.Host;
using Tereditor.Plugins.Chat;

namespace Tereditor.Checks;

/// <summary>
/// Bypass permissions in an Antigravity chat: off unless the user picks it, a launch argument of the agent's own program, kept with the chat,
/// and turned on or off by starting the agent again on the same session.
/// </summary>
internal static partial class AcpChildrenChecks
{
    private const string Flag = "--dangerously-skip-permissions";

    private static async Task Bypass(string directory)
    {
        await using var fixture = await StartAsync(directory);
        var entry = new AcpAgentEntry(AntigravityProfile.AgentId, "Google Antigravity", "/bin/antigravity") { Args = ["acp", "--process-per-session"] };
        var wrapper = new AcpAgentEntry("wrapped", "Wrapped", "/bin/antigravity-acp.sh");

        string[] Launched() => [.. fixture.Launches.Last()];
        async Task<ChatHeader> Open(string chat, AcpAgentEntry agent, string? mode = null)
        {
            fixture.Agents[agent.Id] = () => Antigravity(modesOnLoad: true);
            await fixture.Call(AcpContract.AddAgent, agent);
            await fixture.Call(AcpContract.Choose, new AcpChooseParams(fixture.Workspace, chat, agent.Id));
            await fixture.Call(ChatContract.Open, new ChatOpenParams(fixture.Workspace, chat) { PermissionMode = mode });
            return (await fixture.Until(chat, (_, header) => header.Status == ChatStatus.Idle && header.SessionId is not null, "the chat opens a session")).Header;
        }
        async Task<ChatHeader> Mode(string chat, string mode) => await fixture.Call(ChatContract.SetPermissionMode, new ChatSetParams(fixture.Workspace, chat, mode));
        static string Keys(ChatHeader header) => string.Join(",", header.PermissionModes.Select(item => item.Key));

        var plain = await Open("off", entry);
        Require(!Launched().Contains(Flag) && plain.PermissionMode == "ask" && Keys(plain) == "ask,code", $"Off by default: no flag and no bypass mode ({Keys(plain)}).");
        var list = await fixture.Call(AcpContract.Agents, new AcpNoParams());
        Require(list.Bypass.SequenceEqual([entry.Id]), "The list names the agent whose chats can bypass.");

        // The entry's default for new chats.
        await fixture.Call(AcpContract.AddAgent, entry with { DefaultMode = AcpPermissions.Bypass });
        var on = await Open("on", entry with { DefaultMode = AcpPermissions.Bypass });
        Require(Launched().SequenceEqual(["acp", "--process-per-session", Flag]), "The flag follows the entry's own arguments: " + string.Join(" ", Launched()));
        Require(on.PermissionMode == AcpPermissions.Bypass && Keys(on) == "ask,code," + AcpPermissions.Bypass
            && on.PermissionModes[^1] is { Label: "Bypass permissions", Dangerous: true }, "The chat shows it as its mode, marked dangerous: " + Keys(on));
        var agent = fixture.Started.Last();
        Require(!agent.Methods.Contains("session/set_mode"), "The agent is never asked for a mode it does not have.");
        list = await fixture.Call(AcpContract.Agents, new AcpNoParams());
        Require(list.Agents.Single(item => item.Id == entry.Id).KnownModes.Select(item => item.Id).SequenceEqual(["ask", "code"]), "The added mode is not remembered as one of the agent's.");

        var session = on.SessionId;
        var starts = fixture.Launches.Count;
        var code = await Mode("on", "code");
        await fixture.Until("on", (_, header) => header is { Status: ChatStatus.Idle, PermissionMode: "code" }, "leaving bypass picks the mode");
        Require(fixture.Launches.Count == starts + 1 && !Launched().Contains(Flag) && code.SessionId == session && fixture.Started.Last().Methods.Contains("session/load"),
            "Leaving bypass starts the agent again without the flag on the same session: " + string.Join(" ", Launched()));
        Require(Keys(code) == "ask,code," + AcpPermissions.Bypass, "A chat that bypassed can go back to it.");
        await Mode("on", "ask");
        Require(fixture.Launches.Count == starts + 1, "A change between the agent's own modes starts nothing.");
        var back = await Mode("on", AcpPermissions.Bypass);
        Require(fixture.Launches.Count == starts + 2 && Launched().Contains(Flag) && back.PermissionMode == AcpPermissions.Bypass && back.SessionId == session, "Picking bypass again starts the agent with the flag.");

        // A running turn is not ended by a mode change.
        await Mode("on", "ask");
        await fixture.Call(ChatContract.Send, new ChatSendParams(fixture.Workspace, "on", "ask"));
        await fixture.Until("on", (_, header) => header.Status == ChatStatus.AwaitingPermission, "without the flag the agent asks");
        starts = fixture.Launches.Count;
        string? refused = null;
        try { await Mode("on", AcpPermissions.Bypass); }
        catch (Exception error) { refused = error.Message; }
        Require(refused?.Contains("stop it", StringComparison.Ordinal) == true && fixture.Launches.Count == starts, "Bypass does not change under a running turn: " + refused);
        await fixture.Call(ChatContract.Interrupt, new ChatKey(fixture.Workspace, "on"));
        await fixture.Until("on", (_, header) => header.Status == ChatStatus.Idle, "the turn stops");
        await Mode("on", AcpPermissions.Bypass);

        // The start button's one-run pick wins over the default, both ways.
        var asked = await Open("asked", entry with { DefaultMode = AcpPermissions.Bypass }, "");
        Require(!Launched().Contains(Flag) && asked.PermissionMode == "ask", "Antigravity's default for one run leaves the flag out.");
        var picked = await Open("picked", entry, AcpPermissions.Bypass);
        Require(Launched().Contains(Flag) && picked.PermissionMode == AcpPermissions.Bypass, "Picked for one run, the flag goes in with no default set.");

        var bare = await Open("wrapper", wrapper with { DefaultMode = AcpPermissions.Bypass });
        Require(!Launched().Contains(Flag) && Keys(bare) == "ask,code", "A program that does not serve ACP as `acp` gets no flag and offers no bypass.");

        // The chat keeps the choice over a restart of the plugin; a chat that never picked it stays without it, whatever the default is now.
        await fixture.Call(AcpContract.AddAgent, entry with { DefaultMode = AcpPermissions.Bypass });
        await fixture.Enable(AcpManifest.Id, false);
        await fixture.Enable(AcpManifest.Id, true);
        Require(await fixture.Settles(AntigravityManifest.Id, status => status == Tereditor.Plugins.Api.PluginStatus.Active), "the child comes back");
        async Task<ChatHeader> Reopen(string chat)
        {
            await fixture.Call(ChatContract.Open, new ChatOpenParams(fixture.Workspace, chat));
            return (await fixture.Until(chat, (_, header) => header.Status == ChatStatus.Idle && header.SessionId is not null, "the chat comes back")).Header;
        }
        var kept = await Reopen("on");
        Require(Launched().Contains(Flag) && kept.PermissionMode == AcpPermissions.Bypass, "A bypass chat comes back as one.");
        var still = await Reopen("off");
        Require(!Launched().Contains(Flag) && Keys(still) == "ask,code", "A chat from before the default keeps asking.");

        // Settings: the choice shows even before the first chat listed a mode, only for an agent that can bypass.
        var fresh = new AcpAgentEntry("fresh", "Fresh", "/bin/antigravity") { Args = ["acp"] };
        Require(AcpSettingsView.DefaultModePicker(fresh, _ => { }) is null && AcpSettingsView.DefaultModePicker(fresh, _ => { }, bypass: true) is Panel picker
            && picker.Children.OfType<ComboBox>().Single().ItemsSource!.Cast<AcpKnownMode>().Select(item => item.Name).SequenceEqual(["Agent's default", "Bypass permissions (dangerous)"]),
            "Settings offers bypass as a mode for new chats.");
        Console.WriteLine("PASS ACP children: bypass permissions is off by default, a launch argument when picked, kept with the chat, and switched by a restart");
    }
}