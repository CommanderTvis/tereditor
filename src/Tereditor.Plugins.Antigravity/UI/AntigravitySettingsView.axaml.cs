using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;

using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Antigravity.UI;

/// <summary>
/// Settings › Google Antigravity: the presentation first (Antigravity takes no Model source from tereditor), then the shared ACP chat
/// settings, then the terminal settings.
/// </summary>
internal sealed partial class AntigravitySettingsView : StackPanel
{
    private readonly IPluginUIContext context;
    private readonly Func<AntigravityStatus?> status;
    private readonly TextBlock version, note, extras;
    private readonly ContentControl install;
    private readonly StackPanel chatSection, chatHost;
    private readonly PresentationChoice presentation;
    private readonly TextBox command, model;
    private readonly EffortPicker effort;
    private readonly ComboBox mode;
    private readonly TextBlock modeNote;
    private readonly CheckBox mcp;
    private Control? chatView;
    private IDisposable? subscription;

    /// <param name="status">The plugin's last read of the program's state.</param>
    /// <param name="watch">Adds a listener for a new state.</param>
    /// <param name="unwatch">Removes it.</param>
    /// <param name="read">Reads the state again.</param>
    internal AntigravitySettingsView(IPluginUIContext context, Func<AntigravityStatus?> status, Action<Action> watch, Action<Action> unwatch, Action read)
    {
        this.context = context;
        this.status = status;
        Styles.Add(new AgentSettingsStyles());
        AvaloniaXamlLoader.Load(this);
        version = this.FindControl<TextBlock>("AntigravityVersion")!;
        note = this.FindControl<TextBlock>("AntigravityPresentationNote")!;
        extras = this.FindControl<TextBlock>("AntigravityExtras")!;
        install = this.FindControl<ContentControl>("AntigravityInstall")!;
        chatSection = this.FindControl<StackPanel>("AntigravityChatSection")!;
        chatHost = this.FindControl<StackPanel>("AntigravityChatHost")!;
        command = this.FindControl<TextBox>("AntigravityCommand")!;
        model = this.FindControl<TextBox>("AntigravityModel")!;
        effort = this.FindControl<EffortPicker>("AntigravityEffort")!;
        mode = this.FindControl<ComboBox>("AntigravityPermissionMode")!;
        modeNote = this.FindControl<TextBlock>("AntigravityPermissionModeNote")!;
        mcp = this.FindControl<CheckBox>("AntigravityMcp")!;
        install.Content = Ui.WebLink("Install from antigravity.google", () => TopLevel.GetTopLevel(this)?.Launcher.LaunchUriAsync(new Uri(AntigravityLaunch.InstallUrl)));
        presentation = new PresentationChoice(this.FindControl<OptionCards>("AntigravityPresentation")!, "Use the chat view with history, attachments and the agent's own pickers, over ACP.");
        presentation.Chosen += chat => Save(settings => settings with { Presentation = chat ? AntigravityPresentations.Chat : AntigravityPresentations.Terminal });
        effort.SetLevels([new("", "Default", "Use Antigravity's own setting."), .. AntigravityLaunch.Efforts.Select(level => new EffortLevel(level, level))], null);
        effort.Chosen += level => Save(settings => settings with { Effort = level });
        mode.Items.Add(new ComboBoxItem { Name = "AntigravityPermissionMode_default", Content = "Antigravity's default", Tag = "" });
        foreach (var (id, label) in AntigravityLaunch.PermissionModes)
        {
            var item = new ComboBoxItem { Name = "AntigravityPermissionMode_" + id, Content = label, Tag = id };
            if (id == AcpPermissions.Bypass) item.Foreground = Ui.Danger;
            mode.Items.Add(item);
        }
        mode.SelectionChanged += (_, _) => { if (mode.SelectedItem is ComboBoxItem { Tag: string id }) Save(settings => settings with { Mode = id }); };
        mcp.Click += (_, _) => Save(settings => settings with { Mcp = mcp.IsChecked == true });
        Bind(command, settings => settings.Command, (settings, value) => settings with { Command = value }, AntigravityLaunch.Program);
        Bind(model, settings => settings.Model, (settings, value) => settings with { Model = value }, "");
        EnsureChatView();
        Show();
        AttachedToVisualTree += (_, _) =>
        {
            EnsureChatView();
            Show();
            watch(Show);
            AgentChats.Changed += OnChatsChanged;
            subscription ??= context.OnSettings<AntigravitySettings>(_ => Show());
            read();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            unwatch(Show);
            AgentChats.Changed -= OnChatsChanged;
            subscription?.Dispose();
            subscription = null;
        };
    }

