using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Omp.UI;

/// <summary>
/// The Capabilities tab: the plugins and extension files omp would load in the workspace, read on the host, and the changes the user starts
/// with a click. Installing, uninstalling and deleting ask first and name exactly what they act on; enabling and disabling only edit omp's records.
/// </summary>
internal sealed partial class OmpPanel
{
    private TextBlock extensionsProfile = null!, extensionsFolder = null!, extensionsBlocked = null!;
    private SelectableTextBlock extensionResult = null!;
    private StackPanel pluginRows = null!, fileRows = null!;
    private TextBox extensionSource = null!;
    private Button extensionInstall = null!, extensionCancel = null!;
    private OmpExtensionsSnapshot? extensions;
    private string? extensionsKey;
    private bool changing;

    /// <summary>The sentence that names the profile every change acts on.</summary>
    public static string ProfileLine(string profile) => profile.Length > 0
        ? $"Changes act on omp's \"{profile}\" profile, the one tereditor starts omp with."
        : "Changes act on your default omp profile, the one tereditor starts omp with.";

    /// <summary>The command a change runs on the host, as the confirmation shows it.</summary>
    public static string CommandLine(string profile, string verb, string target) =>
        "omp " + (profile.Length > 0 ? $"--profile {profile} " : "") + $"plugin {verb} " + OmpLaunch.ShellQuote(target);

    private void InitExtensions()
    {
        extensionsProfile = frame.FindControl<TextBlock>("OmpExtensionsProfile")!;
        extensionsFolder = frame.FindControl<TextBlock>("OmpExtensionsFolder")!;
        extensionsBlocked = frame.FindControl<TextBlock>("OmpExtensionsBlocked")!;
        extensionResult = frame.FindControl<SelectableTextBlock>("OmpExtensionResult")!;
        pluginRows = frame.FindControl<StackPanel>("OmpPluginRows")!;
        fileRows = frame.FindControl<StackPanel>("OmpFileRows")!;
        extensionSource = frame.FindControl<TextBox>("OmpExtensionSource")!;
        extensionInstall = frame.FindControl<Button>("OmpExtensionInstall")!;
        extensionCancel = frame.FindControl<Button>("OmpExtensionCancel")!;
        extensionInstall.Click += (_, _) => _ = InstallAsync();
        extensionCancel.Click += (_, _) => _ = Task.Run(async () =>
        {
            try { await context.RequestAsync(OmpContract.CancelExtensionChange, new OmpNoParams()); }
            catch (Exception failed) when (failed is not OperationCanceledException) { }
        });
    }

    private void ForgetExtensions()
    {
        extensions = null;
        extensionsKey = null;
        pluginRows.Children.Clear();
        fileRows.Children.Clear();
        extensionResult.IsVisible = false;
        extensionsProfile.Text = "Reading omp's extensions…";
        extensionsFolder.Text = null;
        UpdateExtensionButtons();
    }

