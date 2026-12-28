using System.Text.Json;
using System.Text.Json.Nodes;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;

using Tereditor.Checks.E2E;
using Tereditor.Plugins.Acp.Host;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;
using Tereditor.Plugins.ClaudeCode.Host.Chat;
using Tereditor.Plugins.Pi.Host;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

internal static partial class ClaudeChatUiChecks
{
    // Where each agent says an edit's change starts, so the file can open there.
    internal static void ToolFileLines()
    {
        static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();
        foreach (var key in new[] { "tool_use_result", "toolUseResult" })
        {
            var claude = new ChatFolder();
            claude.Apply(Json("""{"type":"assistant","uuid":"a","message":{"id":"m","content":[{"type":"tool_use","id":"e","name":"Edit","input":{"file_path":"/w/a.cs","old_string":"a","new_string":"b"}}]},"parent_tool_use_id":null}"""));
            var result = JsonNode.Parse("""{"type":"user","uuid":"r","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"e","content":"ok"}]},"parent_tool_use_id":null}""")!;
            result[key] = JsonNode.Parse("""{"structuredPatch":[{"oldStart":38,"newStart":40,"lines":[" x"," y","-a","+b"," z"]}]}""");
            claude.Apply(Json(result.ToJsonString()));
            var edit = claude.Drain().Items.OfType<ChatToolItem>().Last();
            Require(edit is { State: ChatToolState.Done, FileLine: 42 }, $"Claude's {key} gives the first changed line past the hunk's context, got {edit.FileLine}.");
        }

        var pi = new PiFolder();
        pi.Apply(Json("""{"type":"tool_execution_start","toolCallId":"p","toolName":"edit","args":{"path":"a.cs"}}"""));
        pi.Apply(Json("""{"type":"tool_execution_end","toolCallId":"p","toolName":"edit","result":{"content":[],"details":{"firstChangedLine":9}},"isError":false}"""));
        Require(pi.Items.OfType<ChatToolItem>().Single().FileLine == 9, "Pi's edit result gives the first changed line.");

        var acp = new AcpFolder();
        static JsonObject Update(string text) => JsonNode.Parse(text)!.AsObject();
        acp.Apply(Update("""{"sessionUpdate":"tool_call","toolCallId":"c","title":"Edit a.cs","kind":"edit","locations":[{"path":"/w/a.cs","line":7}]}"""));
        acp.Apply(Update("""{"sessionUpdate":"tool_call_update","toolCallId":"c","status":"completed"}"""));
        var call = acp.Items.OfType<ChatToolItem>().Single();
        Require(call is { FileLine: 7 } && ToolCards.FileOf(call) == ("/w/a.cs", 7), "An ACP call's location names its file and line, and a later update keeps them.");

        Require(ToolCards.FileOf(Tool("Read", new { file_path = "/w/a.cs", offset = 30 })) == ("/w/a.cs", 30), "A read opens where it started.");
        Require(ToolCards.FileOf(Tool("read", new { path = "Make file" })) == ("Make file", 0), "Pi's lower-case read names its path as written.");
        Require(ToolCards.FileOf(Tool("Bash", new { command = "cat a.cs" })) is null && ToolCards.FileOf(Tool("Grep", new { pattern = "x", path = "src" })) is null, "Other tools name no file.");
    }

