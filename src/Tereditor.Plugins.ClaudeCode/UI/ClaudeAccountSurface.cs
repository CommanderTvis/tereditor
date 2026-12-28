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
    // One for the surface's life: the surface draws itself again at every reading, and a half typed code must stay.
    private AgentSignInView? signIn;

    // The host reads the numbers in the background and says so.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        changes ??= context.Subscribe(ClaudeCodeContract.AccountUsage, _ => { if (!busy) Read(refresh: false); });
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        changes?.Dispose(); changes = null;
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

    private static DateTimeOffset? Time(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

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
        identity.Children.Add(Account.Heading("Account"));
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

        var usage = new AccountUsage(new("Claude Code")
        {
            // Claude Code has already decided how alarmed to be; the bar wears its answer, not a second opinion.
            Limits = [.. account.Usage.Select(window => new AccountUsageLimit(window.Id, window.Label, window.Percent)
            {
                ResetsAt = Time(window.ResetsAt),
                Severity = window.Severity switch { ClaudeUsageSeverity.Critical => AccountSeverity.Critical, ClaudeUsageSeverity.Warning => AccountSeverity.Warning, _ => AccountSeverity.Normal }
            })],
            ReadAt = Time(account.UsageFetchedAt),
            Error = account.UsageError
        }, "Claude");
        // The usage is Claude's own sign-in's; under another model source it does not apply.
        if (account.ProviderInternal) Children.Add(usage);
        // The reload button is at the usage, which a press reads again; without usage, at the account.
        RefreshSlot.Claim(account.ProviderInternal ? usage : identity);

        if (account.Version is { } version)
        {
            var cli = new StackPanel { Spacing = 4 };
            cli.Children.Add(Account.Heading("Claude Code CLI"));
            cli.Children.Add(Account.Row("Version", version));
            Children.Add(cli);
        }
    }
}