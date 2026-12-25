using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>The Context tab of an ACP agent: the instruction files its child plugin finds, with offers to create the missing ones, as every agent's Context tab lists them.</summary>
internal sealed class AcpContextTab : AcpTab
{
    private readonly StackPanel list = new() { Name = Prefix + "View" };

    public AcpContextTab(IPluginUIContext context, AcpAgentEntry entry, string workspaceId, string? childLabel) : base(context, entry, workspaceId, childLabel)
    {
        Name = "AcpContext";
        // Without a child plugin the agent reports its context only in the chat.
        Children.Add(AgentContextList.Intro($"Showing what a new {entry.Name} {(entry.Origin == "terminal" ? "session" : "chat")} here would load",
            childLabel is null ? "The agent reports its own context in the chat." : AgentContextList.OpenHint, "AcpContextIntro"));
        Children.Add(list);
        if (childLabel is not null) list.Children.Add(AgentCapabilities.Line("Reading what " + childLabel + " finds…", Prefix + "Reading"));
        ReadChild();
    }

    protected override void Show(AcpChildInfo info)
    {
        list.Children.Clear();
        if (info.Answer is not { } answer) { list.Children.Add(Problem(info)); return; }
        var names = AgentContextNames.For(Prefix);
        foreach (var offer in answer.Offers)
            list.Children.Add(AgentContextList.Offer(Prefix + "Offer", offer.Title, offer.Description, () => Create(offer)));
        if (answer.Files.Count == 0) list.Children.Add(AgentContextList.Empty("No instruction files reach this workspace.", Prefix + "Empty"));
        else list.Children.Add(AgentContextList.Heading(Ui.Text(Size(answer.Files.Sum(file => file.Size)), Ui.Muted, 12), names));
        foreach (var file in answer.Files)
            list.Children.Add(AgentContextList.FileRow(new AgentContextFile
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
        list.Children.AddRange(Gaps(answer, "context"));
    }

    private void Create(AcpChildOffer offer) => _ = Task.Run(async () =>
    {
        AcpChildInfo info;
        try { info = await context.RequestAsync(AcpContract.ChildCreate, new AcpChildCreateParams(workspaceId, Entry.Id, offer.Path)); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Dispatcher.UIThread.Post(() => context.Notify(PluginNotificationKind.Error, "Couldn't create " + ScopedSetting.AbbreviateHomePath(offer.Path)));
            return;
        }
        Dispatcher.UIThread.Post(() => { if (!Retired) Show(info); Open(offer.Path); });
    });

    /// <summary>A byte count as the pane shows it.</summary>
    internal static string Size(long bytes) => bytes < 1024 ? bytes + " B" : bytes < 1024 * 1024 ? $"{bytes / 1024.0:0.#} KB" : $"{bytes / (1024.0 * 1024):0.#} MB";
}