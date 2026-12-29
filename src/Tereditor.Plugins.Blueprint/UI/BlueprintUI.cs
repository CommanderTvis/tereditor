using Avalonia;
using Avalonia.Controls;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Blueprint.UI;

public sealed class BlueprintUI : PluginUIModule
{
    public override PluginDisposer? Activate(IPluginUIContext context)
    {
        var store = new BlueprintStore(context);
        var opener = new BlueprintOpener(context, store);
        var delivery = new BlueprintDelivery(context);
        context.OnWorkspaceRemoved(workspace => { store.Evict(workspace); delivery.Forget(workspace); });
        void Follow(PluginHostProjection host)
        {
            foreach (var workspace in host.Terminals.Keys) store.Follow(workspace);
        }
        Follow(context.Host());
        context.WatchHost(host => host.Terminals, (_, _) => Follow(context.Host()));
        context.WatchHost(host => host.Workspaces, (_, _) => Follow(context.Host()));
#pragma warning disable TDT001 // A command opens the author; nothing awaits it, and it handles its own failures.
        async void Open(string workspace)
#pragma warning restore TDT001
        {
            try
            {
                await opener.Open(workspace);
                // The plan is beside its agent now, so the tab that showed it alone goes.
                foreach (var editor in context.Editors.List(workspace).Where(editor => editor.Kind == EditorKind.File && editor.Path == BlueprintContract.File && !editor.Dirty))
                    context.Editors.Close(editor.Id);
            }
            catch (Exception error) { context.Notify(PluginNotificationKind.Error, "Could not open the blueprint's agent", error.Message); }
        }
        BlueprintPane Pane(string workspace) => new(context, store, opener, delivery, workspace, () => Open(workspace));
        context.Companion(new("blueprint", "Blueprint", "pencil-ruler-2", host =>
        {
            store.Follow(host.WorkspaceId);
            return store.Get(host.WorkspaceId)?.Author is BlueprintTerminalAuthor author && author.TabKey == host.TabKey;
        }, host => Pane(host.WorkspaceId)));
        // Opening the file shows the plan. It goes to the author's terminal only while that is open: an agent starts when the user asks for one.
        context.FileViewer(new(props => Pane(props.WorkspaceId))
        {
            Matches = path => path == BlueprintContract.File,
            Open = (workspace, _) =>
            {
                if (!delivery.Open(workspace, store.Get(workspace)?.Author)) return false;
                Open(workspace);
                return true;
            }
        });

#pragma warning disable TDT001 // A button opens the start dialog; nothing awaits it, so a failure reaches the UI error guard.
        async void Start(Control trigger, string project)
#pragma warning restore TDT001
        {
            if (TopLevel.GetTopLevel(trigger) is not Window owner) return;
            var dialog = DialogWindow.Create("Draft a blueprint", 560);
            dialog.Tag = "BlueprintStart";
            dialog.FindControl<TextBlock>("DialogExplanation")!.Text = "A blueprint is a plan in the file BLUEPRINT.md. An agent writes it, and you change its decisions with live controls. Start from an idea, this project or a document. The agent runs in a terminal of the project's Default workspace, with the plan beside it.";
            var fields = new BlueprintStartFields(context, project);
            dialog.FindControl<StackPanel>("DialogFields")!.Children.Add(fields);
            var actions = dialog.FindControl<StackPanel>("DialogActions")!;
            actions.Children.Add(Ui.Button("Cancel", () => dialog.Close()));
            var label = Ui.Text("Draft it");
            var start = new Button { Name = "BlueprintStart", Content = label, Padding = new Thickness(10, 5), Background = Ui.Elevated, BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4) };
            var busy = false;
            void Available()
            {
                var launcher = fields.UpdateLaunchers(context.Launchers());
                var availability = launcher?.Availability();
                start.IsEnabled = !busy && fields.Ready && availability?.Available == true;
                label.Text = busy ? "Starting…" : "Draft it";
                ToolTip.SetTip(start, availability?.Available == true ? null : availability?.Reason ?? "Turn on the Claude Code or Codex plugin first. One of them writes the blueprint.");
                ToolTip.SetShowOnDisabled(start, true);
            }
            fields.Changed += Available;
            using var launcherWatch = context.OnLaunchersChanged(_ => Available());
            Available();
            start.Click += async (_, _) =>
            {
                if (busy) return;
                busy = true; Available(); fields.ShowError(null);
                try
                {
                    var workspace = await context.EnterDefaultWorkspaceAsync(project);
                    if (workspace is null) return;
                    var existing = (await context.RequestAsync(BlueprintContract.Get, new(workspace.Id))).State;
                    if (existing is not null) { store.Set(workspace.Id, existing); await opener.Open(workspace.Id); }
                    else await opener.Start(workspace.Id, fields.Source ?? throw new InvalidOperationException("Choose what this blueprint starts from."), fields.AgentId);
                    dialog.Close();
                }
                catch (Exception error) { context.Notify(PluginNotificationKind.Error, "Could not start the blueprint", error.Message); }
                finally { busy = false; Available(); }
            };
            actions.Children.Add(start);
            await dialog.ShowDialog(owner);
        }
        context.WorkspaceAction(new WorkspaceScopedActionRegistration("draft-blueprint", (workspace, _) =>
        {
            var button = Ui.IconButton("pencilRuler", "Draft a blueprint", () => { });
            button.Name = "WorkspaceDraftBlueprint";
            ToolTip.SetTip(button, "Draft a blueprint: a plan an agent writes and you change");
            button.Click += (_, _) =>
            {
                var project = context.Host().Workspaces.FirstOrDefault(pair => pair.Value.Any(known => known.Id == workspace)).Key;
                if (project is not null) Start(button, project);
            };
            return button;
        })
        { NeedsProject = true });
        context.WorkspaceAction(new ProjectScopedActionRegistration("draft-blueprint-project", project =>
            new BlueprintProjectAction(button => Start(button, project))));
        return () => { store.Dispose(); delivery.Dispose(); };
    }
}