    // A file tool row's name opens the file with one click, folded or open, in a group of steps too; the rest of the header still folds.
    internal static void ToolFileNames()
    {
        const string Root = "/work/project";
        var deep = "src/" + string.Join("/", Enumerable.Repeat("a-rather-long-folder-name", 8)) + "/Deep.cs";
        string[] files = ["src/B.cs", "src/C.cs", "src/D.cs", "src/My File", deep];
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Running) { Cwd = Root }, RootFiles = new() { [Root] = files, [Workspace] = [] } };
        ChatToolItem Call(string id, long seq, string name, object input, ChatToolState state = ChatToolState.Done) =>
            new(id, seq, name, JsonSerializer.SerializeToElement(input), state);
        chat.Snapshot.Add(Item(Call("edit", 1, "Edit", new { file_path = Root + "/src/B.cs", old_string = "a", new_string = "b" }) with { FilePath = Root + "/src/B.cs", FileLine = 42 }));
        chat.Snapshot.Add(Item(Call("gone", 2, "Edit", new { file_path = Root + "/src/Gone.cs", old_string = "a", new_string = "b" }) with { FilePath = Root + "/src/Gone.cs" }));
        chat.Snapshot.Add(Item(Call("deep", 3, "Write", new { file_path = Root + "/" + deep, content = "x" }) with { FilePath = Root + "/" + deep }));
        chat.Snapshot.Add(Item(Call("pi", 4, "edit", new { path = "src/My File" }) with { Summary = "src/My File" }));
        chat.Snapshot.Add(Item(Call("r1", 5, "Read", new { file_path = Root + "/src/C.cs", offset = 12 }) with { Summary = Root + "/src/C.cs" }));
        chat.Snapshot.Add(Item(Call("r2", 6, "Read", new { file_path = Root + "/src/D.cs" }) with { Summary = Root + "/src/D.cs" }));
        chat.Snapshot.Add(Item(Call("new", 7, "Write", new { file_path = Root + "/src/New.cs", content = "x" }, ChatToolState.Running) with { FilePath = Root + "/src/New.cs" }));
        var opened = new List<(string Root, string Path, int Line)>();
        var view = new ChatView(new ChatEnvironment(chat, TestAgent)
        {
            OpenFileIn = (root, path, line, _) => { opened.Add((root, path, line)); return Task.CompletedTask; },
        }, Workspace, Chat);
        var window = new Window { Width = 620, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var list = view.List;
            var transcript = view.Transcript;
            var origin = list.TranslatePoint(new Point(0, 0), window)!.Value;
            // The first point of a row, top down, where the pointer is over a target of this kind.
            Point? Find(string id, ChatHitKind kind)
            {
                var height = list.VisibleRows().First(row => row.Row.Id == id).Height;
                for (double y = 2; y < height; y += 3)
                    for (double x = 4; x < list.Bounds.Width; x += 4)
                    {
                        var at = new Point(origin.X + x, origin.Y + list.RowTop(id) + y);
                        window.MouseMove(at);
                        if (list.HoveredHit is { } over && over.Kind == kind && over.RowId == id) return at;
                    }
                return null;
            }
            void Click(Point at) { window.MouseDown(at, MouseButton.Left); window.MouseUp(at, MouseButton.Left); Frame(window); }
            Point Named(string id)
            {
                E2eWorkspace.Until(() => { Frame(window); return Find(id, ChatHitKind.OpenFile) is not null; });
                return Find(id, ChatHitKind.OpenFile)!.Value;
            }
            void Opens(string id, string path, int line)
            {
                var at = Named(id);
                var count = opened.Count;
                var open = transcript.IsExpanded(transcript.Item(id)!);
                window.MouseMove(at);
                Require(list.SurfaceCursor is { } && !list.IsTextCursor, $"{id}: the file name shows the hand.");
                Click(at);
                E2eWorkspace.Until(() => { Frame(window); return opened.Count > count; });
                Require(opened[^1] == (Root, path, line), $"{id}: expected {path}:{line}, got {opened[^1]}.");
                Require(transcript.IsExpanded(transcript.Item(id)!) == open, $"{id}: opening the file does not fold or unfold the row.");
            }

            Opens("edit", "src/B.cs", 42);
            var header = Find("edit", ChatHitKind.Toggle)!.Value;
            Click(header);
            Require(transcript.IsExpanded(transcript.Item("edit")!), "A click elsewhere on the header still unfolds the row.");
            Opens("edit", "src/B.cs", 42);
            Require(Find("edit", ChatHitKind.OpenDiff) is not null, "The open card keeps Open diff.");
            Click(header);
            Require(!transcript.IsExpanded(transcript.Item("edit")!), "And folds it again.");

            Opens("deep", deep, 0);
            Opens("pi", "src/My File", 0);
            Require(Find("gone", ChatHitKind.OpenFile) is null, "A file the chat's folders lack stays plain text.");

            // A long path keeps the file name in view, in the header and in Open diff.
            transcript.Toggle("deep");
            Frame(window);
            using (var layout = ChatRowLayout.Build(transcript.Row("deep")!, list.Bounds.Width, true))
            {
                var diff = layout.Parts().Select(part => part.Text).Single(text => text.StartsWith("Open diff: ", StringComparison.Ordinal));
                Require(diff.StartsWith("Open diff: \u2026/", StringComparison.Ordinal) && diff.EndsWith("/Deep.cs", StringComparison.Ordinal), $"A long path loses its leading folders, not its name: {diff}");
            }

            // Grouped reads: folded they are only counted; open, each step's path opens its file.
            var group = transcript.Rows.Single(row => row.Item.Id.StartsWith("act:", StringComparison.Ordinal)).Id;
            transcript.Toggle(group);
            Frame(window);
            var step = Named(group);
            var before = opened.Count;
            Click(step);
            E2eWorkspace.Until(() => { Frame(window); return opened.Count > before; });
            Require(opened[^1] == (Root, "src/C.cs", 12), $"A grouped read opens its file where it started, got {opened[^1]}.");

            // A file the call creates becomes a link once the call is done.
            Require(Find("new", ChatHitKind.OpenFile) is null, "A file not written yet is not a link.");
            chat.RootFiles = new() { [Root] = [.. files, "src/New.cs"], [Workspace] = [] };
            chat.Push(Item(Call("new", 7, "Write", new { file_path = Root + "/src/New.cs", content = "x" }) with { FilePath = Root + "/src/New.cs" }));
            Opens("new", "src/New.cs", 0);

            // A subagent's own rows open their files from its thread dialog too.
            chat.Push(Item(Call("task", 8, "Agent", new { description = "Look", prompt = "Look" })));
            chat.Push(Item(Call("child", 9, "Edit", new { file_path = Root + "/src/C.cs", old_string = "a", new_string = "b" }) with { FilePath = Root + "/src/C.cs", ParentId = "task", FileLine = 3 }));
            Frame(window);
            view.ShowThread("task");
            var thread = view.ThreadList!;
            var dialog = (Window)TopLevel.GetTopLevel(thread)!;
            try
            {
                Point? name = null;
                E2eWorkspace.Until(() =>
                {
                    Frame(dialog);
                    var corner = thread.TranslatePoint(new Point(0, 0), dialog)!.Value;
                    for (double y = 2; y < 40 && name is null; y += 3)
                        for (double x = 4; x < thread.Bounds.Width && name is null; x += 4)
                        {
                            dialog.MouseMove(new Point(corner.X + x, corner.Y + thread.RowTop("child") + y));
                            if (thread.HoveredHit is { Kind: ChatHitKind.OpenFile }) name = new Point(corner.X + x, corner.Y + thread.RowTop("child") + y);
                        }
                    return name is not null;
                });
                var count = opened.Count;
                dialog.MouseDown(name!.Value, MouseButton.Left); dialog.MouseUp(name.Value, MouseButton.Left);
                E2eWorkspace.Until(() => { Frame(dialog); return opened.Count > count; });
                Require(opened[^1] == (Root, "src/C.cs", 3), $"A thread row opens its file, got {opened[^1]}.");
            }
            finally { dialog.Close(); }
        }
        finally { window.Close(); }
    }
}