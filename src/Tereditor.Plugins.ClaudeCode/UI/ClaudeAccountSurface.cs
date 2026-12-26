using System.Globalization;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.ClaudeCode.UI;

/// <summary>With another plugin governing Claude Code launches, that source's account and credits instead; otherwise who Claude Code is signed in as, the usage windows it caches with the severity it chose, and its version.</summary>
internal sealed class ClaudeAccountSurface(IPluginUIContext context) : StackPanel
{
    private ClaudeAccount? account;
    private string? error;
    private bool busy, reading;

    /// <summary>Whether a forced read is running.</summary>
    public bool Busy => busy;

    /// <summary>Whether any read is running; <see cref="ReadingChanged"/> follows it, on the UI thread.</summary>
    public bool Reading => reading;

    public event Action? ReadingChanged;
    private int generation;
    private IDisposable? changes;
    private DispatcherTimer? minute;
    // One for the surface's life: the surface draws itself again every minute, and a half typed code must stay.
    private AgentSignInView? signIn;

    // The host reads the numbers in the background and says so; the age line is redrawn each minute so it keeps counting.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        changes ??= context.Subscribe(ClaudeCodeContract.AccountUsage, _ => { if (!busy) Read(refresh: false); });
        if (minute is null)
        {
            minute = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            minute.Tick += (_, _) => { if (account is not null && !busy && error is null) Render(); };
            minute.Start();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        changes?.Dispose(); changes = null;
        minute?.Stop(); minute = null;
    }

    // The mount's read has nothing to force; only a press asks Claude Code to fetch the numbers again.
    public void Read(bool refresh)
    {
        var mine = ++generation;
        busy = refresh;
        reading = true;
        ReadingChanged?.Invoke();
        // What is shown stays until the answer, so nothing moves; only the first read has nothing to show.
        if (account is null && error is null) Render();
        _ = Task.Run(async () =>
        {
            ClaudeAccount? next = null;
            string? failure = null;
            try
            {
                next = await context.RequestAsync(ClaudeCodeContract.Account, new AccountParams { Refresh = refresh ? true : null });
            }
            catch (Exception exception) when (exception is not OperationCanceledException) { failure = "Could not read the account."; }
            finally
            {
                // Also after a canceled read, which leaves what is shown and only stops the reload button.
                Dispatcher.UIThread.Post(() =>
                {
                    if (mine != generation) return;
                    account = next ?? account;
                    error = failure;
                    busy = reading = false;
                    Render();
                    ReadingChanged?.Invoke();
                });
            }
        });
    }

