using System.Reflection;
using System.Text.RegularExpressions;

using Tereditor.Plugins.Acp.Host;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Pi.Host;

namespace Tereditor.Checks;

// A chat command the shared chat view sends must have a handler in every chat host that serves it (a missing one shows the user
// "registered no handler"). The view's sources are scanned for the commands it requests; each host is registered over a stand-in context.
internal static partial class ChatCommandChecks
{
    // Sent by the view only when the host offers it (a header flag), or tolerated when it is missing.
    private static readonly string[] Optional = ["SetDraft", "RunShell", "StopShell", "DismissSide", "SetOption", "DebugLog", "DebugClear"];

    internal static async Task Run()
    {
        var repo = FindRepo();
        var sent = new SortedSet<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(repo, "src", "Tereditor.Plugins.Chat.UI"), "*.cs", SearchOption.AllDirectories))
            foreach (Match match in SentCommand().Matches(File.ReadAllText(file))) sent.Add(match.Groups[1].Value);
        var known = typeof(ChatContract).GetFields(BindingFlags.Public | BindingFlags.Static).Where(field => typeof(PluginMethodSpec).IsAssignableFrom(field.FieldType)).ToDictionary(field => field.Name, field => ((PluginMethodSpec)field.GetValue(null)!).Name);
        var commands = sent.Where(known.ContainsKey).Except(Optional).ToList();
        Require(commands.Contains("SetTitle") && commands.Contains("Send"), "The scan found no chat commands, so it checks nothing.");

        var acp = new AcpResumeChecks.Fixture(() => new AcpFakeAgent(), Path.Combine(Path.GetTempPath(), "tereditor-chat-commands-" + Environment.ProcessId));
        Missing("ACP", acp.Context.Handlers.Keys, commands, known);

        var pi = DispatchProxy.Create<IPluginHostContext, AcpResumeChecks.Context>();
        new PiChatHost((IPluginHostContext)(object)pi).Register();
        Missing("Pi", ((AcpResumeChecks.Context)(object)pi).Handlers.Keys, commands, known);
        await Rename(acp);
        Console.WriteLine("PASS chat commands: every command the view sends has a handler in ACP and Pi (" + string.Join(", ", commands) + ")");
    }

    // The rename the tab asks for reaches the open chat's header, is stored, and survives a reopen; the agent's own title does not undo it.
    private static async Task Rename(AcpResumeChecks.Fixture fixture)
    {
        await fixture.Open("chat-rename", null, "fake");
        await fixture.Ready("chat-rename", "The chat to rename becomes ready.");
        await fixture.Context.Call<Ack>("chatSetTitle", new ChatSetParams("ws", "chat-rename", "  Release notes  "));
        var header = (await fixture.Snapshot("chat-rename")).OfType<ChatHeaderPush>().Last().Header;
        Require(header.Title == "Release notes", "The open chat shows the trimmed name: " + header.Title);
        var records = (Dictionary<string, AcpChatRecord>)fixture.Context.State["chats"]!;
        Require(records.Values.Single(record => record.ChatId == "chat-rename").Title == "Release notes", "The name is stored with the chat.");
        await fixture.Context.Call<Ack>("chatClose", new ChatKey("ws", "chat-rename"));
        Require((await fixture.Open("chat-rename")).Title == "Release notes", "A reopened chat keeps its name.");
    }

    private static void Missing(string host, IEnumerable<string> registered, IEnumerable<string> commands, Dictionary<string, string> known)
    {
        var have = registered.ToHashSet();
        var missing = commands.Where(command => !have.Contains(known[command])).ToList();
        Require(missing.Count == 0, $"The {host} chat host registers no handler for {string.Join(", ", missing)}, which the chat view sends.");
    }

    [GeneratedRegex(@"RequestAsync\(\s*ChatContract\.(\w+)")]
    private static partial Regex SentCommand();

    private static string FindRepo()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Tereditor.slnx"))) return directory.FullName;
        throw new InvalidOperationException("The repository root was not found.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("chat-commands: " + message);
    }
}