    // The read runs off the UI thread: the embedded host would otherwise start the work on the caller's thread.
    private void LoadExtensions(int current, string owner) => _ = Task.Run(async () =>
    {
        OmpExtensionsSnapshot? read = null;
        var failure = "";
        try { read = await context.RequestAsync(OmpContract.Extensions, new OmpWorkspaceParams(owner)); }
        catch (Exception failed) when (failed is not OperationCanceledException) { failure = "Couldn't read omp's extensions: " + failed.Message; }
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsCurrent(current)) return;
            if (read is not null) ShowExtensions(read);
            else ShowResult(failure, ok: false);
        });
    });

    private void ShowExtensions(OmpExtensionsSnapshot snapshot)
    {
        extensions = snapshot;
        extensionsProfile.Text = ProfileLine(snapshot.Profile);
        extensionsFolder.Text = "Plugins folder: " + ScopedSetting.AbbreviateHomePath(snapshot.PluginsDirectory);
        ToolTip.SetTip(extensionsFolder, snapshot.PluginsDirectory);
        extensionsBlocked.Text = snapshot.Blocked;
        extensionsBlocked.IsVisible = snapshot.Blocked.Length > 0;
        var key = string.Join('\n', snapshot.Items.Select(item => $"{item.Id}|{item.Kind}|{item.Scope}|{item.Version}|{item.Enabled}|{item.CanToggle}|{item.CanRemove}|{item.Linked}|{item.Shadowed}|{item.Path}"))
            + "\n" + snapshot.Profile + "|" + snapshot.Blocked + "|" + changing;
        if (key != extensionsKey)
        {
            extensionsKey = key;
            Rows(pluginRows, snapshot.Items.Where(item => item.Kind is OmpExtensionKinds.Plugin or OmpExtensionKinds.Marketplace), "No plugins are installed.");
            Rows(fileRows, snapshot.Items.Where(item => item.Kind is OmpExtensionKinds.File or OmpExtensionKinds.Setting), "No extension files are found.");
        }
        UpdateExtensionButtons();
    }

    private void Rows(StackPanel host, IEnumerable<OmpExtensionItem> items, string empty)
    {
        host.Children.Clear();
        foreach (var item in items) host.Children.Add(ExtensionRow(item));
        if (host.Children.Count == 0)
        {
            var note = Ui.Note(empty, Ui.Muted, 13);
            note.Name = "OmpExtensionsEmpty";
            host.Children.Add(note);
        }
    }

    private Control ExtensionRow(OmpExtensionItem item)
    {
        var row = new DockPanel { Name = "OmpExtensionRow", Tag = item.Id, Margin = new Thickness(0, 2) };
        var actions = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 4, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
        var idle = !changing && extensions is { Blocked.Length: 0 };
        if (item.CanToggle)
        {
            var toggle = ScopedSetting.RowAction("OmpExtensionToggle", item.Enabled ? "Disable" : "Enable",
                () => Change(item.Enabled ? OmpExtensionActions.Disable : OmpExtensionActions.Enable, item.Id, item.Enabled ? $"Disabling {item.Name}…" : $"Enabling {item.Name}…"));
            toggle.IsEnabled = idle;
            actions.Children.Add(toggle);
        }
        if (item.CanRemove)
        {
            var file = item.Kind == OmpExtensionKinds.File;
            var remove = ScopedSetting.RowAction("OmpExtensionRemove", file ? "Delete…" : "Uninstall…", () => _ = RemoveAsync(item), danger: true);
            remove.IsEnabled = file ? !changing : idle;
            actions.Children.Add(remove);
        }
        DockPanel.SetDock(actions, Dock.Right);
        row.Children.Add(actions);
        var column = new StackPanel { Spacing = 2 };
        var title = new WrapPanel { ItemSpacing = 6 };
        var name = Ui.Text(item.Name, item.Enabled ? Ui.TextBrush : Ui.Muted, 13);
        name.Name = "OmpExtensionName";
        title.Children.Add(name);
        if (item.Version.Length > 0) title.Children.Add(Ui.Text(item.Version, Ui.Hint, 12));
        title.Children.Add(ScopedSetting.ScopeChip(item.Scope, "OmpExtensionScope"));
        if (!item.Enabled) title.Children.Add(ScopedSetting.ScopeChip("off", "OmpExtensionOff"));
        if (item.Shadowed) title.Children.Add(ScopedSetting.ScopeChip("shadowed", "OmpExtensionShadowed"));
        if (item.Linked) title.Children.Add(ScopedSetting.ScopeChip("link", "OmpExtensionLinked"));
        column.Children.Add(title);
        if (item.Kind == OmpExtensionKinds.File && (item.Path.EndsWith(".ts", StringComparison.Ordinal) || item.Path.EndsWith(".js", StringComparison.Ordinal)))
            column.Children.Add(ScopedSetting.SourcePath(item.Path, path => OpenFile(context, path), "OmpExtensionPath"));
        else
        {
            var path = Ui.Text(ScopedSetting.AbbreviateHomePath(item.Path), Ui.Hint, 12);
            path.FontFamily = Ui.CodeFont;
            path.TextWrapping = Avalonia.Media.TextWrapping.NoWrap;
            path.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
            path.Name = "OmpExtensionPath";
            ToolTip.SetTip(path, item.Path);
            column.Children.Add(path);
        }
        var detail = item.Description;
        if (item.Kind == OmpExtensionKinds.Plugin && item.Scope == "project") detail = Join(detail, "Installed in the project; change it with omp in that project.");
        if (item.Kind == OmpExtensionKinds.File && !item.CanRemove) detail = Join(detail, "A folder; remove it yourself if you no longer want it.");
        if (detail.Length > 0) column.Children.Add(Ui.Note(detail, Ui.Hint, 12));
        row.Children.Add(column);
        return row;

        static string Join(string first, string second) => first.Length > 0 ? first + " " + second : second;
    }

    private void UpdateExtensionButtons()
    {
        var blocked = extensions is null || extensions.Blocked.Length > 0;
        extensionInstall.IsEnabled = !changing && !blocked;
        extensionCancel.IsVisible = changing;
        extensionSource.IsEnabled = !changing;
    }

    private void ShowResult(string text, bool ok)
    {
        extensionResult.Text = text;
        extensionResult.Foreground = ok ? Ui.Muted : Ui.Danger;
        extensionResult.IsVisible = text.Length > 0;
    }

    private async Task InstallAsync()
    {
        if (changing || extensions is not { } shown) return;
        var source = (extensionSource.Text ?? "").Trim();
        if (!OmpExtensionSources.Valid(source))
        {
            ShowResult(source.Length == 0 ? "Type where the plugin comes from first."
                : "omp would read this as an option or cannot take it as one word. Type an npm package, github:user/repo, a git URL, name@marketplace or a folder path.", ok: false);
            return;
        }
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var confirmed = await AgentConfirm.ShowAsync(owner, "Install this omp plugin?",
            "omp downloads the plugin, or links the folder, and runs its code on this computer: Bun's package manager installs it, then omp loads its extensions to check them. Install only plugins you trust.",
            [("Source", source), ("Runs", CommandLine(shown.Profile, OmpExtensionActions.Install, source)), ("Profile", ProfileWords(shown.Profile)), ("Plugins folder", shown.PluginsDirectory)],
            "Install", "OmpInstallDialog");
        if (confirmed) Change(OmpExtensionActions.Install, source, $"Installing {source}…");
    }

    private async Task RemoveAsync(OmpExtensionItem item)
    {
        if (changing || extensions is not { } shown || TopLevel.GetTopLevel(this) is not Window owner) return;
        bool confirmed;
        if (item.Kind == OmpExtensionKinds.File)
            confirmed = await AgentConfirm.ShowAsync(owner, $"Delete {item.Name}?",
                item.Linked ? "Only the link is removed. The file or folder it points to stays." : "The file is deleted for good. It does not go to the Trash.",
                [("Path", item.Id)], "Delete", "OmpDeleteDialog");
        else
            confirmed = await AgentConfirm.ShowAsync(owner, $"Uninstall {item.Name}?",
                item.Linked ? "omp removes the link from its plugins folder. Your folder stays." : "omp removes the plugin from its plugins folder with Bun's package manager.",
                [("Plugin", item.Id), ("Runs", CommandLine(shown.Profile, OmpExtensionActions.Uninstall, item.Id)), ("Profile", ProfileWords(shown.Profile))],
                "Uninstall", "OmpUninstallDialog");
        if (confirmed) Change(item.Kind == OmpExtensionKinds.File ? OmpExtensionActions.Delete : OmpExtensionActions.Uninstall, item.Id,
            item.Kind == OmpExtensionKinds.File ? $"Deleting {item.Name}…" : $"Uninstalling {item.Name}…");
    }

    private static string ProfileWords(string profile) => profile.Length > 0 ? $"\"{profile}\"" : "default";

    // Runs on the host; the result and the list it sends back apply only while the pane still shows the same workspace.
    private void Change(string action, string target, string progress)
    {
        if (changing || extensions is not { } shown) return;
        changing = true;
        ShowResult(progress, ok: true);
        extensionsKey = null;
        ShowExtensions(shown);
        var owner = WorkspaceId;
        _ = Task.Run(async () =>
        {
            OmpExtensionChangeResult result;
            try { result = await context.RequestAsync(OmpContract.ChangeExtension, new OmpExtensionChangeParams(owner, action, target, shown.Profile)); }
            catch (Exception failed) when (failed is not OperationCanceledException) { result = new(false, "The host could not run the change: " + failed.Message); }
            catch (OperationCanceledException) { result = new(false, "Canceled."); }
            Dispatcher.UIThread.Post(() =>
            {
                changing = false;
                extensionsKey = null;
                if (owner != WorkspaceId) { UpdateExtensionButtons(); return; }
                if (result.Ok && action == OmpExtensionActions.Install) extensionSource.Text = "";
                ShowResult(result.Ok && action is OmpExtensionActions.Install or OmpExtensionActions.Uninstall
                    ? result.Output + "\nStart a new omp session to load the change." : result.Output, result.Ok);
                if (result.Snapshot is { } snapshot) ShowExtensions(snapshot);
                else UpdateExtensionButtons();
            });
        });
    }
}