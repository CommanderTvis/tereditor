using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>
/// The Account tab of an ACP agent, in the groups every agent's Account tab has: how it signs in with what its child plugin knows of its logins,
/// its usage when the child can read it, and the version of the program. The usage loads by itself while the tab is on screen, by the rules of
/// Claude Code's, which the host keeps.
/// </summary>
internal sealed class AcpAccountTab : AcpTab
{
    private readonly AcpSignInSection logins;
    private readonly StackPanel account;
    // Whether the tab was on screen before: coming back checks the sign-in again.
    private bool seen;
    private readonly StackPanel surface;
    private readonly StackPanel foot = new();
    private readonly RefreshHost host;
    private readonly AccountUsageWatch watch;
    // Checks the sign-in and asks for the usage again; it moves to the Usage heading once there is one.
    private readonly RefreshButton refresh = new() { Name = Prefix + "UsageRefresh", Tip = "Refresh account" };
    private AccountUsage? usageSection;
    // The last reading shown, so a failed request can keep it.
    private AcpChildUsage? reading;
    private string label = "";
    private int asked;
    private bool asking;

    /// <summary>The longest this tab waits for the host, which has a shorter limit of its own: a lost answer must not leave the button turning.</summary>
    internal static TimeSpan UsageWait { get; set; } = TimeSpan.FromSeconds(45);

    public AcpAccountTab(IPluginUIContext context, AcpAgentEntry entry, string workspaceId, string? childLabel) : base(context, entry, workspaceId, childLabel)
    {
        Name = "AcpAccount";
        // A terminal session signs in inside the agent's own interface: ACP has no connection to run its sign-in on.
        logins = new AcpSignInSection(context, entry.Id, detect: entry.Origin != "terminal", child: childLabel is not null, () => AskUsage(AcpUsageAsk.Refresh));
        account = Agent.UI.Account.Section("Account", logins);
        account.Name = Prefix + "View";
        // The refresh button is at the Account heading until there is a usage, as on Claude Code's tab.
        RefreshSlot.Claim(account);
        surface = Agent.UI.Account.Surface(account,
            entry.Version is { Length: > 0 } version ? Agent.UI.Account.Section(entry.Name + " CLI", Agent.UI.Account.Row("Version", version),
                entry.Description is { Length: > 0 } description ? Ui.Note(description, Ui.Hint, 12) : null) : null);
        Children.Add(host = new RefreshHost(surface));
        Children.Add(foot);
        host.Take(refresh);
        refresh.Click += (_, _) => { logins.Refresh(); AskUsage(AcpUsageAsk.Refresh); ReadChild(); };
        watch = new AccountUsageWatch(this, Opened, () => AskUsage(AcpUsageAsk.Tick));
        watch.Start();
        ReadChild();
    }

    private void Opened()
    {
        if (seen) { logins.Refresh(); ReadChild(); }
        seen = true;
        AskUsage(AcpUsageAsk.Opened);
    }

    protected override void Show(AcpChildInfo info)
    {
        foot.Children.Clear();
        logins.Facts(info);
        if (info.Answer is not { } answer) return;
        if (info.HasUsage)
        {
            label = info.Label;
            reading = info.Usage ?? reading;
            var first = usageSection is null;
            ShowUsage();
            // The tab came on screen before it knew that there is a usage to ask for.
            if (first && watch.Shown) AskUsage(AcpUsageAsk.Opened);
        }
        foot.Children.AddRange(Gaps(answer, "account"));
    }

    private void ShowUsage()
    {
        // A read that failed without earlier numbers has no answer whose age could be told.
        var answered = reading is { } last && (last.Windows.Count > 0 || last.Text.Length > 0);
        var next = new AccountUsageReading(label)
        {
            Limits = [.. (reading?.Windows ?? []).Select((window, index) => new AccountUsageLimit("quota" + index, window.Label, window.PercentUsed)
            {
                Value = window.Value,
                ResetsAt = window.ResetsAt,
                Group = window.Group,
                GroupNote = window.GroupNote
            })],
            Text = reading?.Text ?? "",
            ReadAt = answered ? reading!.FetchedAt : null,
            Source = reading?.Program ?? "",
            Error = reading?.Problem
        };
        if (usageSection is not null)
        {
            usageSection.Show(next);
            return;
        }
        usageSection = new AccountUsage(next, Prefix) { Name = Prefix + "Usage" };
        RefreshSlot.Claim(usageSection);
        // Usage sits between the account and the program, as on the other agents' tabs. Its heading takes the refresh button.
        surface.Children.Insert(1, usageSection);
        // One place for the button: the Account heading is a plain heading again.
        var slot = (RefreshSlot)account.Children[0];
        var heading = slot.Children[0];
        slot.Children.Clear();
        account.Children.RemoveAt(0);
        account.Children.Insert(0, heading);
    }

    // The program runs in ACP's host, off this thread. What is shown stays until the answer, and an answer for a tab that was replaced is dropped.
    private void AskUsage(AcpUsageAsk ask)
    {
        refresh.Tip = usageSection is null ? "Refresh account" : "Refresh account and usage";
        if (usageSection is null || Retired || asking && ask != AcpUsageAsk.Refresh) return;
        var mine = ++asked;
        asking = true;
        refresh.Work = "Refreshing";
        _ = Task.Run(async () =>
        {
            AcpChildUsage? next = null;
            var problem = "";
            using var limit = new CancellationTokenSource(UsageWait);
            try { next = (await context.RequestAsync(AcpContract.ChildUsage, new AcpChildUsageParams(workspaceId, Entry.Id, ask), limit.Token).AsTask().WaitAsync(limit.Token)).Usage; }
            // Also a canceled request: the button must not turn for a host that went away.
            catch (OperationCanceledException) { problem = limit.IsCancellationRequested ? label + " did not answer in time." : ""; }
            catch (Exception error) { problem = "Could not read the usage: " + error.Message; }
            Dispatcher.UIThread.Post(() =>
            {
                if (Retired || mine != asked) return;
                asking = false;
                refresh.Work = null;
                if (next is not null) reading = next;
                else if (problem.Length > 0) reading = (reading ?? new()) with { Problem = problem };
                ShowUsage();
            });
        });
    }
}