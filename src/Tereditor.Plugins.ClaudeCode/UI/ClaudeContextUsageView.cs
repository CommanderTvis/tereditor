using Avalonia.Controls;
using Avalonia.Markup.Xaml;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.ClaudeCode.UI;

/// <summary>
/// The state of the Context surface's baseline (<c>claude /context</c> for a fresh session started like the tab's):
/// measuring, or a failure with Retry. A finished measurement shows no line; its costs are rows of the context
/// table. Static layout lives in the compiled AXAML.
/// </summary>
internal sealed partial class ClaudeContextUsageView : UserControl
{
    private readonly DockPanel status;
    private readonly TextBlock message;
    private readonly Button retry;
    private object? shown;

    /// <summary>Raised when the user asks to measure again after a failure.</summary>
    public event Action? RetryRequested;

    public ClaudeContextUsageView()
    {
        AvaloniaXamlLoader.Load(this);
        status = this.FindControl<DockPanel>("ClaudeContextStatus")!;
        message = this.FindControl<TextBlock>("ClaudeContextMessage")!;
        retry = this.FindControl<Button>("ClaudeContextRetry")!;
        retry.Click += (_, _) => RetryRequested?.Invoke();
    }

    /// <summary>"15.1k", "1m" or "640", as Claude Code abbreviates token counts.</summary>
    public static string Tokens(long tokens) => Tereditor.Plugins.Agent.UI.TokenAmount.Abbreviate(tokens);

    /// <summary>Shows the host's answer; the same answer twice does nothing.</summary>
    public void Show(ClaudeContextUsage? usage)
    {
        var key = (usage, Ui.Theme);
        if (Equals(shown, key)) return;
        shown = key;
        message.Foreground = usage?.Error is not null ? Ui.Danger : Ui.Hint;
        message.Text = usage switch
        {
            null or { Running: true, Breakdown: null } => "Measuring with claude /context…",
            { Error: { } error } => "Could not measure the context: " + error,
            _ => ""
        };
        // While it measures again the failure and its Retry stay where they are, so nothing moves.
        retry.IsVisible = usage is { Error: not null } and not { Running: true, Breakdown: null };
        retry.IsEnabled = usage is { Running: false };
        // A finished measurement has no line, so the row goes too rather than leaving an empty gap.
        status.IsVisible = message.Text is { Length: > 0 } || retry.IsVisible;
    }
}