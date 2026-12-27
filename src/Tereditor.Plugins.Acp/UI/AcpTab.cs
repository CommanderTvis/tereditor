using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>
/// One tab of an ACP agent's content, drawn with the shared Agent UI parts so every ACP agent has the look of the other agents' panes. What the
/// agent's child plugin says is read off the UI thread when the tab is built and dropped when a newer tab replaced this one. No control crosses
/// between plugins: a child sends data and ACP draws it.
/// </summary>
internal abstract class AcpTab : StackPanel
{
    /// <summary>The control names' prefix of what a child plugin says.</summary>
    public const string Prefix = "AcpChild";

    protected readonly IPluginUIContext context;
    protected readonly string workspaceId;
    /// <summary>The label of the child plugin that reads this agent's files, or null when none does.</summary>
    protected readonly string? childLabel;

    protected AcpTab(IPluginUIContext context, AcpAgentEntry entry, string workspaceId, string? childLabel)
    {
        this.context = context; Entry = entry; this.workspaceId = workspaceId; this.childLabel = childLabel;
    }

    protected AcpAgentEntry Entry { get; set; }

    /// <summary>Whether a newer tab replaced this one, so a late answer no longer applies.</summary>
    protected bool Retired { get; private set; }

    /// <summary>Stops a late answer from changing a tab that was replaced.</summary>
    public void Retire() => Retired = true;

    /// <summary>Asks the child, when there is one, and shows its answer with <see cref="Show"/>.</summary>
    protected void ReadChild()
    {
        if (childLabel is null) return;
        _ = Task.Run(async () =>
        {
            AcpChildInfo info;
            try { info = await context.RequestAsync(AcpContract.Child, new AcpChildParams(workspaceId, Entry.Id)) ?? new("", null, "ACP sent nothing."); }
            catch (Exception error) when (error is not OperationCanceledException) { info = new("", null, "Could not read it: " + error.Message); }
            Dispatcher.UIThread.Post(() => { if (!Retired) Show(info); });
        });
    }

    /// <summary>Draws the child's answer. Runs on the UI thread, only while this tab is shown.</summary>
    protected virtual void Show(AcpChildInfo info) { }

    protected static TextBlock Note(string text, string name, bool hint = false, double size = 12)
    {
        var note = Ui.Note(text, hint ? Ui.Hint : Ui.Muted, size);
        note.Name = Prefix + name;
        return note;
    }

    /// <summary>Why there is no answer, as a line of its own.</summary>
    protected static Control Problem(AcpChildInfo info) =>
        AgentCapabilities.Line(info.Error.Length > 0 ? info.Error : "No plugin reads this agent's files.", Prefix + "Error");

    /// <summary>What the agent does differently, or what is not confirmed: small remarks at the foot of the tab.</summary>
    protected static IEnumerable<Control> Gaps(AcpChildAnswer answer, string tab) =>
        answer.Notes.Where(note => note.Tab == tab).Select(note => AgentCapabilities.Hint(note.Text, Prefix + "Gap"));

#pragma warning disable TDT001 // A row command that opens a file; nothing awaits it, and it handles its own failures.
    protected async void Open(string path)
#pragma warning restore TDT001
    {
        try
        {
            if (await context.Editors.OpenAsync(workspaceId, path) is null) throw new IOException();
        }
        catch (Exception) { context.Notify(PluginNotificationKind.Error, $"Couldn't open {ScopedSetting.AbbreviateHomePath(path)}"); }
    }
}