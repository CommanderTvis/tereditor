using System.Globalization;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>A session's token spending, as its agent recorded it: never estimated here.</summary>
public sealed record TokenUsage(long Input, long Output, long CacheRead, long CacheWrite);

/// <summary>Where one item of an agent's own plan stands.</summary>
public enum TerminalTodoStatus { Pending, InProgress, Completed }

/// <summary>One item of an agent's own todo list, as the agent wrote it.</summary>
public sealed record TerminalTodo(string Content, TerminalTodoStatus Status, string? ActiveForm = null);

/// <summary>
/// The chips every terminal agent's accessory row shows: the fact chip (working directory, model, effort), token
/// usage, the agent's plan behind a done/total toggle, a session-only IDE context switch and the attach-file button.
/// The caller owns the agent, the commands and the state; nothing here holds terminal or plugin state.
/// </summary>
public static class TerminalFacts
{
    /// <summary>
    /// The chip kinds agent terminals share, under the ids the strip's chip menu stores: one id per meaning, whichever agent
    /// shows it, so hiding the model chip hides it in every agent's row.
    /// </summary>
    public static readonly IReadOnlyList<TerminalChipKind> ChipKinds =
    [
        new("cwd", "Folder"), new("model", "Model"), new("effort", "Effort"), new("ide", "IDE context"), new("chrome", "Chrome"),
        new("plan", "Plan"), new("usage", "Token usage"), new("attach", "Attach file")
    ];

    /// <summary>The shared chip kinds with these ids, in the order given.</summary>
    public static IReadOnlyList<TerminalChipKind> Kinds(params IEnumerable<string> ids) => [.. ids.Select(id => ChipKinds.First(kind => kind.Id == id))];

    /// <summary>A directory, written in full as the terminal shows it, whose middle, not its identifying end, is what a long path loses.</summary>
    public static string? CwdLabel(string? cwd) => Tereditor.Plugins.UI.Kit.PathLine.Label(cwd);

    private static bool IsAbsolute(string path) =>
        path.StartsWith('/') || path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/';

    /// <summary>A picked path written the way the agent resolves it: relative to its directory when inside it, else absolute.</summary>
    public static string AttachPath(string path, string? worktreePath, string? cwd)
    {
        var absolute = IsAbsolute(path) ? path : worktreePath is { Length: > 0 } ? worktreePath + "/" + path : null;
        if (absolute is null) return path;
        if (string.IsNullOrEmpty(cwd)) return absolute;
        return absolute.StartsWith(cwd + "/", StringComparison.Ordinal) ? absolute[(cwd.Length + 1)..] : absolute;
    }

