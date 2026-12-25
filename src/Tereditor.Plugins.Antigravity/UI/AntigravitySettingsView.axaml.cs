using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Antigravity.UI;

/// <summary>
/// Settings › Google Antigravity: the presentation first (Antigravity takes no Model source from tereditor), then what a terminal start runs. The
/// chat's own launch settings are ACP's.
/// </summary>
internal sealed partial class AntigravitySettingsView : StackPanel
{
    private readonly IPluginUIContext context;
    private readonly Func<AntigravityStatus?> status;
    private readonly TextBlock version, note, extras;
    private readonly ContentControl install;
    private readonly PresentationChoice presentation;
    private readonly TextBox command, model;
    private readonly EffortPicker effort, mode;
    private readonly CheckBox mcp;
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
        command = this.FindControl<TextBox>("AntigravityCommand")!;
        model = this.FindControl<TextBox>("AntigravityModel")!;
        effort = this.FindControl<EffortPicker>("AntigravityEffort")!;
        mode = this.FindControl<EffortPicker>("AntigravityMode")!;
        mcp = this.FindControl<CheckBox>("AntigravityMcp")!;
        install.Content = Ui.WebLink("Install from antigravity.google", () => TopLevel.GetTopLevel(this)?.Launcher.LaunchUriAsync(new Uri(AntigravityLaunch.InstallUrl)));
        presentation = new PresentationChoice(this.FindControl<OptionCards>("AntigravityPresentation")!, "Use the chat view with history, attachments and the agent's own pickers, over ACP.");
        presentation.Chosen += chat => Save(settings => settings with { Presentation = chat ? AntigravityPresentations.Chat : AntigravityPresentations.Terminal });
        effort.SetLevels([new("", "Default", "Use Antigravity's own setting."), .. AntigravityLaunch.Efforts.Select(level => new EffortLevel(level, level))], null);
        effort.Chosen += level => Save(settings => settings with { Effort = level });
        mode.SetLevels([new("", "Default", "Use Antigravity's own setting."), .. AntigravityLaunch.Modes.Select(name => new EffortLevel(name, name))], null);
        mode.Chosen += name => Save(settings => settings with { Mode = name });
        mcp.Click += (_, _) => Save(settings => settings with { Mcp = mcp.IsChecked == true });
        Bind(command, settings => settings.Command, (settings, value) => settings with { Command = value }, AntigravityLaunch.Program);
        Bind(model, settings => settings.Model, (settings, value) => settings with { Model = value }, "");
        Show();
        AttachedToVisualTree += (_, _) =>
        {
            Show();
            watch(Show);
            AgentChats.Changed += Show;
            subscription ??= context.OnSettings<AntigravitySettings>(_ => Show());
            read();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            unwatch(Show);
            AgentChats.Changed -= Show;
            subscription?.Dispose();
            subscription = null;
        };
    }

    private void Show()
    {
        var settings = context.Settings<AntigravitySettings>();
        var state = status();
        presentation.Show(!settings.InTerminal);
        note.Text = settings.InTerminal || AgentChats.Find(AntigravityManifest.Id) is not null ? "" : "No Antigravity agent is set up for chats yet. Add Google Antigravity in Settings › ACP.";
        note.IsVisible = note.Text.Length > 0;
        if (!command.IsKeyboardFocusWithin) command.Text = settings.Command;
        if (!model.IsKeyboardFocusWithin) model.Text = settings.Model;
        effort.Show(settings.Effort);
        mode.Show(settings.Mode);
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
