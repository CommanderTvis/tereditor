using System.Text.Json;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

internal static partial class ClaudeChatUiChecks
{
    /// <summary>
    /// A hover or focus outline never outlives the layout it was found in: it follows its target when the row folds or reflows,
    /// and is gone when the target is gone, the row is removed or another row is selected.
    /// </summary>
    internal static void StaleOutline()
    {
        var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) };
        chat.Snapshot.Add(Item(new ChatUserItem("u", 1, "a short prompt") { Uuid = "u-1" }));
        chat.Snapshot.Add(Item(new ChatUserItem("long", 2, string.Join(" ", Enumerable.Repeat("a long prompt that folds with Show more", 12)))));
        chat.Snapshot.Add(Item(new ChatToolItem("tool", 3, "Bash", JsonSerializer.SerializeToElement(new { command = "echo hello world" }), ChatToolState.Done) { Summary = "echo hello world" }));
        chat.Snapshot.Add(Item(new ChatAssistantItem("a", 4, "Some answer text.")));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var list = view.List;
            var origin = list.TranslatePoint(new Point(0, 0), window)!.Value;
            Point In(string id, double x, double y) => new(origin.X + x, origin.Y + list.RowTop(id) + y);
            double Height(string id) => list.VisibleRows().First(row => row.Row.Id == id).Height;

            // Hover Show more, then fold the row by key without moving the pointer: the hover box stays inside the row it belongs to.
            var found = false;
            for (double y = 10; y < Height("long") && !found; y += 4)
                for (double x = 20; x < 400 && !found; x += 10)
                {
                    window.MouseMove(In("long", x, y));
                    found = list.HoveredHit is { Kind: ChatHitKind.Toggle };
                }
            Frame(window);
            Require(found, "The long prompt's Show more is hovered.");
            var pointer = In("long", list.HoveredHit!.Value.Bounds.X + 2, list.HoveredHit.Value.Bounds.Y + 2);
            window.MouseDown(pointer, MouseButton.Left); window.MouseUp(pointer, MouseButton.Left); Frame(window); Frame(window);
            if (list.HoveredHit is { } after)
                Require(after.RowId == "long" && after.Bounds.Top >= 0 && after.Bounds.Bottom <= Height("long"), $"After the row reflowed the hover box lies inside its row: {after.Bounds} in a row {Height("long")} high.");
            window.MouseMove(new Point(pointer.X + 1, pointer.Y)); Frame(window);
            var settled = list.HoveredHit;
            window.MouseMove(pointer); Frame(window);
            Require(list.HoveredHit == settled || list.HoveredHit is null && settled is null, "The kept hover box is the one a fresh pointer move finds.");

            // A target that is gone drops its hover: scroll the pointer's row out by removing it.
            window.MouseMove(In("tool", 200, 10)); window.MouseMove(In("tool", 201, 10)); Frame(window);
            Require(list.HoveredHit is { RowId: "tool" }, "The tool header is hovered.");
            chat.Push(new ChatRemovePush(Workspace, Chat, "tool")); Frame(window); Frame(window);
            Require(list.HoveredHit is null, "Removing the hovered row clears its hover box.");

            // Keyboard focus: one ring, on the selected row only.
            var prompt = In("u", 200, 10);
            window.MouseMove(prompt); window.MouseMove(new Point(prompt.X + 1, prompt.Y)); Frame(window);
            window.MouseDown(prompt, MouseButton.Left); window.MouseUp(prompt, MouseButton.Left); Frame(window);
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null); Frame(window);
            Require(list.FocusedStop is not null, "Tab focuses a target of the selected prompt.");
            var other = In("a", 100, 10);
            window.MouseDown(other, MouseButton.Left); window.MouseUp(other, MouseButton.Left); Frame(window);
            Require(list.FocusedStop is null, "Selecting another row with the pointer drops the focus ring of the first.");
            window.MouseDown(prompt, MouseButton.Left); window.MouseUp(prompt, MouseButton.Left); Frame(window);
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null); Frame(window);
            Require(list.FocusedStop is not null, "Tab focuses a target again.");
            chat.Push(new ChatRemovePush(Workspace, Chat, "u")); Frame(window); Frame(window);
            Require(list.FocusedStop is null, "Removing the focused row drops its focus ring.");
        }
        catch (Exception error) { Console.WriteLine("FAILED " + error); throw; }
        finally { window.Close(); }
    }
}