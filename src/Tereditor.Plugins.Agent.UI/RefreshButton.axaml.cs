using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>
/// The refresh button of the agent panes. While <see cref="Work"/> is set its icon turns, the tooltip and accessible name say the
/// work, and a press does nothing. Once the work ends the icon finishes the turn it is in, so a short run still shows one.
/// </summary>
public sealed partial class RefreshButton : Button
{
    /// <summary>One turn of the icon, as the animation declares it.</summary>
    private static readonly TimeSpan Turn = TimeSpan.FromSeconds(1);

    private readonly Border icon;
    private string tip = "";
    private string? work;
    private long started;
    private DispatcherTimer? finishing;

    /// <summary>Creates the idle button.</summary>
    public RefreshButton()
    {
        AvaloniaXamlLoader.Load(this);
        icon = (Border)Ui.Icon("refresh");
        icon.Bind(Border.BackgroundProperty, this.GetObservable(TemplatedControl.ForegroundProperty));
        Content = icon;
        Ui.AsIconButton(this);
        AutomationProperties.SetLiveSetting(this, AutomationLiveSetting.Polite);
    }

    /// <inheritdoc />
    protected override Type StyleKeyOverride => typeof(Button);

    /// <summary>What a press does, for the tooltip and the accessible name of the idle button.</summary>
    public string Tip
    {
        get => tip;
        set { tip = value; Describe(); }
    }

    /// <summary>The running work in a word ("Measuring", "Refreshing"), or null when idle. UI thread.</summary>
    public string? Work
    {
        get => work;
        set
        {
            if (work == value) return;
            var (was, now) = (work is not null, value is not null);
            work = value;
            Describe();
            if (was == now) return;
            if (now) Spin();
            else Finish();
        }
    }

    /// <summary>Whether the icon is turning: while working, and to the end of the turn after it.</summary>
    public bool Turning => icon.Classes.Contains("turning");

    /// <inheritdoc />
    protected override void OnClick()
    {
        if (work is null) base.OnClick();
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // A move between rows restarts the animation, so the turn is counted from here.
        if (!Turning) return;
        started = Environment.TickCount64;
        if (finishing is not null) Finish();
    }

    private void Describe()
    {
        ToolTip.SetTip(this, work ?? tip);
        AutomationProperties.SetName(this, work ?? tip);
    }

    private void Spin()
    {
        finishing?.Stop();
        finishing = null;
        if (Turning) return;
        started = Environment.TickCount64;
        icon.Classes.Add("turning");
    }

    private void Finish()
    {
        finishing?.Stop();
        var left = Turn - TimeSpan.FromMilliseconds((Environment.TickCount64 - started) % (long)Turn.TotalMilliseconds);
        finishing = new DispatcherTimer { Interval = left };
        finishing.Tick += (_, _) =>
        {
            finishing?.Stop();
            finishing = null;
            icon.Classes.Remove("turning");
        };
        finishing.Start();
    }
}