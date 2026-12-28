using Avalonia.Controls;
using Avalonia.Markup.Xaml;

using Tereditor.Plugins.Api;
using Tereditor.UI.Plugins;

using Origin = Tereditor.Plugins.Api.PluginOrigin;
using Status = Tereditor.Plugins.Api.PluginStatus;

namespace Tereditor.UI.Panels;

/// <summary>
/// One roster entry on Settings › Plugins, kept per plugin id for the page's life: a roster change updates it in place
/// and raises <see cref="Changed"/>, so the list never replaces an item and its realized card is redrawn where it is.
/// </summary>
internal sealed class PluginCardModel(PluginRosterEntry entry, IReadOnlyList<string> dependents, string signature, string? heading, string? locked = null, bool switchedOn = false)
{
    /// <summary>The category this card opens in the list, or null when the card follows another of the same category.</summary>
    internal string? Heading { get; private set; } = heading;
    internal PluginRosterEntry Entry { get; private set; } = entry;
    internal IReadOnlyList<string> Dependents { get; private set; } = dependents;
    internal string Signature { get; private set; } = signature;
    /// <summary>Why this client may not turn the plugin off, or null when it may.</summary>
    internal string? Locked { get; private set; } = locked;
    /// <summary>Whether the host state still has this refused plugin switched on.</summary>
    internal bool SwitchedOn { get; private set; } = switchedOn;
    /// <summary>Whether the card shows the plugin's latest log lines.</summary>
    internal bool LogShown { get; set; }
    internal event Action? Changed;

    internal void Update(PluginRosterEntry next, IReadOnlyList<string> nextDependents, string nextSignature, string? nextHeading, string? nextLocked = null, bool nextSwitchedOn = false)
    {
        Entry = next; Dependents = nextDependents; Heading = nextHeading; Locked = nextLocked; SwitchedOn = nextSwitchedOn;
        if (Signature == nextSignature) return;
        Signature = nextSignature;
        Changed?.Invoke();
    }
}

/// <summary>
/// A Settings › Plugins card. The list virtualizes, so one card is recycled across plugins: a new or changed model rewrites
/// its texts in place and swaps the icon only when the icon itself changes, so a refresh keeps focus and pointer.
/// </summary>
internal sealed partial class PluginCard : Border
{
    private readonly TextBlock label, version, originText, supportText, status, description, contributions, permissions, reason, dependents, category;
    private readonly Border support;
    private readonly ContentControl icon;
    private readonly Button retry, restart, review, log;
    private readonly ScrollViewer logView;
    private readonly SelectableTextBlock logText;
    private readonly Func<PluginRosterEntry, Task<IReadOnlyList<string>>> readLog;
    private readonly Switch toggle;
    private string? iconKey, drawn;

    internal PluginCard(Action<PluginRosterEntry> retryPlugin, Action<PluginRosterEntry> togglePlugin, Action<PluginRosterEntry> reviewPermissions, Func<PluginRosterEntry, Task<IReadOnlyList<string>>> readLog)
    {
        this.readLog = readLog;
        AvaloniaXamlLoader.Load(this);
        T Part<T>(string name) where T : Control => this.FindControl<T>(name)!;
        label = Part<TextBlock>("PluginLabel"); version = Part<TextBlock>("PluginVersion"); originText = Part<TextBlock>("PluginOriginText");
        status = Part<TextBlock>("PluginStatus"); description = Part<TextBlock>("PluginDescription"); contributions = Part<TextBlock>("PluginContributions");
        permissions = Part<TextBlock>("PluginPermissionList");
        reason = Part<TextBlock>("PluginReason"); dependents = Part<TextBlock>("PluginDependents");
        category = Part<TextBlock>("PluginCategory");
        support = Part<Border>("PluginSupport"); supportText = Part<TextBlock>("PluginSupportText");
        icon = Part<ContentControl>("PluginIcon"); toggle = Part<Switch>("PluginToggle");
        label.FontSize = Ui.FontSize;
        retry = Ui.Button("Retry", () => { if (Model is { } model) retryPlugin(model.Entry); });
        retry.Name = "PluginRetry";
        // An external plugin runs in a process of its own: Restart starts a new one, Log shows what it wrote lately.
        restart = Ui.Button("Restart", () => { if (Model is { } model) retryPlugin(model.Entry); });
        restart.Name = "PluginRestart";
        review = Ui.Button("Review permissions…", () => { if (Model is { } model) reviewPermissions(model.Entry); });
        review.Name = "PluginReview";
        log = Ui.Button("Log", () => _ = ToggleLog());
        log.Name = "PluginLogToggle";
        logView = Part<ScrollViewer>("PluginLogView");
        logText = Part<SelectableTextBlock>("PluginLog");
        var buttons = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(review); buttons.Children.Add(retry); buttons.Children.Add(restart); buttons.Children.Add(log);
        Part<ContentControl>("PluginRetrySlot").Content = buttons;
        // The switch only asks; the host's snapshot moves it.
        toggle.CheckedChange += next =>
        {
            if (Model is { } model && next != (model.Entry.Status != Status.Disabled)) togglePlugin(model.Entry);
        };
        DataContextChanged += (_, _) =>
        {
            if (Model is { } previous) previous.Changed -= Redraw;
            Model = DataContext as PluginCardModel;
            if (Model is null) return;
            Model.Changed += Redraw;
            Redraw();
        };
    }

