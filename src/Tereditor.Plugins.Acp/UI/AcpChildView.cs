using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>
/// One tab's part of what an agent's child plugin says (Children.SPEC.md), drawn with the shared Agent UI parts so every child looks the same.
/// The answer is read off the UI thread when the tab is built and dropped when a newer tab replaced this one. Each row opens its file.
/// </summary>
internal sealed class AcpChildView : StackPanel
{
    public const string Prefix = "AcpChild";

    private readonly IPluginUIContext context;
    private readonly AcpAgentEntry entry;
    private readonly string workspaceId;
    private readonly string tab;
    private bool retired;
    // What the tab shows now, so a failed usage check can keep it.
    private AcpChildInfo? shown;

    /// <param name="tab">The tab: <c>context</c>, <c>capabilities</c>, <c>settings</c> or <c>account</c>.</param>
    public AcpChildView(IPluginUIContext context, AcpAgentEntry entry, string workspaceId, string label, string tab)
    {
        this.context = context; this.entry = entry; this.workspaceId = workspaceId; this.tab = tab;
        Name = Prefix + "View";
        Spacing = 6;
        Children.Add(Note("Reading what " + label + " finds…", "Reading"));
        Load(new AcpChildParams(workspaceId, entry.Id), AcpContract.Child);
    }

    /// <summary>Stops a late answer from changing a tab that was replaced.</summary>
    public void Retire() => retired = true;

    private void Load<P>(P parameters, Api.PluginMethod<P, AcpChildInfo> method) => _ = Task.Run(async () =>
    {
        AcpChildInfo info;
        try { info = await context.RequestAsync(method, parameters) ?? new("", null, "ACP sent nothing."); }
        catch (Exception error) when (error is not OperationCanceledException) { info = new("", null, "Could not read it: " + error.Message); }
        Dispatcher.UIThread.Post(() => Show(info));
    });

    private static TextBlock Note(string text, string name, bool hint = false)
    {
        var note = Ui.Note(text, hint ? Ui.Hint : Ui.Muted, 12);
        note.Name = Prefix + name;
        return note;
    }

    private void Show(AcpChildInfo info)
    {
        if (retired) return;
        shown = info;
        Children.Clear();
        if (info.Answer is not { } answer)
        {
            Children.Add(Note(info.Error.Length > 0 ? info.Error : "No plugin reads this agent's files.", "Error"));
            return;
        }
        switch (tab)
        {
            case "context": Context(answer); break;
            case "capabilities": Capabilities(answer); break;
            default:
                Values(answer);
                if (tab == "account") Usage(info);
                break;
        }
        foreach (var note in answer.Notes.Where(note => note.Tab == tab)) Children.Add(Note(note.Text, "Gap", hint: true));
    }

    private void Context(AcpChildAnswer answer)
    {
        var names = AgentContextNames.For(Prefix);
        foreach (var offer in answer.Offers)
            Children.Add(AgentContextList.Offer(Prefix + "Offer", offer.Title, offer.Description, () => Create(offer)));
        Children.Add(AgentContextList.Heading(Ui.Text(Size(answer.Files.Sum(file => file.Size)), Ui.Muted, 12), names));
        if (answer.Files.Count == 0) Children.Add(AgentContextList.Empty(entry.Name + " finds no instruction files here.", Prefix + "Empty"));
        foreach (var file in answer.Files)
            Children.Add(AgentContextList.FileRow(new AgentContextFile
            {
                Label = file.Label,
                Path = file.Path,
                Scope = file.Scope,
                Open = Open,
                Size = Ui.Text(Size(file.Size), Ui.Muted, 12),
                Below = file.Note.Length > 0 ? [Note(file.Note, "FileNote", hint: true)] : [],
                RowName = Prefix + "File",
                RowTag = file.Path,
                Names = names
            }));
    }

    private static readonly (string Kind, string Title, string Empty)[] Kinds =
    [
        ("skill", "SKILLS", "No skills."),
        ("hook", "HOOKS", "No hooks."),
        ("mcp", "MCP SERVERS", "No MCP servers in its own config."),
        ("plugin", "PLUGINS", "No plugins.")
    ];