    private void OnChatsChanged()
    {
        EnsureChatView();
        Show();
    }

    private void EnsureChatView()
    {
        if (chatView is null && AgentChats.CreateSettings(AntigravityManifest.Id) is { } created)
        {
            chatView = created;
            chatHost.Children.Add(created);
        }
        chatSection.IsVisible = chatView is { IsVisible: true };
    }

    private void Show()
    {
        var settings = context.Settings<AntigravitySettings>();
        var state = status();
        presentation.Show(!settings.InTerminal);
        note.Text = settings.InTerminal || AgentChats.Find(AntigravityManifest.Id) is not null ? "" : "No Antigravity agent is set up for chats yet. Install or enable it under Chat below.";
        note.IsVisible = note.Text.Length > 0;
        if (!command.IsKeyboardFocusWithin) command.Text = settings.Command;
        if (!model.IsKeyboardFocusWithin) model.Text = settings.Model;
        effort.Show(settings.Effort);
        // A value agy has no mode for starts no flag, so it shows as the default.
        mode.SelectedItem = mode.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, settings.Mode)) ?? mode.Items[0];
        var dangerous = settings.Mode == AcpPermissions.Bypass;
        modeNote.Text = dangerous ? "Sessions skip all permission checks. Use this only in a sandbox with no internet access."
            : "Applies to new terminals. The start button's right-click menu overrides it for one run.";
        if (dangerous) modeNote.Foreground = Ui.Danger;
        else modeNote.ClearValue(TextBlock.ForegroundProperty);
        mcp.IsChecked = settings.Mcp;
        version.Text = state switch
        {
            null => "",
            { Installed: true, Version: { } found } => $"{state.Command} {found}",
            { Installed: true } => state.Command + " is installed.",
            _ => $"The Antigravity CLI is not installed: {state.Detail}"
        };
        version.IsVisible = version.Text.Length > 0;
        install.IsVisible = state is { Installed: false };
        extras.Text = state is not { Installed: true, Extras: false } ? ""
            : context.Host().HostPlatform == HostPlatform.Windows ? "On Windows, terminal sessions get no tools, instructions or editor selection from tereditor, and report no status."
            : $"This version of agy is too old for tereditor's tools and status. They need {AntigravityLaunch.ExtrasVersion} or later. Run agy update in a terminal.";
        extras.IsVisible = extras.Text.Length > 0;
    }

#pragma warning disable TDT001 // A settings control saves; nothing awaits it, and it handles its own failures.
    private async void Save(Func<AntigravitySettings, AntigravitySettings> change)
#pragma warning restore TDT001
    {
        var next = change(context.Settings<AntigravitySettings>());
        if (next == context.Settings<AntigravitySettings>()) return;
        try { await context.UpdateSettingsAsync(next); }
        catch (Exception) { context.Notify(PluginNotificationKind.Error, "Couldn't change the Antigravity setting"); }
    }

    // A text box saves when it loses the focus and on Enter; a blank value saves as the fallback.
    private void Bind(TextBox box, Func<AntigravitySettings, string> current, Func<AntigravitySettings, string, AntigravitySettings> write, string fallback)
    {
        void Commit()
        {
            var value = box.Text?.Trim() is { Length: > 0 } typed ? typed : fallback;
            if (value != current(context.Settings<AntigravitySettings>())) Save(settings => write(settings, value));
        }
        box.LostFocus += (_, _) => Commit();
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); e.Handled = true; } };
    }
}