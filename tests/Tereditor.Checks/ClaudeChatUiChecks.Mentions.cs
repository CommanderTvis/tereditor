using System.Text.Json;
using System.Text.Json.Nodes;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.ClaudeCode.UI.Chat;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Docking;
using Tereditor.UI.Plugins;
using Tereditor.UI.Terminal;

namespace Tereditor.Checks;

internal static partial class ClaudeChatUiChecks
{
    // The "@" menu in every chat kind that shares the view (Claude Code, ACP, Pi): the four path prefixes list the host's directory, a folder with
    // spaces can be entered level by level, the text that goes out is what the user chose, and the ACP composer renders with a list in both themes.
    internal static void MentionMenus()
    {
        var agents = new (string Name, ChatAgent Agent)[] { ("Claude Code", TestAgent), ("ACP", Tereditor.Plugins.Acp.UI.AcpChat.Agent), ("Pi", Tereditor.Plugins.Pi.UI.PiChat.Agent) };
        foreach (var (name, agent) in agents)
        {
            var chat = new FakeChat { Header = new ChatHeader(ChatStatus.Idle) };
            chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, chat.Header));
            chat.Directories["/srv/"] = [new("data", true), new("My Docs", true), new("a.txt", false)];
            chat.Directories["/srv/My Docs/"] = [new("note one.txt", false)];
            chat.Directories["~/"] = [new("Downloads", true)];
            chat.Directories["./"] = [new("src", true)];
            chat.Directories["../"] = [new("sibling", true), new("x.md", false)];
            var view = new ChatView(new ChatEnvironment(chat, agent), Workspace, Chat);
            var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
            window.Show();
            try
            {
                Frame(window); Frame(window);
                view.Input.Focus();
                void Type(string text) { view.Input.Text = ""; view.Input.Text = text; view.Input.CaretIndex = text.Length; }
                string[] Menu() => [.. view.Menu.Items.Cast<object>().Select(item => item.ToString()!)];
                foreach (var (typed, expected) in new (string, string[])[]
                {
                    ("@/srv/", ["@/srv/data/", "@/srv/My Docs/", "@/srv/a.txt"]),
                    ("@~/", ["@~/Downloads/"]),
                    ("@./", ["@./src/"]),
                    ("@../", ["@../sibling/", "@../x.md"])
                })
                {
                    Type(typed);
                    try { E2eWorkspace.Until(() => view.MenuOpen && Menu().SequenceEqual(expected)); }
                    catch (InvalidOperationException) { throw new InvalidOperationException(name + " lists " + typed + " as " + (view.MenuOpen ? string.Join("|", Menu()) : "nothing")); }
                    Require(true, name + ": " + typed);
                }
                // A folder with a space: choosing it keeps the quote open, so the next level lists inside it; a file closes the quote.
                Type("@/srv/M");
                E2eWorkspace.Until(() => view.MenuOpen && Menu().SequenceEqual(["@/srv/My Docs/"]));
                view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab });
                E2eWorkspace.Until(() => view.Input.Text == "@\"/srv/My Docs/" && view.MenuOpen && Menu().SequenceEqual(["@/srv/My Docs/note one.txt"]));
                view.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab });
                E2eWorkspace.Until(() => view.Input.Text == "@\"/srv/My Docs/note one.txt\" " && !view.MenuOpen);
                Require(chat.PathCalls.Contains("/srv/My Docs/"), name + ": the host listed the folder with a space by its plain name.");
                // What goes out is the text as typed; the host turns it into the agent's own form.
                view.Input.Text += "summarize";
                Await(view.Submit()); Frame(window);
                Require(chat.SendParams.Last().Text == "@\"/srv/My Docs/note one.txt\" summarize", name + ": the message carries the quoted mention (" + chat.SendParams.Last().Text + ").");
                // The token finder: an open quote spans spaces; a closed one does not.
                Require(ChatView.MentionToken("see @\"/a b/c", 12) is (4, "@\"/a b/c") && ChatView.MentionToken("see @\"/a b\" next", 16) is (12, "next") && ChatView.MentionToken("x @a/b", 6) is (2, "@a/b"), name + ": the mention token follows quotes.");

                if (name != "ACP") continue;
                // The ACP composer with a completion list, in both themes.
                var original = Ui.Theme;
                try
                {
                    foreach (var theme in new[] { "light", "dark" })
                    {
                        Ui.Apply(Tereditor.UI.Rendering.Themes.All.First(candidate => candidate.IsLight == (theme == "light")));
                        Type("@/srv/");
                        E2eWorkspace.Until(() => view.MenuOpen && view.Menu.ItemCount == 3);
                        Frame(window); Frame(window);
                        using var frame = window.CaptureRenderedFrame();
                        var path = CheckRoot.Artifact("chat-mentions", "acp-composer-" + theme + ".png");
                        frame?.Save(path, PngBitmapEncoderOptions.Default);
                        Console.WriteLine("RENDER " + path);
                        Require(view.Menu.GetVisualDescendants().OfType<ListBoxItem>().Count() == 3, "The ACP completion list shows its three rows in the " + theme + " theme.");
                    }
                }
                finally { Ui.Apply(original); }
            }
            finally { window.Close(); }
        }
    }
}