    // One section per kind of item, each row opening the file it comes from. Marks other than "off" are chips.
    private void Capabilities(AcpChildAnswer answer)
    {
        foreach (var (kind, title, empty) in Kinds)
        {
            var heading = AgentCapabilities.Heading(title);
            heading.Name = Prefix + "Section";
            heading.Margin = new Thickness(0, 6, 0, 0);
            Children.Add(heading);
            var rows = new StackPanel { Name = Prefix + "Items", Tag = kind };
            AgentCapabilities.Fill(rows, answer.Items.Where(item => item.Kind == kind).Select(item => new AgentCapabilityItem
            {
                Id = item.Kind + ":" + item.Path + "#" + item.Name,
                Name = item.Name,
                Scope = item.Scope,
                Enabled = item.Mark != "off",
                Chips = item.Mark is { Length: > 0 } mark && mark != "off" ? [(mark, Prefix + "Mark")] : [],
                Path = item.Path,
                OpenPath = Open,
                Description = string.Join("\n", item.Detail)
            }), Prefix + "Item", empty);
            Children.Add(rows);
        }
    }

    // The Settings and Account facts: a label with its value, the file it comes from under it (a link when it can open), and a note.
    private void Values(AcpChildAnswer answer)
    {
        foreach (var value in answer.Values.Where(value => value.Tab == tab))
        {
            var row = new StackPanel { Name = Prefix + "Value", Tag = value.Label, Spacing = 2 };
            row.Children.Add(Agent.UI.Account.Row(value.Label, value.Value));
            if (value.Path.Length > 0)
            {
                var shown = ScopedSetting.AbbreviateHomePath(value.Path);
                if (value.Open)
                {
                    var link = Ui.WebLink(shown, () => Open(value.Path));
                    link.Name = Prefix + "ValueOpen";
                    row.Children.Add(link);
                }
                else row.Children.Add(Note(shown, "ValuePath", hint: true));
            }
            if (value.Note.Length > 0) row.Children.Add(Note(value.Note, "ValueNote", hint: true));
            Children.Add(row);
        }
    }

    // The Account tab's usage: the last reading's quotas (a bar each, or a count), its text when it had no numbers, why the last check failed,
    // and the Check usage button. Nothing runs until the button is pressed.
    private void Usage(AcpChildInfo info)
    {
        if (!info.CanCheckUsage && info.UsageUnavailable.Length == 0 && info.Usage is null) return;
        var section = new StackPanel { Name = Prefix + "Usage", Spacing = 8, Margin = new Thickness(0, 10, 0, 4) };
        section.Children.Add(Agent.UI.Account.Heading("Usage"));
        if (info.Usage is { } usage)
        {
            var index = 0;
            foreach (var window in usage.Windows)
            {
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
            if (usage.Windows.Count > 0 || usage.Text.Length > 0) section.Children.Add(Note(Agent.UI.Account.ReadingLabel(info.Label, usage.FetchedAt), "UsageRead", hint: true));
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
        Children.Add(section);
    }

    // The program runs in ACP's host, off this thread; the view redraws with the answer unless a newer tab replaced it.
    private void CheckUsage() => _ = Task.Run(async () =>
    {
        AcpChildInfo? info = null;
        var problem = "";
        try { info = await context.RequestAsync(AcpContract.ChildUsage, new AcpChildParams(workspaceId, entry.Id)); }
        catch (Exception error) when (error is not OperationCanceledException) { problem = "Couldn't check usage: " + error.Message; }
        // A failed request keeps the tab and says why under the last reading.
        Dispatcher.UIThread.Post(() =>
        {
            if (info is { Answer: not null }) Show(info);
            else if (shown is { } last) Show(last with { Usage = (last.Usage ?? new()) with { Problem = problem.Length > 0 ? problem : info?.Error is { Length: > 0 } error ? error : "ACP sent nothing." } });
        });
    });

    private void Create(AcpChildOffer offer) => _ = Task.Run(async () =>
    {
        AcpChildInfo info;
        try { info = await context.RequestAsync(AcpContract.ChildCreate, new AcpChildCreateParams(workspaceId, entry.Id, offer.Path)); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Dispatcher.UIThread.Post(() => context.Notify(PluginNotificationKind.Error, "Couldn't create " + ScopedSetting.AbbreviateHomePath(offer.Path)));
            return;
        }
        Dispatcher.UIThread.Post(() => { Show(info); Open(offer.Path); });
    });

    /// <summary>A byte count as the pane shows it.</summary>
    internal static string Size(long bytes) => bytes < 1024 ? bytes + " B" : bytes < 1024 * 1024 ? $"{bytes / 1024.0:0.#} KB" : $"{bytes / (1024.0 * 1024):0.#} MB";

#pragma warning disable TDT001 // A row command that opens a file; nothing awaits it, and it handles its own failures.
    private async void Open(string path)
#pragma warning restore TDT001
    {
        try
        {
            if (await context.Editors.OpenAsync(workspaceId, path) is null) throw new IOException();
        }
        catch (Exception) { context.Notify(PluginNotificationKind.Error, $"Couldn't open {ScopedSetting.AbbreviateHomePath(path)}"); }
    }
}