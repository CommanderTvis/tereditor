using Avalonia.Controls;
using Avalonia.Media;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>
/// The Add and Edit popup for an MCP server of ACP agents: the shared MCP form (<see cref="AgentMcpForm"/>, Claude Code's fields) plus who
/// gets it (this agent or every ACP agent), checked with the host's own rules (<see cref="AcpMcpRules"/>). It says where the server is kept
/// and that it applies to chats started or reopened afterward.
/// </summary>
internal static class AcpMcpDialog
{
    public const string Tag = "AcpMcpDialog";

    /// <summary>What the popup says about storage and when a change applies; the tab shows the second sentence too.</summary>
    public const string AppliesNote = "Changes apply to chats you start or reopen afterward. A running chat keeps the servers it started with.";

    public const string StorageNote = "tereditor keeps this server in your user settings on this computer, never in the project. Values typed here are not logged.";

    /// <summary>The server the form describes, for <paramref name="agentId"/> or for every agent.</summary>
    public static AcpMcpServer Compose(AgentMcpDraft draft, bool allAgents, string agentId, bool enabled = true) => new(draft.Name)
    {
        Transport = draft.Transport,
        Command = draft.Command,
        Args = draft.Args,
        Env = draft.Env,
        Url = draft.Url,
        Headers = draft.Headers,
        Enabled = enabled,
        AgentId = allAgents ? "" : agentId
    };

    /// <summary>The form's own problem first, then the host's rules over the whole list.</summary>
    public static string? Problem(AgentMcpForm form, bool allAgents, AcpAgentEntry entry, AcpMcpServer? editing, IReadOnlyList<AcpMcpServer> all) =>
        form.Problem() ?? AcpMcpRules.Problem(Compose(form.Draft(), allAgents, entry.Id), editing?.Name ?? "", all);

    /// <summary>A line about the chosen form when the agent is known not to take it; null otherwise.</summary>
    public static string? TransportWarning(AcpAgentEntry entry, string transport) =>
        AcpMcpRules.Takes(entry.McpTransports, transport) ? null
            : $"{entry.Name} did not say it takes {transport.ToUpperInvariant()} servers at its last start, so it will not get this one. Every agent takes Command.";

    /// <summary>The popup; null when canceled. <paramref name="editing"/> is the server being changed, or null to add one.</summary>
    public static async Task<AcpMcpServer?> ShowAsync(Window owner, AcpAgentEntry entry, AcpMcpServer? editing, IReadOnlyList<AcpMcpServer> all)
    {
        var dialog = DialogWindow.Create(editing is null ? "Add an MCP server" : "Edit an MCP server", 576);
        dialog.Tag = Tag;
        dialog.FindControl<TextBlock>("DialogExplanation")!.Text = "An MCP server runs with your user's access. Add only servers you trust.";
        var form = new AgentMcpForm("AcpMcp", editing is null ? null : new AgentMcpDraft(editing.Name, editing.Transport)
        {
            Command = editing.Command,
            Args = editing.Args,
            Env = editing.Env,
            Url = editing.Url,
            Headers = editing.Headers
        }, envWithRemote: false);
        var allAgents = editing is { AgentId.Length: 0 };
        var scope = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
        var only = Ui.Segment("AcpMcpScope_agent", entry.Name + " only");
        var every = Ui.Segment("AcpMcpScope_all", "All ACP agents");
        scope.Children.Add(only);
        scope.Children.Add(every);
        var fields = dialog.FindControl<StackPanel>("DialogFields")!;
        var scopeField = new StackPanel { Spacing = 4 };
        scopeField.Children.Add(Ui.Text("For", Ui.Muted, 12));
        scopeField.Children.Add(scope);
        fields.Children.Add(scopeField);
        foreach (var field in form.Fields) fields.Children.Add(field);
        TextBlock Note(string name, string text, IBrush brush)
        {
            var line = Ui.Note(text, brush, 12);
            line.Name = name;
            return line;
        }
        var warning = Note("AcpMcpTransportWarning", "", Ui.Warning);
        fields.Children.Add(warning);
        fields.Children.Add(Note("AcpMcpStorage", StorageNote, Ui.Hint));
        fields.Children.Add(Note("AcpMcpApplies", AppliesNote, Ui.Hint));
        var problem = Note("AcpMcpProblem", "", Ui.Warning);
        fields.Children.Add(problem);
        var actions = dialog.FindControl<StackPanel>("DialogActions")!;
        var cancel = Ui.Button("Cancel", () => dialog.Close());
        cancel.Name = "AcpMcpCancel";
        actions.Children.Add(cancel);
        AcpMcpServer? result = null;
        var save = Ui.Button(editing is null ? "Add" : "Save", () => { });
        save.Name = "AcpMcpSave";
        save.Classes.Add("primary");
        save.IsDefault = true;
        actions.Children.Add(save);
        void Check()
        {
            only.IsChecked = !allAgents;
            every.IsChecked = allAgents;
            var reason = Problem(form, allAgents, entry, editing, all);
            problem.Text = reason ?? "";
            problem.IsVisible = reason is not null;
            save.IsEnabled = reason is null;
            var unsupported = TransportWarning(entry, form.Transport);
            warning.Text = unsupported ?? "";
            warning.IsVisible = unsupported is not null;
        }
        only.Click += (_, _) => { allAgents = false; Check(); };
        every.Click += (_, _) => { allAgents = true; Check(); };
        form.Changed += Check;
        save.Click += (_, _) =>
        {
            if (Problem(form, allAgents, entry, editing, all) is not null) return;
            result = Compose(form.Draft(), allAgents, entry.Id, editing?.Enabled ?? true);
            dialog.Close();
        };
        Check();
        dialog.Opened += (_, _) => fields.Children.OfType<StackPanel>().SelectMany(field => field.Children.OfType<TextBox>()).FirstOrDefault()?.Focus();
        await dialog.ShowDialog(owner);
        return result;
    }
}