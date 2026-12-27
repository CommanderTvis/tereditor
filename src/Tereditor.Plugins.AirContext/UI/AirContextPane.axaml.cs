using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.AirContext.UI;

/// <summary>
/// Air Context's two sections of the Code Intelligence pages. The account section (Settings) holds what is global to
/// the JetBrains login: terms and download, sign-in and sign-out. The workspace section (the language servers pane)
/// holds what belongs to one workspace: enablement and the indexing state. The CLI has no way to ask which account is signed in, so none is named.
/// </summary>
internal sealed partial class AirContextPane : UserControl
{
    /// <summary>How often a pane waiting for a sign-in terminal probes the CLI; the checks shorten it.</summary>
    internal static TimeSpan SignInPollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Check hook: called on the thread that runs each plugin request, so a check can prove none runs on the UI thread.</summary>
    internal static Action? RequestObserver { get; set; }

    /// <summary>Runs a plugin request off the UI thread: an embedded host runs the handler on the caller's thread until its first real async step.</summary>
    internal static async Task<TResult> Request<TParams, TResult>(IPluginUIContext context, PluginMethod<TParams, TResult> method, TParams parameters, CancellationToken token) =>
        await Task.Run(async () => { RequestObserver?.Invoke(); return await context.RequestAsync(method, parameters, token); }, token);

    private readonly IPluginUIContext context;
    private readonly bool account;
    private bool refreshing;
    private bool checking;
    private bool signInExpired;
    private Task? expiredWatch;
    private CancellationTokenSource? signInCancel;
    private DateTime lastProbe;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly string workspace;
    private CancellationTokenSource? lifetime;
    private IDisposable? subscription;
    private ConsentWindow? consentWindow;
    private bool checkingConsent;
    private bool contextBusy;
    private ContextOutcome? contextFailure;
    // What the account section last heard: the download's state, and whether the current terms still wait for the user.
    private string installation = "";
    private bool needsTerms;

    internal AirContextPane(IPluginUIContext context, string workspace, bool account)
    {
        this.context = context; this.workspace = workspace; this.account = account;
        AvaloniaXamlLoader.Load(this);
        Name = account ? "AirContextAccount" : "AirContextPane";
        this.FindControl<StackPanel>("AccountPart")!.IsVisible = account;
        this.FindControl<StackPanel>("WorkspacePart")!.IsVisible = !account;
        this.FindControl<TextBlock>("ContextBlurb")!.Text = account
            ? "Semantic code discovery through the JetBrains Context CLI. The CLI and its JetBrains login are shared by every workspace."
            : "Semantic code discovery for this project. Indexing happens in the cloud and covers every workspace of the project.";
        timer.Tick += async (_, _) => { if (IsEffectivelyVisible) await RefreshAsync(false); };
        AttachedToVisualTree += (_, _) =>
        {
            lifetime = new();
            Subscribe();
            timer.Start();
            _ = RefreshAsync(true);
        };
        GotFocus += (_, _) => { if (account && DateTime.UtcNow - lastProbe > TimeSpan.FromSeconds(15)) _ = CheckAccountAsync(); };
        DetachedFromVisualTree += (_, _) =>
        {
            timer.Stop(); subscription?.Dispose(); subscription = null;
            consentWindow?.Close();
            lifetime?.Cancel(); lifetime?.Dispose(); lifetime = null;
        };
    }

    // The account section probes the CLI only when asked, on opening and on focus; the workspace section reads the host's cached state.
    private async Task RefreshAsync(bool probe)
    {
        if (account) { await RefreshConsentAsync(); if (probe) await CheckAccountAsync(); }
        else await RefreshWorkspaceAsync();
    }

    /// <summary>Replaces the platform launcher so a check can see which page a click opens.</summary>
    internal static Func<Uri, Task>? LaunchOverride { get; set; }

    /// <summary>Opens the "What is Air Context?" page in the platform's browser; the launcher call is asynchronous and never blocks the UI thread.</summary>
    internal static async Task OpenAboutAsync(Control from)
    {
        if (LaunchOverride is { } launch) { await launch(new Uri(AirContextContract.AboutUrl)); return; }
        if (TopLevel.GetTopLevel(from) is { } top)
            try { await top.Launcher.LaunchUriAsync(new Uri(AirContextContract.AboutUrl)); } catch (Exception) { }
    }

    private async void ContextAboutClicked(object? sender, RoutedEventArgs e) => await OpenAboutAsync(this);
    private void ContextRefreshClicked(object? sender, RoutedEventArgs e) => _ = RefreshAsync(true);
    private void ContextOpenSettingsClicked(object? sender, RoutedEventArgs e) => context.OpenSettings(UiPages.CodeIntelligence);

