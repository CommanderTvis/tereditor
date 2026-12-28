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
    private const string ExtensionPrefix = "OmpExtension";

    private static readonly AgentInstallWords InstallWords = new(ExtensionPrefix, "Add a plugin", "npm package, github:user/repo, git URL, name@marketplace or ./folder", "Plugin source",
        "Installs with omp plugin install. A folder path is linked, relative to the workspace. Start a new omp session to load a change.");

    private TextBlock extensionsProfile = null!, extensionsBlocked = null!, filesNote = null!;
    private PathText extensionsFolder = null!;
    private StackPanel extensionSections = null!;
    private AgentChangeStatus extensionStatus = null!;
    // What the add dialog starts with: the source of an install that was canceled or failed.
    private string typedSource = "";
    private OmpExtensionsSnapshot? extensions;
    private string? extensionsKey;
    private bool changing;
    private AgentSkillsSection skills = null!;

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
        extensionsFolder = frame.FindControl<PathText>("OmpExtensionsFolder")!;
        extensionsBlocked = frame.FindControl<TextBlock>("OmpExtensionsBlocked")!;
        filesNote = frame.FindControl<TextBlock>("OmpFilesNote")!;
        extensionSections = frame.FindControl<StackPanel>("OmpExtensionSections")!;
        frame.FindControl<ContentControl>("OmpExtensionHeaderHost")!.Content = AgentCapabilities.Header("omp", ExtensionPrefix,
            new AgentAddItem("plugin", "Plugin…", () => _ = InstallAsync(), () => !changing && extensions is { Blocked.Length: 0 }), AgentSkillDialog.AddItem(() => _ = AddSkillAsync()));
        skills = new AgentSkillsSection(context, () => WorkspaceId, OmpManifest.Id, "OmpSkill", (_, path) => OpenFile(context, path));
        // "Nothing is configured" is not true once there are skills.
        skills.ListRead += HideNothing;
        frame.FindControl<ContentControl>("OmpSkillsHost")!.Content = skills;
        extensionStatus = new AgentChangeStatus(ExtensionPrefix, () => _ = Task.Run(async () =>
        {
            try { await context.RequestAsync(OmpContract.CancelExtensionChange, new OmpNoParams()); }
            catch (Exception failed) when (failed is not OperationCanceledException) { }
        }));
        frame.FindControl<ContentControl>("OmpExtensionStatusHost")!.Content = extensionStatus;
    }

    private void ForgetExtensions()
    {
        extensions = null;
        extensionsKey = null;
        AgentCapabilities.Fill(extensionSections, ExtensionPrefix, AgentCapabilities.Line("Reading omp's extensions…", "OmpExtensionsReading"));
        extensionStatus.Show("", ok: true);
        extensionsProfile.Text = null;
        extensionsProfile.IsVisible = extensionsFolder.IsVisible = extensionsBlocked.IsVisible = filesNote.IsVisible = false;
    }

    // The read runs off the UI thread: the embedded host would otherwise start the work on the caller's thread.
    private Task LoadExtensions(int current, string owner) => Task.Run(async () =>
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
        extensionsFolder.Path = ScopedSetting.AbbreviateHomePath(snapshot.PluginsDirectory);
        extensionsProfile.IsVisible = extensionsFolder.IsVisible = true;
        filesNote.IsVisible = snapshot.Items.Any(item => item.Kind is OmpExtensionKinds.File or OmpExtensionKinds.Setting);
        ToolTip.SetTip(extensionsFolder, snapshot.PluginsDirectory);
        extensionsBlocked.Text = snapshot.Blocked;
        extensionsBlocked.IsVisible = snapshot.Blocked.Length > 0;
        var key = string.Join('\n', snapshot.Items.Select(item => $"{item.Id}|{item.Kind}|{item.Scope}|{item.Version}|{item.Enabled}|{item.CanToggle}|{item.CanRemove}|{item.Linked}|{item.Shadowed}|{item.Path}"))
            + "\n" + snapshot.Profile + "|" + snapshot.Blocked + "|" + changing;
        if (key != extensionsKey)
        {
            extensionsKey = key;
            AgentCapabilities.Fill(extensionSections, ExtensionPrefix,
                Section("Plugins", snapshot.Items.Where(item => item.Kind is OmpExtensionKinds.Plugin or OmpExtensionKinds.Marketplace)),
                Section("Extension files", snapshot.Items.Where(item => item.Kind is OmpExtensionKinds.File or OmpExtensionKinds.Setting)));
            HideNothing();
        }
        extensionStatus.SetChanging(changing);
    }

    private void HideNothing()
    {
        foreach (var line in extensionSections.Children.Where(child => child.Name == ExtensionPrefix + "Nothing")) line.IsVisible = !skills.Any;
    }

    private async Task AddSkillAsync()
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var workspace = WorkspaceId;
        if (await AgentSkillDialog.ShowAsync(context, owner, workspace, OmpManifest.Id) && workspace == WorkspaceId) skills.Refresh();
    }

    private StackPanel? Section(string title, IEnumerable<OmpExtensionItem> items) => AgentCapabilities.Section(title, items.Select(Capability), ExtensionPrefix);

    private AgentCapabilityItem Capability(OmpExtensionItem item)
    {
        var idle = !changing && extensions is { Blocked.Length: 0 };
        var file = item.Kind == OmpExtensionKinds.File;
        var detail = item.Description;
        if (item.Kind == OmpExtensionKinds.Plugin && item.Scope == "project") detail = Join(detail, "Installed in the project; change it with omp in that project.");
        if (file && !item.CanRemove) detail = Join(detail, "A folder; remove it yourself if you no longer want it.");
        return new AgentCapabilityItem
        {
            Id = item.Id,
            Name = item.Name,
            Version = item.Version,
            Scope = item.Scope,
            Enabled = item.Enabled,
            Chips = [.. item.Shadowed ? new[] { ("shadowed", "OmpExtensionShadowed") } : [], .. item.Linked ? new[] { ("link", "OmpExtensionLinked") } : []],
            Path = item.Path,
            // A script file opens in the editor; a folder or a package path is shown as text.
            OpenPath = file && (item.Path.EndsWith(".ts", StringComparison.Ordinal) || item.Path.EndsWith(".js", StringComparison.Ordinal)) ? path => OpenFile(context, path) : null,
            Description = detail,
            Toggle = item.CanToggle
                ? (AgentCapabilities.ToggleLabel(item.Enabled), () => Change(item.Enabled ? OmpExtensionActions.Disable : OmpExtensionActions.Enable, item.Id, item.Enabled ? $"Turning off {item.Name}…" : $"Turning on {item.Name}…"), idle)
                : null,
            Remove = item.CanRemove ? (file ? "Delete…" : "Uninstall…", () => _ = RemoveAsync(item), file ? !changing : idle) : null
        };

        static string Join(string first, string second) => first.Length > 0 ? first + " " + second : second;
    }

    private void ShowResult(string text, bool ok) => extensionStatus.Show(text, ok);

    // The add dialog, then the confirmation that names what runs; both can be left without a change.
    private async Task InstallAsync()
    {
        if (changing || extensions is not { } shown || TopLevel.GetTopLevel(this) is not Window owner) return;
        var workspace = WorkspaceId;
        if (await AgentInstallDialog.ShowAsync(owner, InstallWords, typedSource, SourceProblem) is not { } source) return;
        typedSource = source;
        var confirmed = await AgentConfirm.ShowAsync(owner, "Install this omp plugin?",
            "omp downloads the plugin, or links the folder, and runs its code on this computer: Bun's package manager installs it, then omp loads its extensions to check them. Install only plugins you trust.",
            [("Source", source), ("Runs", CommandLine(shown.Profile, OmpExtensionActions.Install, source)), ("Profile", ProfileWords(shown.Profile)), ("Plugins folder", shown.PluginsDirectory)],
            "Install", "OmpInstallDialog");
        if (confirmed && workspace == WorkspaceId) Change(OmpExtensionActions.Install, source, $"Installing {source}…");
    }

    private static string? SourceProblem(string source) => OmpExtensionSources.Valid(source) ? null
        : source.Length == 0 ? "Type where the plugin comes from first."
        : "omp would read this as an option or cannot take it as one word. Type an npm package, github:user/repo, a git URL, name@marketplace or a folder path.";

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
                extensionStatus.SetChanging(false);
                if (result.Ok && action == OmpExtensionActions.Install) typedSource = "";
                if (owner != WorkspaceId) { if (extensions is { } other) ShowExtensions(other); return; }
                ShowResult(result.Ok && action is OmpExtensionActions.Install or OmpExtensionActions.Uninstall
                    ? result.Output + "\nStart a new omp session to load the change." : result.Output, result.Ok);
                ShowExtensions(result.Snapshot ?? extensions ?? shown);
            });
        });
    }
}