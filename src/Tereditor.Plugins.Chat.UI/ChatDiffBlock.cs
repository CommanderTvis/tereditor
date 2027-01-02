using System.Text;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Chat.UI;

/// <summary>One file's change in a permission card: its path where the card does not show it yet, a note, and the lines of each edit.</summary>
internal sealed record ChatDiffPart(string Path, string Note, IReadOnlyList<IReadOnlyList<(char Kind, string Text)>> Hunks);

/// <summary>The change a request would make, readable in the chat: removed and added lines in place, wrapped, each kind in its color.</summary>
internal sealed class ChatDiffBlock : StackPanel
{
    // Text layout of a whole rewritten file would stall the panel; the rest is one click away.
    private const int Shown = 400;

    public ChatDiffBlock(Task<IReadOnlyList<ChatDiffPart>> parts)
    {
        Name = "ChatPermDiffBlock";
        Spacing = 6;
        Children.Add(Ui.Text("Loading the diff…", Ui.Muted, 11));
        _ = FillAsync(parts);
    }

    internal static IReadOnlyList<(char Kind, string Text)> Lines(string? before, string after) => AgentLineDiff.Lines(before ?? "", after);

    private async Task FillAsync(Task<IReadOnlyList<ChatDiffPart>> parts)
    {
        var ready = await parts;
        Children.Clear();
        Fill(ready, Shown);
    }

    private void Fill(IReadOnlyList<ChatDiffPart> parts, int limit)
    {
        var left = limit;
        var hidden = 0;
        foreach (var part in parts)
        {
            if (part.Path.Length > 0) Children.Add(new PathText { Path = part.Path, Foreground = Ui.Muted });
            if (part.Note.Length > 0) Children.Add(Ui.Note(part.Note, Ui.Muted, 12));
            foreach (var hunk in part.Hunks)
            {
                var rows = new StackPanel();
                var shown = Math.Min(left, hunk.Count);
                left -= shown;
                hidden += hunk.Count - shown;
                for (var at = 0; at < shown;)
                {
                    var kind = hunk[at].Kind;
                    var text = new StringBuilder();
                    for (; at < shown && hunk[at].Kind == kind; at++)
                    {
                        if (text.Length > 0) text.Append('\n');
                        text.Append(kind == AgentLineDiff.Gap ? "  … " : kind + " ").Append(hunk[at].Text.TrimEnd('\r'));
                    }
                    rows.Children.Add(Run(kind, text.ToString()));
                }
                if (rows.Children.Count > 0) Children.Add(rows);
            }
        }
        if (hidden == 0) return;
        var all = Ui.Button($"Show {hidden} more lines", () => { Children.Clear(); Fill(parts, int.MaxValue); });
        all.Name = "ChatPermDiffAll";
        Children.Add(all);
    }

    private static Border Run(char kind, string text) => new()
    {
        Padding = new Thickness(6, 1),
        Background = kind == AgentLineDiff.Removed ? Ui.DangerWash : kind == AgentLineDiff.Added ? Ui.SuccessWash : null,
        Child = new SelectableTextBlock
        {
            Name = "ChatPermDiffText",
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = Ui.CodeFont,
            FontSize = 11,
            Foreground = kind == AgentLineDiff.Removed ? Ui.Danger : kind == AgentLineDiff.Added ? Ui.Success : Ui.Muted
        }
    };
}