    private void ApplyAccount(ContextOutcome result)
    {
        if (result.State == "requiresAcceptance") needsTerms = true;
        else if (result.State is "idle" or "ready" or "requiresLogin" or "requiresDownload") needsTerms = false;
        var state = this.FindControl<TextBlock>("AccountState")!;
        state.Text = needsTerms ? installation == "downloaded" ? "Review the current terms to continue." : "Review the terms and download the CLI first."
            : result.SignedIn switch { true => "Signed in to JetBrains.", false => result.State == "requiresLogin" && result.Detail.Contains("expired", StringComparison.Ordinal) ? "Your JetBrains sign-in has expired. Sign in again to index and search." : "Not signed in. Sign in to index and search.", _ => result.State == "requiresDownload" ? "Download the CLI first." : "Sign-in status not checked yet." };
        state.Foreground = needsTerms || result.SignedIn == false ? Ui.Warning : Ui.Muted;
        LabelSetup();
        this.FindControl<Button>("ContextLogin")!.IsVisible = result.SignedIn != true;
        this.FindControl<Button>("ContextLogin")!.IsEnabled = !contextBusy;
        this.FindControl<Button>("ContextLogout")!.IsVisible = result.SignedIn == true;
        this.FindControl<Button>("ContextLogout")!.IsEnabled = !contextBusy;
        signInExpired = result.State == "requiresLogin" && result.SignedIn != true;
        this.FindControl<Button>("ContextSignIn")!.IsVisible = signInExpired;
        this.FindControl<Button>("ContextSignIn")!.IsEnabled = !contextBusy;
        // While this section shows the sign-in as missing or expired, its status is read again so a sign-in made elsewhere shows up on its own.
        if (signInExpired && IsEffectivelyVisible && expiredWatch is not { IsCompleted: false } && lifetime is { } current) expiredWatch = WatchExpiredAsync(current.Token);
    }

    // Bounded: the status is read every SignInPollInterval for up to a few minutes, and only while this section is visible and still expired.
    private async Task WatchExpiredAsync(CancellationToken token)
    {
        try
        {
            for (var attempt = 0; attempt < 60 && !token.IsCancellationRequested; attempt++)
            {
                await Task.Delay(SignInPollInterval, token);
                if (!IsEffectivelyVisible || !signInExpired) return;
                if (!contextBusy) await CheckAccountAsync();
            }
        }
        catch (OperationCanceledException) { }
    }

    private void SetSigningIn(bool running)
    {
        foreach (var name in new[] { "ContextSignIn", "ContextSignInWorkspace" }) this.FindControl<Button>(name)!.IsEnabled = !running;
        foreach (var name in new[] { "ContextSignInCancel", "ContextSignInCancelWorkspace" }) this.FindControl<Button>(name)!.IsVisible = running;
    }

    private void ShowSignInOutput(string text)
    {
        var output = this.FindControl<TextBlock>("SignInOutput")!;
        output.Text = text;
        output.IsVisible = text.Length > 0;
    }

    private async Task CheckAccountAsync()
    {
        if (checking || contextBusy || lifetime is not { } current) return;
        checking = true; lastProbe = DateTime.UtcNow;
        try
        {
            var result = await Request(context, AirContextContract.Workspace, new(workspace, "check"), current.Token);
            // A sign-in or sign-out started meanwhile owns the text.
            if (lifetime == current && !current.IsCancellationRequested && !contextBusy) ApplyAccount(result);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception error) { if (lifetime == current && !contextBusy) this.FindControl<TextBlock>("AccountState")!.Text = error.Message; }
        finally { checking = false; }
    }

