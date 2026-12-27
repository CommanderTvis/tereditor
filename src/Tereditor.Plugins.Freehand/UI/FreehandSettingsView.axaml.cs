using Avalonia.Controls;
using Avalonia.Markup.Xaml;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Freehand.UI;

/// <summary>Settings › Freehand: the Model source first, where Freehand comes from (the pinned copy tereditor downloads with uv, or the command), and the model.</summary>
internal sealed partial class FreehandSettingsView : AgentSettingsPage<FreehandSettings, FreehandNoParams, FreehandStatus>
{
    private readonly TextBox model;
    private readonly TextBlock unavailable;

    internal FreehandSettingsView(IPluginUIContext context, Func<FreehandStatus?> status, Action<FreehandStatus> update) : base(context, "Freehand", FreehandContract.Status, status, update)
    {
        AvaloniaXamlLoader.Load(this);
        this.FindControl<StackPanel>("ModelSourceHost")!.Children.Add(UiSlots.ModelSourceView(context, FreehandManifest.Id));
        model = this.FindControl<TextBox>("FreehandModel")!;
        unavailable = this.FindControl<TextBlock>("FreehandUnavailable")!;
        if (FreehandLaunch.Unsupported(context.Host().HostPlatform == HostPlatform.Windows) is { } reason)
        {
            unavailable.Text = reason;
            unavailable.IsVisible = true;
        }
        BindText(model, () => model.Text, settings => settings.Model, (settings, value) => settings with { Model = value });
        Start(
        [
            new OptionCard(FreehandSources.Managed, "Managed, pinned", $"Run Freehand {FreehandLaunch.PinnedVersion} that tereditor downloads with uv from Runtimes."),
            new OptionCard(FreehandSources.System, "System command", "Run the freehand on your PATH.")
        ], "Launch command", "Freehand launch command", FreehandContract.Install, FreehandContract.CancelInstall, FreehandContract.Remove);
    }

    protected override string DownloadStarting => "Looking for uv…";

    protected override AgentDownload Download(FreehandStatus state) => new(state.Installing, state.Progress, state.Error, state.PinnedVersion, state.ManagedVersion);

    protected override FreehandStatus Starting(FreehandStatus? state, string progress) =>
        (state ?? new FreehandStatus(false, "") { Source = FreehandSources.Managed }) with { Installing = true, Progress = progress, Error = "" };

    protected override string ShownSource(FreehandSettings settings) => settings.Source == FreehandSources.Managed ? FreehandSources.Managed : FreehandSources.System;

    protected override (string Source, string Command) Saved(FreehandSettings settings) => (settings.Source, settings.Command);

    protected override FreehandSettings With(FreehandSettings settings, string? source = null, string? command = null) =>
        settings with { Source = source ?? settings.Source, Command = command ?? settings.Command };

    protected override string SourceNote => Status is { Usable: false, Detail.Length: > 0 } state ? state.Detail : "";

    protected override void Render(FreehandSettings settings)
    {
        // The user's own freehand signs in to ~/.freehand, which tereditor's sessions never read, so the hint names the whole command.
        this.FindControl<SelectableTextBlock>("FreehandSignIn")!.Text = "Choose a Model source below, or sign in once. A sign-in of your own Freehand does not count here. "
            + (Status is { Usable: true, LaunchCommand: { Length: > 0 } program } ? $"Run this in a terminal: {FreehandLaunch.ShellQuote(program)} login" : "The command to run shows here when Freehand can start.");
        if (!model.IsKeyboardFocusWithin) model.Text = settings.Model;
    }
}