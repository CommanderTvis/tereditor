using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Chat.UI;

/// <summary>
/// Code mode rows: a script card's code as a highlighted block with its result read into parts (logs, the returned value, the
/// error with its stack folded, notes), and the quiet one-line row of a call that only waits for events. A block longer than
/// <see cref="ScriptLines"/> lines shows its head and opens in full on a click; the rest of the text is still copied whole. A part the
/// wire cut is fetched for both.
/// </summary>
internal sealed partial class ChatRowLayout
{
    internal const int ScriptLines = 200;
    private const int StackLines = 3;

    private void ScriptBody(ChatToolItem tool)
    {
        if (ToolCards.ScriptCode(tool) is { Length: > 0 } code) CodeBox(code, "js", Ui.Hover, "in");
        if (tool.Script is { } output) ScriptParts(output, "out");
    }

    private void ScriptParts(ChatScriptOutput output, string? which)
    {
        // A wait row holds several scripts' parts, so its argument names the script too.
        string Part(string name) => which is null && output.Eval is { } eval ? name + "#" + eval : name;
        if (output.Dispatched && !output.Settled) Block("Still running. Its result comes with a later wait.", Ui.Muted, 11, italic: true);
        if (output.Tools is { Count: > 0 } tools) Block((tools.Count == 1 ? "1 tool call: " : $"{tools.Count} tool calls: ") + string.Join(", ", tools), Ui.Muted, 11);
        if (output.Logs is { Length: > 0 } logs) { PartLabel("Logs"); CodeBox(logs, null, Ui.Elevated, which, output.LogsLines, Part(ChatContract.LogsPart)); }
        if (output.Value is { Length: > 0 } value) { PartLabel("Result"); CodeBox(value, output.ValueIsJson ? "json" : null, Ui.Hover, which, output.ValueLines, Part(ChatContract.ValuePart)); }
        if (output.Error is { Length: > 0 } error)
        {
            var stack = output.Stack is { Length: > 0 } trace ? trace.Split('\n') : [];
            var shown = stack.Length > StackLines ? string.Join("\n", stack[..StackLines]) + $"\n\u2026 {stack.Length - StackLines} more stack lines" : string.Join("\n", stack);
            Boxed(shown.Length > 0 ? error + "\n" + shown : error, Ui.Danger, Ui.DangerWash);
        }
        if (output.Notes is { Length: > 0 } notes) Block(Head(notes, 12, out _), Ui.Muted, 12);
        if (output.Settled && output.SettledIn is { } deliverer)
        {
            var link = Make("Finished later: show the wait that brought the result", Ui.Accent, 11, inner - 8, maxLines: 1);
            var box = Place(link, left, y + 2, selectable: false);
            hits.Add(new(box.Inflate(2), ChatHitKind.Jump, deliverer));
            y += link.Height + 6;
        }
    }

    private void PartLabel(string text) => Block(text, Ui.Hint, 11, maxLines: 1);

    // A monospace block on a fill with a copy button at its top-right corner; code in a known language is colored once its runs are ready.
    // With wireLines the text is only the start the host sent of a part that has so many lines, and part is the argument that fetches it.
    private void CodeBox(string text, string? language, IBrush background, string? which, int? wireLines = null, string? part = null)
    {
        var lines = wireLines ?? ToolCards.Lines(text);
        var shown = lines > ScriptLines ? Head(text, ScriptLines, out _) : text;
        if (shown.Length > ChatSyntax.Limit) shown = shown[..ChatSyntax.Limit];
        var cut = shown.Length < text.Length || wireLines is not null;
        if (wireLines is not null) which = part;
        var top = y;
        var layout = Make(shown.Length == 0 ? " " : shown, Ui.TextBrush, 12, inner - 16 - 24, mono: true, spans: language is null ? null : Colored(shown, language));
        fills.Add(new(new Rect(left, y, inner, layout.Height + 12), background, 4, null));
        Place(layout, left + 8, y + 6);
        var button = new Rect(left + inner - 26, top + 4, 20, 20);
        hits.Add(wireLines is null ? new(button, ChatHitKind.CopyCode, text) : new(button, ChatHitKind.CopyPart, part));
        copies.Add((button, wireLines is null ? text : part!));
        y += layout.Height + 12 + 2;
        if (cut && which is not null)
        {
            var more = Make(lines == 1 ? "Show all" : $"Show all {Units.Count(lines, "line")}", Ui.Accent, 11, 200, maxLines: 1);
            var box = Place(more, left + 4, y, selectable: false);
            hits.Add(new(box.Inflate(2), ChatHitKind.OpenText, which));
            y += more.Height + 4;
        }
        y += 2;
    }

    private static IReadOnlyList<ValueSpan<TextRunProperties>>? Colored(string text, string language)
    {
        if (ChatSyntax.Runs(text, language) is not { Count: > 0 } runs) return null;
        var colors = Ui.Theme.Syntax;
        return [.. runs.Where(run => run.Start + run.Length <= text.Length && colors.ContainsKey(run.Role))
            .Select(run => new ValueSpan<TextRunProperties>(run.Start, run.Length, new GenericTextRunProperties(Mono, 12, null, new SolidColorBrush(colors[run.Role]))))];
    }

    // A call that only waits for events: one muted line, folding open to the events when they say more than their labels.
    private void Wait(ChatToolItem tool, bool open)
    {
        var events = tool.Events ?? [];
        var waiting = tool.State is ChatToolState.Pending or ChatToolState.Running;
        var more = events.Any(item => item.Text is { Length: > 0 } || item.Output is not null);
        var head = Make(ToolCards.WaitLine(tool), Ui.Muted, 12, inner - 20, italic: waiting, maxLines: 1);
        var centre = LineCentre(head, y + 3);
        if (more) Chevron(centre, open);
        else if (waiting) fills.Add(new(new Rect(left + 1, centre - 2.5, 5, 5), Ui.Accent, 2.5, null));
        Place(head, left + 14, y + 3);
        if (more) hits.Add(new(new Rect(left, y, inner, 22), ChatHitKind.Toggle));
        y += 24;
        if (!open || !more) return;
        foreach (var item in events)
        {
            if (item.Label.Length > 0)
            {
                var label = Make(char.ToUpperInvariant(item.Label[0]) + item.Label[1..], Ui.Muted, 11, inner - 14, bold: true, maxLines: 1);
                var labelBox = Place(label, left + 14, y);
                if (item.CallId is { } call && labelBox.Right + 12 < left + inner - 40)
                {
                    var link = Make("Show script", Ui.Accent, 11, left + inner - labelBox.Right - 12, maxLines: 1);
                    hits.Add(new(Place(link, labelBox.Right + 12, y, selectable: false).Inflate(2), ChatHitKind.Jump, call));
                }
                y += label.Height + 2;
            }
            if (item.FromUser && item.Text is { Length: > 0 } message)
            {
                // The user's words sit in the prompt's colors, labeled, so they never read as the assistant's own text.
                var body = Make("You: " + message, Ui.TextBrush, 12, inner - 14 - 2 * 8);
                fills.Add(new(new Rect(left + 14, y, inner - 14, body.Height + 12), Ui.PromptFill, 6, new Pen(Ui.PromptBorder)));
                Place(body, left + 22, y + 6);
                y += body.Height + 14;
            }
            else if (item.Output is { } output) ScriptParts(output with { Settled = false }, null);
            else if (item.Text is { Length: > 0 } text) Block(Head(text, 12, out _), item.Kind == "note" ? Ui.Muted : Ui.TextBrush, 12, indent: 14);
        }
        y += 2;
    }
}