    // After the sign-in terminal opens: probe at a modest rate until the CLI accepts the login or the tab closes.
    private async Task WatchSignInAsync(string tabKey, CancellationToken token)
    {
        try
        {
            for (var attempt = 0; attempt < 60 && !token.IsCancellationRequested; attempt++)
            {
                await Task.Delay(SignInPollInterval, token);
                await CheckAccountAsync();
                if (this.FindControl<Button>("ContextLogout")!.IsVisible) return;
                if (context.Host().Terminals.GetValueOrDefault(workspace)?.All(tab => tab.TabKey != tabKey) != false) { await CheckAccountAsync(); return; }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async void ContextLogoutClicked(object? sender, RoutedEventArgs e) => await RunAsync("logout");

    // Enabling in another window or client reaches this pane through the plugin's channel.
    private void Subscribe() =>
        subscription = context.Subscribe(AirContextContract.Changed, outcome =>
        {
            if (outcome.WorkspaceId != workspace || contextBusy) return;
            // A published state replaces a remembered refusal, such as terms the user accepted elsewhere.
            if (outcome.State != "requiresAcceptance") contextFailure = null;
            ApplyWorkspace(outcome);
        }, new ContextCall(workspace));

    private void ApplyConsent(ContextConsentResult result)
    {
        installation = result.State;
        LabelSetup();
        var button = this.FindControl<Button>("ContextSetup")!;
        ToolTip.SetTip(button, result.Detail);
        button.IsEnabled = consentWindow is null;
    }

    private void LabelSetup() => this.FindControl<Button>("ContextSetup")!.Content =
        installation == "downloaded" ? needsTerms ? "Review terms…" : "View installation…"
        : installation == "repair" ? "Repair Context CLI…" : "Review terms and download…";

    private async Task RefreshConsentAsync()
    {
        if (checkingConsent || lifetime is not { } current || consentWindow is not null) return;
        checkingConsent = true;
        try
        {
            var result = await Request(context, AirContextContract.Consent, new("status"), current.Token);
            if (lifetime == current && !current.IsCancellationRequested && consentWindow is null) ApplyConsent(result);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception error) { if (lifetime == current) ToolTip.SetTip(this.FindControl<Button>("ContextSetup")!, error.Message); }
        finally { checkingConsent = false; }
    }

    private void ContextSetupClicked(object? sender, RoutedEventArgs e)
    {
        if (consentWindow is not null || TopLevel.GetTopLevel(this) is not Window owner) return;
        consentWindow = new ConsentWindow(context);
        var blocked = needsTerms;
        consentWindow.Updated += result =>
        {
            if (result.AcceptedAtUtc.Length > 0) needsTerms = false;
            ApplyConsent(result);
            if (result.State == "downloaded" && contextFailure?.State is "requiresAcceptance" or "requiresDownload") contextFailure = null;
        };
        this.FindControl<Button>("ContextSetup")!.IsEnabled = false;
        consentWindow.Closed += async (_, _) =>
        {
            consentWindow = null;
            this.FindControl<Button>("ContextSetup")!.IsEnabled = true;
            await RefreshConsentAsync();
            await RefreshWorkspaceAsync();
            // The terms stopped the last sign-in probe; ask again now that they are accepted.
            if (account && blocked && !needsTerms) await CheckAccountAsync();
        };
        consentWindow.Show(owner);
    }

    private void ApplyWorkspace(ContextOutcome result)
    {
        if (account) { ApplyAccount(result); return; }
        this.FindControl<CheckBox>("ContextEnabled")!.IsChecked = result.Enabled;
        this.FindControl<StackPanel>("SignInNotice")!.IsVisible = result.Enabled && (result.SignedIn == false || result.State == "requiresLogin");
        var label = result.State switch
        {
            "requiresLogin" => "Sign in required",
            "requiresAcceptance" => "Review terms to continue",
            "requiresDownload" => "Download the CLI to continue",
            "indexing" => "Indexing",
            "ready" => "Ready",
            "idle" => "Ready to index",
            "stopped" => "Stopped",
            "disabled" => "Not enabled",
            "login" => "Sign in",
            "error" => "Something went wrong",
            _ => "Unavailable"
        };
        var state = this.FindControl<TextBlock>("ContextState")!;
        state.Text = result.Detail.Length > 0 ? label + " · " + result.Detail : label;
        state.Foreground = result.State is "error" or "requiresAcceptance" or "requiresDownload" ? Ui.Danger : result.State == "requiresLogin" ? Ui.Warning : Ui.Muted;
        state.IsVisible = result.Enabled || result.State is not "disabled";
        var review = this.FindControl<Button>("ContextReviewTerms")!;
        review.IsVisible = result.State is "requiresAcceptance" or "requiresDownload";
        review.Content = result.State == "requiresDownload" ? "Download CLI…" : "Review terms…";
        this.FindControl<CheckBox>("ContextEnabled")!.IsEnabled = !contextBusy;
        this.FindControl<Button>("ContextSignInWorkspace")!.IsEnabled = !contextBusy;
    }

    private async Task RefreshWorkspaceAsync()
    {
        // A tick does not start a second read while one is in flight.
        if (contextBusy || refreshing || lifetime is not { } current) return;
        var target = workspace;
        refreshing = true;
        try
        {
            var result = await Request(context, AirContextContract.Workspace, new(target), current.Token);
            if (lifetime == current && !current.IsCancellationRequested && !contextBusy && target == workspace)
                ApplyWorkspace(contextFailure is { } failure && result.State is "disabled" or "idle"
                    ? failure with { Enabled = result.Enabled } : result);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception error) { if (lifetime == current) this.FindControl<TextBlock>(account ? "AccountState" : "ContextState")!.Text = error.Message; }
        finally { refreshing = false; }
    }

    private async void ContextEnableClicked(object? sender, RoutedEventArgs e)
    {
        if (contextBusy || lifetime is not { } current || TopLevel.GetTopLevel(this) is not Window owner) return;
        var enable = this.FindControl<CheckBox>("ContextEnabled")!.IsChecked == true;
        contextBusy = true;
        try
        {
            if (enable && !await ConfirmAsync(owner, current.Token))
            { this.FindControl<CheckBox>("ContextEnabled")!.IsChecked = false; return; }
            var result = await Request(context, AirContextContract.Workspace, new(workspace, enable ? "enable" : "disable"), current.Token);
            if (lifetime != current || current.IsCancellationRequested) return;
            contextFailure = result.State is "error" or "requiresAcceptance" or "unavailable" ? result : null;
            ApplyWorkspace(result);
            if (result.State == "requiresAcceptance") ContextSetupClicked(sender, e);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception error) { if (lifetime == current) this.FindControl<TextBlock>(account ? "AccountState" : "ContextState")!.Text = error.Message; }
        finally { contextBusy = false; if (lifetime == current) await RefreshWorkspaceAsync(); }
    }

    private static async Task<bool> ConfirmAsync(Window owner, CancellationToken dismiss)
    {
        var window = DialogWindow.Create("Enable Air Context for this project?", 520);
        window.FindControl<StackPanel>("DialogFields")!.IsVisible = false;
        var text = window.FindControl<TextBlock>("DialogExplanation")!;
        text.Text = "Indexing sends the source chunks, paths and revision metadata of this project's workspaces to JetBrains, including workspaces created later. tereditor will index automatically when you launch a tereditor agent. It uses the CLI's existing JetBrains login and index cache, but never installs global agent hooks or configuration and never stops an outside watcher. Disabling it in any workspace's pane disables the project.";
        text.IsVisible = true;
        var actions = window.FindControl<StackPanel>("DialogActions")!;
        var cancel = Ui.Button("Cancel", () => window.Close(false));
        actions.Children.Add(cancel);
        var confirm = Ui.Button("Enable for this project", () => window.Close(true));
        confirm.Classes.Add("primary");
        confirm.Name = "EnableContextConfirm";
        actions.Children.Add(confirm);
        window.Opened += (_, _) => cancel.Focus();
        using var dismissal = dismiss.Register(() => window.Close(false));
        return await window.ShowDialog<bool>(owner);
    }

    private async Task RunAsync(string operation)
    {
        if (contextBusy || lifetime is not { } current) return;
        contextBusy = true;
        try
        {
            var result = await Request(context, AirContextContract.Workspace, new(workspace, operation), current.Token);
            if (lifetime != current || current.IsCancellationRequested) return;
            contextFailure = result.State is "error" or "requiresAcceptance" or "unavailable" ? result : null;
            if (account) { if (result.State != "login") ApplyAccount(result); }
            else ApplyWorkspace(result);
            if (operation == "login" && result.State == "login" && result.Command.Length > 0)
            {
                var tab = await context.OpenTerminalAsync(workspace, new TerminalOpenOptions { Command = result.Command, TabKey = "air-context-sign-in" });
                _ = WatchSignInAsync(tab, current.Token);
            }
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception error) { if (lifetime == current) this.FindControl<TextBlock>(account ? "AccountState" : "ContextState")!.Text = error.Message; }
        finally { contextBusy = false; if (lifetime == current) await RefreshWorkspaceAsync(); }
    }

    private async void ContextLoginClicked(object? sender, RoutedEventArgs e) => await RunAsync("login");

    private async void ContextSignInClicked(object? sender, RoutedEventArgs e) => await SignInAsync();
    private void ContextSignInCancelClicked(object? sender, RoutedEventArgs e) => signInCancel?.Cancel();

    // Runs the CLI's own sign-in on the host (off the UI thread, cancelable, bounded by the host), shows its last line or its error,
    // then reads the status again so the expired text goes away by itself.
    private async Task SignInAsync()
    {
        if (contextBusy || lifetime is not { } current) return;
        contextBusy = true;
        using var run = CancellationTokenSource.CreateLinkedTokenSource(current.Token);
        signInCancel = run;
        this.FindControl<TextBlock>(account ? "AccountState" : "ContextState")!.Text = "Signing in to JetBrains…";
        SetSigningIn(true);
        try
        {
            var result = await Request(context, AirContextContract.Workspace, new(workspace, "signin"), run.Token);
            if (lifetime != current || current.IsCancellationRequested) return;
            if (account) { ApplyAccount(result); ShowSignInOutput(result.Detail); }
            else ApplyWorkspace(result);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (OperationCanceledException) { if (lifetime == current) { ShowSignInOutput("Sign-in canceled."); } }
        catch (Exception error) { if (lifetime == current) { if (account) ShowSignInOutput(error.Message); else this.FindControl<TextBlock>("ContextState")!.Text = error.Message; } }
        finally
        {
            signInCancel = null; contextBusy = false;
            if (lifetime == current)
            {
                SetSigningIn(false);
                if (account) await CheckAccountAsync(); else await RefreshWorkspaceAsync();
            }
        }
    }
}