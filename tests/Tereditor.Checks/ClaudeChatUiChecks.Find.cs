using System.Text.Json;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

/// <summary>
/// Find in Chat: the count over the whole conversation (rows never laid out and folded blocks included, rendered text not Markdown
/// source), stepping with wrap, a match far above the viewport scrolled into view, a folded tool call opened by stepping into it,
/// highlights drawn and cleared on close, Escape closing the bar without interrupting a running turn, and the command acting only
/// while the chat has focus.
/// </summary>
internal static partial class ClaudeChatUiChecks
{
    internal static void FindInChat()
    {
        const string FindChat = "chat-find";
        const int Pairs = 400;
        var chat = new FakeChat();
        static ChatItemPush Push(ChatItem item) => new(Workspace, FindChat, item);
        // The first prompt holds the oldest match, far above the end the chat opens at.
        chat.Snapshot.Add(Push(new ChatUserItem("u0", 0, "Where is the needle kept?")));
        // A link's text reads once; its address is not text the user sees, so it is not a match.
        chat.Snapshot.Add(Push(new ChatAssistantItem("a0", 1, "See [the Needle](https://example.com/needle) and **needle** here.")));
        // A folded thinking block and a folded tool call: matches inside them count.
        chat.Snapshot.Add(Push(new ChatThinkingItem("k0", 2, "Maybe the needle is in the drawer.")));
        chat.Snapshot.Add(Push(new ChatToolItem("t0", 3, "Bash", JsonSerializer.SerializeToElement(new { command = "ls drawer" }), ChatToolState.Done) { Summary = "ls drawer", Output = "spoon\nneedle\nfork" }));
        // A long prompt folds under "Show more": its text is kept but cut off, so a match at its end is hidden until it opens.
        chat.Snapshot.Add(Push(new ChatUserItem("u1", 4, string.Join("\n\n", Enumerable.Range(1, 30).Select(line => $"Line {line} of a long prompt.")) + "\n\nThe needle is at the end.")));
        for (var index = 0; index < Pairs; index++)
        {
            chat.Snapshot.Add(Push(new ChatUserItem("q" + index, 10 + 2 * index, $"Question {index}: what about the haystack?")));
            chat.Snapshot.Add(Push(new ChatAssistantItem("r" + index, 11 + 2 * index, $"Answer {index}: the haystack has hay." + (index == Pairs - 1 ? " One last needle." : ""))));
        }
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, FindChat);
        var outside = new TextBox { Name = "OutsideBox" };
        var root = new DockPanel();
        DockPanel.SetDock(outside, Dock.Top);
        root.Children.Add(outside);
        root.Children.Add(view);
        var window = new Window { Width = 900, Height = 700, Content = root, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window); Frame(window);
            var list = view.List;
            Require(list.Stuck && list.Rows.Count >= Pairs * 2, "The chat opens at the newest message.");
            Require(view.FindBar is null, "A chat that is never searched makes no find bar.");

            // The command acts only where the focus is: in the chat it finds the chat, in a text box outside it finds nothing.
            outside.Focus(); Frame(window);
            Require(FindScopes.Focused(window) is null, "With the focus outside the chat, Find in Chat has nothing to open.");
            view.Input.Focus(); Frame(window);
            Require(ReferenceEquals(FindScopes.Focused(window), view), "With the focus in the composer, Find in Chat opens this chat's bar.");
            Require(KeymapBindings.IntelliJ(KeymapPlatform.Mac).Chords(KeymapActions.FindInChat, KeymapPlatform.Mac).Select(chord => chord.Text).SequenceEqual(["Mod+F"])
                && KeymapBindings.IntelliJ(KeymapPlatform.Other).Chords(KeymapActions.FindInChat, KeymapPlatform.Other).Select(chord => chord.Text).SequenceEqual(["Mod+F"]),
                "Find in Chat is Mod+F in the keymap: Command-F on macOS, Ctrl+F elsewhere.");

            view.OpenFind(); Frame(window);
            var bar = view.FindBar!;
            var find = view.Find!;
            var input = bar.GetLogicalDescendants().OfType<TextBox>().Single(box => box.Name == "FindInput");
            var count = bar.GetLogicalDescendants().OfType<TextBlock>().Single(text => text.Name == "FindCount");
            Require(bar.IsVisible && input.IsFocused, "The bar opens with its input focused.");
            Require(ReferenceEquals(FindScopes.Focused(window), view), "The bar's own input is inside the chat, so the command still finds it.");