    // A window whose reset has already passed says so: the reading is old, not the window empty.
    private static string? ResetLabel(string resetsAt)
    {
        if (!DateTimeOffset.TryParse(resetsAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) return null;
        var minutes = (int)Math.Round((at - DateTimeOffset.UtcNow).TotalMinutes, MidpointRounding.AwayFromZero);
        if (minutes <= 0) return "Reset since this reading";
        if (minutes < 60) return $"Resets in {minutes}m";
        var hours = (int)Math.Round(minutes / 60.0, MidpointRounding.AwayFromZero);
        return hours < 48 ? $"Resets in {hours}h" : $"Resets in {(int)Math.Round(hours / 24.0, MidpointRounding.AwayFromZero)}d";
    }

    private static Control Heading(string text) => Ui.Text(text.ToUpperInvariant(), Ui.Muted, 11);

    // Claude Code has already decided how alarmed to be; the bar wears its answer, not a second opinion.
    private static Control UsageBar(ClaudeUsageWindow window)
    {
        var bar = new StackPanel { Name = "ClaudeUsageWindow", Tag = window.Id, Spacing = 2 };
        var head = new DockPanel();
        var percent = Ui.Text($"{window.Percent}%", Ui.TextBrush, 13);
        percent.Name = "ClaudeUsagePercent";
        DockPanel.SetDock(percent, Dock.Right);
        head.Children.Add(percent);
        head.Children.Add(Ui.Text(window.Label, Ui.TextBrush, 13));
        bar.Children.Add(head);
        var fill = new Border
        {
            Background = window.Severity switch { ClaudeUsageSeverity.Critical => Ui.Danger, ClaudeUsageSeverity.Warning => Ui.Warning, _ => Ui.Accent },
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var track = new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = Ui.Elevated, ClipToBounds = true, Child = fill };
        track.SizeChanged += (_, size) => fill.Width = size.NewSize.Width * window.Percent / 100.0;
        bar.Children.Add(track);
        if (window.ResetsAt is { } resetsAt && ResetLabel(resetsAt) is { } reset) bar.Children.Add(Ui.Text(reset, Ui.Hint, 12));
        return bar;
    }

    private void Render()
    {
        Children.Clear();
        if (error is not null)
        {
            var text = Ui.Text(error, Ui.Danger, 13);
            text.Name = "ClaudeAccountError";
            Children.Add(new RefreshSlot(text));
            return;
        }
        if (account is null)
        {
            Children.Add(new RefreshSlot(Ui.Text("Reading account…", Ui.Muted, 13)));
            return;
        }
        if (account.Provider is { } provider) Children.Add(Account.Provider(provider, "Claude"));
        if (account.Governed is { } governed)
        {
            var group = (Panel)Account.Governed(governed.Source, governed.Identity, governed.Plan, governed.Remaining, governed.Total, governed.TopUp, governed.RefillNext, governed.Problem, "Claude");
            RefreshSlot.Claim((Panel)group.Children[0]);
            Children.Add(group);
            return;
        }
        var identity = new StackPanel { Spacing = 4 };
        identity.Children.Add(Heading("Account"));
        if (account.LoggedIn)
        {
            if (account.Email is { } email) identity.Children.Add(Account.Row("Email", email));
            if (account.Subscription is { } plan) identity.Children.Add(Account.Row("Plan", plan));
            if (account.Organization is { } organization) identity.Children.Add(Account.Row("Organization", organization));
        }
        else
        {
            var signedOut = ClaudeParts.Wrapped("Not signed in.", Ui.Muted, 13);
            signedOut.Name = "ClaudeAccountSignedOut";
            identity.Children.Add(signedOut);
            signIn ??= new AgentSignInView(context, () => Read(refresh: true), new("console", "Use an Anthropic Console account"));
            (signIn.Parent as Panel)?.Children.Remove(signIn);
            identity.Children.Add(signIn);
        }
        Children.Add(identity);

        var usage = new StackPanel { Spacing = 8 };
        usage.Children.Add(Heading("Usage"));
        if (account.Usage.Count == 0)
        {
            var empty = ClaudeParts.Wrapped("No usage reading yet. Claude Code is asked for one in the background.", Ui.Muted, 13);
            empty.Name = "ClaudeUsageEmpty";
            usage.Children.Add(empty);
        }
        else foreach (var window in account.Usage) usage.Children.Add(UsageBar(window));
        if (account.UsageFetchedAt is { } fetched && DateTimeOffset.TryParse(fetched, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
        {
            var age = ClaudeParts.Wrapped($"Claude Code read this {ClaudeParts.Ago(at)}.", Ui.Hint);
            age.Name = "ClaudeUsageAge";
            ToolTip.SetTip(age, ClaudeParts.Absolute(at));
            usage.Children.Add(age);
            if (account.UsageError is { } stale)
            {
                var failed = ClaudeParts.Wrapped($"{stale} These numbers may be out of date.", Ui.Warning, 12);
                failed.Name = "ClaudeUsageStale";
                usage.Children.Add(failed);
            }
        }
        else if (account.UsageError is { } missing)
        {
            var failed = ClaudeParts.Wrapped(missing, Ui.Warning, 12);
            failed.Name = "ClaudeUsageStale";
            usage.Children.Add(failed);
        }
        // The usage is Claude's own sign-in's; under another model source it does not apply.
        if (account.ProviderInternal) Children.Add(usage);
        // The reload button is at the usage, which a press reads again; without usage, at the account.
        RefreshSlot.Claim(account.ProviderInternal ? usage : identity);

        if (account.Version is { } version)
        {
            var cli = new StackPanel { Spacing = 4 };
            cli.Children.Add(Heading("Claude Code CLI"));
            cli.Children.Add(Account.Row("Version", version));
            Children.Add(cli);
        }
    }
}