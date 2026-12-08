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
            default: Values(answer); break;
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