    /// <summary>
    /// Quotes a file reference containing whitespace, quotes or control characters for prompt insertion. Control characters are
    /// escaped, so a dropped file name cannot submit or split the prompt.
    /// </summary>
    public static string QuoteAttachPath(string path) => path.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '\"' or '\\' or '\'')
        ? System.Text.Json.JsonSerializer.Serialize(path, AgentUIJson.Relaxed.String) : path;

    /// <summary>Token counts with pi's compact thresholds: 999, 1.2k, 12k, 1.2M, 10M.</summary>
    public static string FormatTokens(long count) => count switch
    {
        < 1_000 => count.ToString(CultureInfo.InvariantCulture),
        < 10_000 => (count / 1_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "k",
        < 1_000_000 => Math.Round(count / 1_000.0, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture) + "k",
        < 10_000_000 => (count / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "M",
        _ => Math.Round(count / 1_000_000.0, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture) + "M"
    };

    /// <summary><c>↑in ↓out R cache-read W cache-write</c>, in pi's order, omitting zero fields.</summary>
    public static IReadOnlyList<string> TokenUsageParts(TokenUsage usage)
    {
        var parts = new List<string>();
        if (usage.Input != 0) parts.Add("↑" + FormatTokens(usage.Input));
        if (usage.Output != 0) parts.Add("↓" + FormatTokens(usage.Output));
        if (usage.CacheRead != 0) parts.Add("R" + FormatTokens(usage.CacheRead));
        if (usage.CacheWrite != 0) parts.Add("W" + FormatTokens(usage.CacheWrite));
        return parts;
    }

    private static Border Chip(Control content, string tooltip) => Chips.Tip(new Border
    {
        Background = Ui.ChipFill,
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(4, 2),
        MaxWidth = 256,
        VerticalAlignment = VerticalAlignment.Center,
        Child = content
    }, tooltip);

    private static TextBlock Label(string text) => Chips.Label(text);

    private static StackPanel Content(string? icon, string text, Control? leading = null)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        if (leading is not null) row.Children.Add(leading);
        else if (icon is not null) row.Children.Add(Ui.Icon(icon, Ui.Muted, 12));
        row.Children.Add(Label(text));
        return row;
    }

    /// <summary>A read-only fact chip; <paramref name="kind"/> is <c>cwd</c>, <c>model</c>, <c>effort</c>, <c>env</c> or the caller's own.</summary>
    public static Control FactChip(string kind, string label, string title, Control? leading = null)
    {
        var chip = Chip(Content(kind switch { "cwd" => "folder", "env" => "stack", _ => null }, label, leading), title);
        chip.Name = "TerminalAgentFact_" + kind;
        return chip;
    }

    /// <summary>A chip-shaped button, the trigger every interactive chip (pickers, toggles, attach) uses.</summary>
    public static Button ChipButton(string name, Control content, string tooltip, Action onClick)
    {
        return Chips.Button(name, content, tooltip, onClick);
    }

    /// <summary>A fact chip that is a button: the value it shows is read-only, the click only runs <paramref name="onClick"/>, for example to open the agent's own picker. No menu, no chevron.</summary>
    public static Button ActionFactChip(string kind, string label, string title, Action onClick, Control? leading = null) =>
        ChipButton("TerminalAgentFact_" + kind, Content(null, label, leading), title, onClick);

    /// <summary>
    /// The model or effort chip of an agent terminal: it shows what the agent last reported, and a click only opens the agent's own
    /// <paramref name="command"/> picker through <paramref name="onClick"/>; the user chooses inside the TUI. It is disabled, with an explaining
    /// tooltip, while the agent <paramref name="working"/>. <paramref name="agent"/> names the agent in prose ("Claude"), <paramref name="product"/>
    /// the program whose picker opens ("Claude Code").
    /// </summary>
    public static Button OpenerChip(string kind, string label, string title, bool working, string agent, string product, string command, string what, Action onClick)
    {
        var chip = ActionFactChip(kind, label, working ? $"{title}. {agent} is working: open the {what} picker when it is at its prompt" : $"{title}. Click to open {product}'s {command} picker", onClick);
        chip.IsEnabled = !working;
        ToolTip.SetShowOnDisabled(chip, true);
        Avalonia.Automation.AutomationProperties.SetName(chip, $"Open {what} picker");
        return chip;
    }

    /// <summary>The session's token spending: <c>↑in ↓out R cache-read W cache-write</c>, or nothing before any.</summary>
    public static Control? UsageChip(string agent, TokenUsage usage)
    {
        var parts = TokenUsageParts(usage);
        if (parts.Count == 0) return null;
        var chip = Chip(Label(string.Join(" · ", parts)),
            $"Tokens this {agent} session has spent, from its own transcript: ↑ input · ↓ output · R cache read · W cache write");
        chip.Name = "TerminalAgentFact_usage";
        return chip;
    }

    /// <summary>The controlled session-only <c>/ide</c> switch; the caller issues the command and owns the state.</summary>
    public static Button IdeContextChip(bool enabled, Action onToggle)
    {
        var button = ChipButton("TerminalIdeContextToggle", Content("code", enabled ? "IDE context on" : "IDE context off"),
            enabled ? "Stop sending IDE context to this session" : "Send IDE context to this session", onToggle);
        button.Tag = enabled;
        return button;
    }

    /// <summary>Asks for a file or folder and hands the picked path to <paramref name="onAttach"/>.</summary>
    public static Button AttachButton(string title, Func<Task<string?>> pickFile, Action<string> onAttach, Action<Exception> onError) =>
#pragma warning disable TDT001 // The attach file chip; nothing awaits it, so a failure reaches the UI error guard.
        ChipButton("TerminalAttachFile", Content("attachment", "attach file"), title, async () =>
#pragma warning restore TDT001
        {
            try
            {
                if (await pickFile() is { Length: > 0 } path) onAttach(path);
            }
            catch (Exception error) when (error is not OperationCanceledException) { onError(error); }
        });

    /// <summary>The agent's own todo list behind a done/total toggle, named after the agent in its titles.</summary>
    public static Control Plan(string agent, IReadOnlyList<TerminalTodo> todos)
    {
        var done = todos.Count(todo => todo.Status == TerminalTodoStatus.Completed);
        var list = new StackPanel { Name = "TerminalPlan", Spacing = 4, Margin = new Thickness(8), MaxWidth = 448 };
        foreach (var todo in todos)
        {
            var (icon, brush) = todo.Status switch
            {
                TerminalTodoStatus.Completed => ("checkboxCircleFill", (IBrush)Ui.Success),
                TerminalTodoStatus.InProgress => ("loader", Ui.Accent),
                _ => ("checkboxBlankCircle", Ui.Muted)
            };
            var text = Ui.Text(todo.Status == TerminalTodoStatus.InProgress && todo.ActiveForm is { Length: > 0 } active ? active : todo.Content,
                todo.Status == TerminalTodoStatus.InProgress ? Ui.TextBrush : Ui.Muted, 12);
            text.TextWrapping = TextWrapping.Wrap;
            text.TextTrimming = TextTrimming.None;
            if (todo.Status == TerminalTodoStatus.Completed) { text.TextDecorations = TextDecorations.Strikethrough; text.Opacity = 0.7; }
            var row = new DockPanel { Name = "TerminalPlanItem", Tag = todo.Status };
            var glyph = Ui.Icon(icon, brush, 12);
            glyph.Margin = new Thickness(0, 2, 8, 0);
            glyph.VerticalAlignment = VerticalAlignment.Top;
            DockPanel.SetDock(glyph, Dock.Left);
            row.Children.Add(glyph);
            row.Children.Add(text);
            list.Children.Add(row);
        }
        var flyout = new Flyout
        {
            Placement = PlacementMode.TopEdgeAlignedLeft,
            Content = new Border
            {
                Background = Ui.Elevated,
                BorderBrush = Ui.BorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                MaxHeight = 360,
                Child = new ScrollViewer { Content = list }
            }
        };
        flyout.FlyoutPresenterClasses.Add("chip-card");
        var toggle = ChipButton("TerminalPlanToggle", Content("listCheck", $"{done}/{todos.Count}"), $"Show {agent}'s plan", () => { });
        toggle.Flyout = flyout;
        flyout.Opened += (_, _) => ToolTip.SetTip(toggle, $"Hide {agent}'s plan");
        flyout.Closed += (_, _) => ToolTip.SetTip(toggle, $"Show {agent}'s plan");
        return toggle;
    }
}