            input.Text = "needle";
            E2eWorkspace.Until(() => !find.Busy && find.Matches.Count > 0, "the search finishes");
            Frame(window);
            // u0 1, a0 2 (link text and bold; not the address), k0 1, t0 1 (output), u1 1 (past its fold), the last answer 1.
            var expected = new[] { "u0", "a0", "a0", "k0", "t0", "u1", "r" + (Pairs - 1) };
            Require(find.Matches.Select(match => match.Id).SequenceEqual(expected),
                $"Every match in the conversation is found once, in order, folded blocks included and link addresses not: {string.Join(",", find.Matches.Select(match => match.Id))}.");
            // A new query starts from the viewport down: the chat is at its end, so the current match is the last answer's.
            Require(find.Current == expected.Length - 1 && count.Text == $"{expected.Length}/{expected.Length}", $"The count reads {expected.Length}/{expected.Length}, got {count.Text}.");
            Require(list.FoundMarksDrawn >= 1, $"The match in view is highlighted ({list.FoundMarksDrawn} marks).");
            Require(Mentioned(count) == $"{expected.Length} of {expected.Length}", $"Screen readers hear the count as \"n of m\", got '{Mentioned(count)}'.");

            // Next from the last wraps to the first, the oldest prompt, far above the viewport: it is scrolled into view.
            var stuckBefore = list.Stuck;
            PressKey(input, Key.Enter);
            Frame(window); Frame(window); Frame(window);
            Require(stuckBefore && !list.Stuck, "Stepping to a match above lets go of the end.");
            Require(find.Current == 0 && count.Text == $"1/{expected.Length}", $"Enter after the last match wraps to the first, got {count.Text}.");
            var shown = list.CurrentMatchInViewport();
            Require(shown is { } inView && inView.Top >= 0 && inView.Bottom <= list.Viewport.Height, $"The first match, far above, is scrolled into view (at {shown}, viewport {list.Viewport.Height}).");
            // In view now: the prompt's match and the reply's two; the folded thinking block, tool call and long prompt draw none.
            Require(list.FoundMarksDrawn == 3, $"Exactly the three matches the drawn rows show are highlighted, got {list.FoundMarksDrawn}.");

            // Shift+Enter from the first wraps back to the last.
            PressKey(input, Key.Enter, KeyModifiers.Shift);
            Frame(window); Frame(window);
            Require(find.Current == expected.Length - 1, $"Shift+Enter before the first match wraps to the last, got {find.Current}.");
            Require(list.CurrentMatchInViewport() is { } last && last.Top >= 0 && last.Bottom <= list.Viewport.Height, "The last match is scrolled back into view.");

            // Stepping into the folded thinking block and tool call opens each; the count does not change.
            Require(!view.Transcript.IsExpanded(view.Transcript.Item("k0")!) && !view.Transcript.IsExpanded(view.Transcript.Item("t0")!), "The thinking block and the tool call start folded.");
            PressKey(input, Key.Enter); Frame(window);
            for (var step = 0; step < 3; step++) { PressKey(input, Key.Enter); Frame(window); }
            Require(find.Current == 3 && find.Matches[3].Id == "k0", $"Three steps on is the thinking block's match, got {find.Current}.");
            Require(view.Transcript.IsExpanded(view.Transcript.Item("k0")!), "Stepping to a match in a folded thinking block opens it.");
            PressKey(input, Key.Enter);
            E2eWorkspace.Until(() => !find.Busy);
            Frame(window); Frame(window);
            Require(view.Transcript.IsExpanded(view.Transcript.Item("t0")!), "Stepping to a match in a folded tool call opens it.");
            E2eWorkspace.Until(() => !find.Busy);
            Frame(window);
            Require(find.Matches.Count == expected.Length && find.Current == 4 && count.Text == $"5/{expected.Length}", $"Opening a block keeps the count and the current match, got {count.Text}.");
            Require(list.CurrentMatchInViewport() is { } tool && tool.Top >= 0 && tool.Bottom <= list.Viewport.Height && list.FoundMarksDrawn >= 1, "The opened tool call's match is in view and highlighted.");

            // A streamed reply joins the count while the bar is open, and the current match stays.
            chat.Push(Push(new ChatAssistantItem("late", 10_000, "A needle arrives late.")));
            Frame(window);
            E2eWorkspace.Until(() => !find.Busy && find.Matches.Count == expected.Length + 1, "the new reply is searched");
            Require(find.Current == 4 && find.Matches[4].Id == "t0", "A new message does not move the current match.");

            // Mod+G steps as Enter does.
            var before = find.Current;
            PressKey(input, Key.G, KeyModifiers.Control); Frame(window);
            Require(find.Current == before + 1 && find.Matches[find.Current].Id == "u1", "Mod+G goes to the next match.");
            Frame(window); Frame(window);
            Require(view.Transcript.IsExpanded(view.Transcript.Item("u1")!), "Stepping to a match past a long prompt's fold opens the prompt.");
            Require(list.CurrentMatchInViewport() is { } prompt && prompt.Top >= 0 && prompt.Bottom <= list.Viewport.Height, "The match at the end of the opened prompt is in view.");

