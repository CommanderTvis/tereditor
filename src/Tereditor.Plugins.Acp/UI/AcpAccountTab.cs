using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>
/// The Account tab of an ACP agent, in the groups every agent's Account tab has: how it signs in with what its child plugin knows of its logins,
/// its usage when the child can check it, and the version of the program.
/// </summary>
internal sealed class AcpAccountTab : AcpTab
{
    private readonly StackPanel logins = new() { Name = Prefix + "View", Spacing = 4 };
    private readonly StackPanel surface;
    private readonly StackPanel foot = new();
    private StackPanel? usageSection;
    // What the tab shows now, so a failed usage check can keep it.
    private AcpChildInfo? shown;

    public AcpAccountTab(IPluginUIContext context, AcpAgentEntry entry, string workspaceId, string? childLabel) : base(context, entry, workspaceId, childLabel)
    {
        Name = "AcpAccount";
        surface = Agent.UI.Account.Surface(
            // A terminal session signs in inside the agent's own interface: ACP has no connection to run its sign-in on.
            entry.Origin == "terminal" ? Agent.UI.Account.Section("Account", logins) : Agent.UI.Account.Section("Account", new AcpSignInSection(context, entry.Id, 13), logins),
            entry.Version is { Length: > 0 } version ? Agent.UI.Account.Section(entry.Name + " CLI", Agent.UI.Account.Row("Version", version),
                entry.Description is { Length: > 0 } description ? Ui.Note(description, Ui.Hint, 12) : null) : null);
        Children.Add(surface);
        Children.Add(foot);
        if (childLabel is not null) logins.Children.Add(Note("Reading what " + childLabel + " finds…", "Reading", size: 13));
        ReadChild();
    }

    protected override void Show(AcpChildInfo info)
    {
        shown = info;
        logins.Children.Clear();
        foot.Children.Clear();
        if (usageSection is not null) surface.Children.Remove(usageSection);
        usageSection = null;
        if (info.Answer is not { } answer)
        {
            logins.Children.Add(Note(info.Error.Length > 0 ? info.Error : "No plugin reads this agent's files.", "Error", size: 13));
            return;
        }
        foreach (var value in answer.Values.Where(value => value.Tab == "account")) logins.Children.Add(Login(value));
        // Usage sits between the account and the program, as on the other agents' tabs.
        if ((usageSection = Usage(info)) is not null) surface.Children.Insert(1, usageSection);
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

    // The Account tab's usage: the last reading's quotas (a bar each, or a count), its text when it had no numbers, why the last check failed,
    // and the Check usage button. Nothing runs until the button is pressed.
    private StackPanel? Usage(AcpChildInfo info)
    {
        if (!info.CanCheckUsage && info.UsageUnavailable.Length == 0 && info.Usage is null) return null;
        var section = Agent.UI.Account.Section("Usage");
        section.Name = Prefix + "Usage";
        section.Spacing = 8;
        if (info.Usage is { } usage)
        {
            var index = 0;
            var group = "";
            foreach (var window in usage.Windows)
            {
                if (window.Group != group && (group = window.Group).Length > 0)
                {
                    var heading = Note(group, "UsageGroup");
                    heading.FontWeight = Avalonia.Media.FontWeight.SemiBold;
                    section.Children.Add(heading);
                    if (window.GroupNote.Length > 0) section.Children.Add(Note(window.GroupNote, "UsageGroupNote", hint: true));
                }
                if (window.PercentUsed is { } used)
                    section.Children.Add(Agent.UI.Account.UsageWindow("quota" + index++, window.Label, used, window.ResetsAt, Prefix));
                else
                {
                    var row = new StackPanel { Name = Prefix + "UsageCount", Tag = window.Label, Spacing = 2 };
                    row.Children.Add(Agent.UI.Account.Row(window.Label, window.Value));
                    if (window.ResetsAt is { } at && Agent.UI.Account.ResetLabel(at) is { } reset) row.Children.Add(Note(reset, "UsageReset", hint: true));
                    section.Children.Add(row);
                }
            }
            if (usage.Text.Length > 0)
            {
                var text = Note(usage.Text, "UsageText");
                text.FontFamily = Ui.CodeFont;
                section.Children.Add(text);
            }
            if (usage.Problem.Length > 0) section.Children.Add(Note(usage.Problem, "UsageProblem"));
            if (usage.Windows.Count > 0 || usage.Text.Length > 0) section.Children.Add(Agent.UI.Account.Reading(info.Label, usage.FetchedAt, Prefix + "UsageRead"));
        }
        else if (info.CanCheckUsage) section.Children.Add(Note("Press Check usage to ask " + info.Label + " for its quota. Nothing runs until you press it.", "UsageHint", hint: true));
        if (info.UsageUnavailable.Length > 0) section.Children.Add(Note(info.UsageUnavailable, "UsageUnavailable", hint: true));
        if (info.CanCheckUsage)
        {
            Button check = null!;
            check = Ui.Button("Check usage", () =>
            {
                check.IsEnabled = false;
                if (check.Content is TextBlock label) label.Text = "Checking…";
                CheckUsage();
            });
            check.Name = Prefix + "UsageCheck";
            check.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
            section.Children.Add(check);
        }
        return section;
    }

    // The program runs in ACP's host, off this thread; the view redraws with the answer unless a newer tab replaced it.
    private void CheckUsage() => _ = Task.Run(async () =>
    {
        AcpChildInfo? info = null;
        var problem = "";
        try { info = await context.RequestAsync(AcpContract.ChildUsage, new AcpChildParams(workspaceId, Entry.Id)); }
        catch (Exception error) when (error is not OperationCanceledException) { problem = "Couldn't check usage: " + error.Message; }
        // A failed request keeps the tab and says why under the last reading.
        Dispatcher.UIThread.Post(() =>
        {
            if (Retired) return;
            if (info is { Answer: not null }) Show(info);
            else if (shown is { } last) Show(last with { Usage = (last.Usage ?? new()) with { Problem = problem.Length > 0 ? problem : info?.Error is { Length: > 0 } error ? error : "ACP sent nothing." } });
        });
    });
}