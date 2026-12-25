using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>What an agent terminal's tab says about its agent.</summary>
public enum AgentTabStatus
{
    /// <summary>Nothing to show: idle, or no report.</summary>
    None,

    /// <summary>The agent works on a turn.</summary>
    Running,

    /// <summary>The agent waits for the user's answer.</summary>
    Blocked,

    /// <summary>A turn ended.</summary>
    Done,

    /// <summary>The agent reported an error.</summary>
    Failed
}

/// <summary>The status an agent terminal's tab wears after its title (Codex, Antigravity): a ring while running, the warning glyph when blocked or failed, a dot when done.</summary>
public sealed class AgentStatusBadge : ContentControl
{
    private readonly string agent;
    private readonly Func<AgentTabStatus> status;
    private readonly Action<Action> watch, unwatch;
    private AgentTabStatus? shown;

    /// <summary>Creates the badge; it follows the status while it is on screen.</summary>
    /// <param name="name">The control's name.</param>
    /// <param name="agent">The agent's name, for the tooltip.</param>
    /// <param name="status">Reads the status from memory.</param>
    /// <param name="watch">Adds a listener for status changes.</param>
    /// <param name="unwatch">Removes it.</param>
    public AgentStatusBadge(string name, string agent, Func<AgentTabStatus> status, Action<Action> watch, Action<Action> unwatch)
    {
        this.agent = agent; this.status = status; this.watch = watch; this.unwatch = unwatch;
        Name = name;
        VerticalAlignment = VerticalAlignment.Center;
        Margin = new Thickness(4, 0, 0, 0);
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        watch(Update);
        Update();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        unwatch(Update);
    }

    private void Update()
    {
        var next = status();
        if (next == shown) return;
        shown = next;
        Tag = next == AgentTabStatus.None ? null : next.ToString().ToLowerInvariant();
        var label = next switch
        {
            AgentTabStatus.Running => agent + " is working",
            AgentTabStatus.Blocked => agent + ": Action required",
            AgentTabStatus.Done => agent + " finished",
            AgentTabStatus.Failed => agent + " reported an error",
            _ => null
        };
        ToolTip.SetTip(this, label);
        AutomationProperties.SetName(this, label);
        IsVisible = label is not null;
        Content = next switch
        {
            AgentTabStatus.Running => new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), BorderBrush = Ui.Muted, BorderThickness = new Thickness(2) },
            AgentTabStatus.Blocked or AgentTabStatus.Failed => Ui.Icon("alertWarning", Ui.Warning, 14),
            AgentTabStatus.Done => new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = Ui.Success },
            _ => null
        };
    }
}