            // A new query whose run is cancelled by a refresh (a row streaming in) is still scrolled to once a run applies.
            list.JumpToLatest(); Frame(window); Frame(window);
            input.Text = "Question 3:";
            find.Refresh();
            E2eWorkspace.Until(() => !find.Busy && find.Matches.Count == 1, "the racing query settles");
            Frame(window); Frame(window);
            Require(find.Matches[find.Current].Id == "q3" && list.CurrentMatchInViewport() is { } raced && raced.Top >= 0 && raced.Bottom <= list.Viewport.Height,
                "A refresh that overtakes a new query's run does not lose the scroll to its match.");
            Require(find.LongestSlice < TimeSpan.FromMilliseconds(250), $"Find holds the UI thread at most 250 ms at once, took {find.LongestSlice.TotalMilliseconds:0} ms.");

            // A query that is found nowhere reads 0/0 and marks the input.
            input.Text = "absent-word";
            E2eWorkspace.Until(() => !find.Busy);
            Frame(window);
            Require(count.Text == "0/0" && bar.Missed && list.FoundMarksDrawn == 0, "A query with no match shows 0/0 and draws nothing.");
            input.Text = "haystack";
            E2eWorkspace.Until(() => !find.Busy && find.Matches.Count == Pairs * 2, "every haystack is found");
            Frame(window);
            Require(list.FoundMarksDrawn > 0, "The matches in view are highlighted.");

            // Escape closes the bar without interrupting a running turn, clears every highlight and gives the focus back.
            chat.Push(new ChatHeaderPush(Workspace, FindChat, chat.Header with { Status = ChatStatus.Running })); Frame(window);
            var interrupts = chat.Calls.Count(call => call == ChatContract.Interrupt.Name);
            PressKey(input, Key.Escape);
            Frame(window); Frame(window);
            Require(chat.Calls.Count(call => call == ChatContract.Interrupt.Name) == interrupts, "Escape in the find bar closes it and does not interrupt the turn.");
            Require(!bar.IsVisible && list.FoundMarksDrawn == 0 && find.Matches.Count == 0, $"Closing the bar clears the highlights ({list.FoundMarksDrawn} drawn).");
            Require(view.Input.IsFocused, "Closing the bar gives the focus back to the composer.");

            // Opened again, the bar holds the last query and searches it.
            view.OpenFind();
            E2eWorkspace.Until(() => !find.Busy && find.Matches.Count == Pairs * 2, "the reopened bar searches again");
            PressKey(input, Key.Escape); Frame(window);
        }
        finally { window.Close(); }
    }

    // A 20,000-row chat: the search reads rows in slices that hand the UI thread back, a second query reads no row again, and every
    // match in rows never laid out is counted.
    internal static void FindInLongChat()
    {
        const string LongChat = "chat-find-long";
        const int Rows = 20_000;
        var chat = new FakeChat();
        for (var index = 0; index < Rows; index++) chat.Snapshot.Add(new ChatItemPush(Workspace, LongChat, Sample(index)));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, LongChat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            view.Input.Focus();
            view.OpenFind(); Frame(window);
            var find = view.Find!;
            var input = view.FindBar!.GetLogicalDescendants().OfType<TextBox>().Single(box => box.Name == "FindInput");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            input.Text = "behaves";
            E2eWorkspace.Until(() => !find.Busy && find.Matches.Count > 0, "the long chat is searched");
            var first = clock.Elapsed;
            // Every fifth sample is a prompt that says "behaves".
            Require(find.Matches.Count == Rows / 5, $"Every prompt of the long chat is found, got {find.Matches.Count}.");
            Require(find.LongestSlice < TimeSpan.FromMilliseconds(250), $"The long search holds the UI thread at most 250 ms at once, took {find.LongestSlice.TotalMilliseconds:0} ms.");
            var read = find.RowsRead;
            clock.Restart();
            input.Text = "Thinking about it";
            E2eWorkspace.Until(() => !find.Busy && find.Matches.Count == Rows / 5, "the second query is answered");
            Require(find.RowsRead == read, $"A second query reads no row again ({find.RowsRead - read} read).");
            Console.WriteLine($"PASS find in a {Rows}-row chat: first query {first.TotalMilliseconds:0} ms, second {clock.Elapsed.TotalMilliseconds:0} ms, longest UI slice {find.LongestSlice.TotalMilliseconds:0} ms");
        }
        finally { window.Close(); }
    }

    private static string? Mentioned(Control control) => Avalonia.Automation.AutomationProperties.GetName(control);

    private static void PressKey(Control target, Key key, KeyModifiers modifiers = KeyModifiers.None) =>
        target.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers, Source = target });
}