    internal PluginCardModel? Model { get; private set; }

    /// <summary>Draws the current model unless it is already drawn; the plugin id stays readable as the card's tag.</summary>
    private void Redraw()
    {
        if (Model is not { } model || drawn == model.Signature) return;
        drawn = model.Signature;
        var entry = model.Entry;
        Tag = entry.Id;
        var key = entry.Id + "\n" + entry.Icon + "\n" + entry.Assets;
        if (key != iconKey)
        {
            iconKey = key;
            icon.Content = PluginIcons.ResolveSettings(entry);
        }
        Text(category, model.Heading);
        label.Text = entry.Label;
        version.Text = "v" + entry.Version;
        version.IsVisible = entry.Origin == Origin.External;
        originText.Text = entry.Origin == Origin.External ? "external" : "builtin";
        // An early plugin says so beside its origin, so its early support is visible before it is enabled.
        supportText.Text = entry.Support is { Length: > 0 } level ? level == PluginSupportLevels.Early ? "Early support" : level : null;
        support.IsVisible = supportText.Text is not null;
        ToolTip.SetTip(support, entry.Support == PluginSupportLevels.Early ? "Early support: the core flows work. Deeper integration is still to come." : null);
        var troubled = entry.Status is Status.Failed or Status.Refused;
        status.Text = entry.Status.ToString().ToLowerInvariant();
        status.Foreground = troubled ? Ui.Danger : Ui.Hint;
        Text(description, entry.Description);
        Text(contributions, Summary(entry));
        Text(permissions, entry.Origin != Origin.External || entry.Status == Status.Refused && entry.Permissions.Count == 0 ? null
            : entry.Permissions.Count == 0 ? "Asks for no permissions. It can use only its own folder."
            : "Permissions: " + string.Join(" ", entry.Permissions.Select(PluginPermissions.Describe)));
        Text(reason, troubled ? entry.Reason ?? entry.Status.ToString().ToLowerInvariant() : entry.Status == Status.Disabled && entry.Reason is { Length: > 0 } why ? why : model.Locked);
        Text(dependents, model.Dependents.Count > 0 ? $"Also used by {string.Join(", ", model.Dependents)}. Disabling turns them off too." : null);
        retry.IsVisible = entry.Status == Status.Failed;
        restart.IsVisible = entry is { Origin: Origin.External, Status: Status.Active };
        // A plugin that is on and asks for more than the user allowed waits for the answer; one that is off asks when it is turned on.
        review.IsVisible = entry is { Status: Status.Refused, Ungranted.Count: > 0 } && model.SwitchedOn;
        log.IsVisible = entry.Origin == Origin.External;
        log.Content = model.LogShown ? "Hide log" : "Log";
        logView.IsVisible = model.LogShown && entry.Origin == Origin.External;
        if (logView.IsVisible) _ = ShowLog(model);
        toggle.Label = entry.Label + " enabled";
        // A refused or failed plugin cannot run here: its switch shows off and stays disabled (a failed one keeps Retry).
        // A refused plugin still switched on in host state shows on, so the user can turn it off.
        var refused = troubled && !model.SwitchedOn;
        toggle.IsChecked = entry.Status != Status.Disabled && !refused;
        toggle.IsEnabled = model.Locked is null && !refused;
        ToolTip.SetTip(toggle, refused ? entry.Reason : model.Locked);
    }

    private async Task ToggleLog()
    {
        if (Model is not { } model) return;
        model.LogShown = !model.LogShown;
        log.Content = model.LogShown ? "Hide log" : "Log";
        logView.IsVisible = model.LogShown;
        if (model.LogShown) await ShowLog(model);
    }

    // The host reads the log off this thread; the lines land only while the card still shows the same plugin.
    private async Task ShowLog(PluginCardModel model)
    {
        IReadOnlyList<string> lines;
        try { lines = await readLog(model.Entry); }
        catch (Exception error) when (error is not OperationCanceledException) { lines = ["Couldn't read the log: " + error.Message]; }
        if (!ReferenceEquals(Model, model) || !model.LogShown) return;
        logText.Text = lines.Count == 0 ? "Nothing logged yet." : string.Join("\n", lines);
        logView.ScrollToEnd();
    }

    private static void Text(TextBlock block, string? value)
    {
        block.Text = value;
        block.IsVisible = value is { Length: > 0 };
    }

    private static string? Summary(PluginRosterEntry entry)
    {
        var parts = new List<string>();
        var tools = entry.Contributes.SideTools.Count;
        if (tools > 0) parts.Add($"{tools} side tool{(tools == 1 ? "" : "s")}");
        var viewers = entry.Contributes.FileViewers.Count;
        if (viewers > 0) parts.Add($"{viewers} file viewer{(viewers == 1 ? "" : "s")}");
        return parts.Count > 0 ? string.Join(", ", parts) : null;
    }
}