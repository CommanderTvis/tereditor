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
    private readonly StackPanel logins = new() { Name = Prefix + "View", Spacing = 4 };
    private readonly StackPanel surface;
    private readonly StackPanel foot = new();
    private readonly RefreshHost host;
    private readonly AccountUsageWatch watch;
    // Asks for the usage again; it takes its place at the Usage heading once there is one.
    private readonly RefreshButton refresh = new() { Name = Prefix + "UsageRefresh", Tip = "Refresh account and usage" };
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
        surface = Agent.UI.Account.Surface(
            // A terminal session signs in inside the agent's own interface: ACP has no connection to run its sign-in on.
            entry.Origin == "terminal" ? Agent.UI.Account.Section("Account", logins) : Agent.UI.Account.Section("Account", new AcpSignInSection(context, entry.Id, 13, () => AskUsage(AcpUsageAsk.Refresh)), logins),
            entry.Version is { Length: > 0 } version ? Agent.UI.Account.Section(entry.Name + " CLI", Agent.UI.Account.Row("Version", version),
                entry.Description is { Length: > 0 } description ? Ui.Note(description, Ui.Hint, 12) : null) : null);
        Children.Add(host = new RefreshHost(surface));
        Children.Add(foot);
        refresh.Click += (_, _) => { AskUsage(AcpUsageAsk.Refresh); ReadChild(); };
        if (childLabel is not null) logins.Children.Add(Note("Reading what " + childLabel + " finds…", "Reading", size: 13));
        watch = new AccountUsageWatch(this, () => AskUsage(AcpUsageAsk.Opened), () => AskUsage(AcpUsageAsk.Tick));
        watch.Start();
        ReadChild();
    }

    protected override void Show(AcpChildInfo info)
    {
        logins.Children.Clear();
        foot.Children.Clear();
        if (info.Answer is not { } answer)
        {
            logins.Children.Add(Note(info.Error.Length > 0 ? info.Error : "No plugin reads this agent's files.", "Error", size: 13));
            return;
        }
        foreach (var value in answer.Values.Where(value => value.Tab == "account")) logins.Children.Add(Login(value));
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

    // A label with its value, the file it comes from under it (a link when it can open), and a note.
    private StackPanel Login(AcpChildValue value)
    {
        var row = new StackPanel { Name = Prefix + "Value", Tag = value.Label, Spacing = 2 };
        row.Children.Add(Agent.UI.Account.Row(value.Label, value.Value));
        if (value.Path.Length > 0)
        {
            if (value.Open) row.Children.Add(ScopedSetting.SourcePath(value.Path, Open, Prefix + "ValueOpen"));
            else row.Children.Add(Note(ScopedSetting.AbbreviateHomePath(value.Path), "ValuePath", hint: true));
        }
        if (value.Note.Length > 0) row.Children.Add(Note(value.Note, "ValueNote", hint: true));
        return row;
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
        // Usage sits between the account and the program, as on the other agents' tabs.
        surface.Children.Insert(1, usageSection);
        host.Take(refresh);
    }

    // The program runs in ACP's host, off this thread. What is shown stays until the answer, and an answer for a tab that was replaced is dropped.
    private void AskUsage(AcpUsageAsk ask)
    {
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