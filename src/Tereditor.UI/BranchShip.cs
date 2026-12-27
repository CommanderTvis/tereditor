using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api.UI;
using Tereditor.UI.Panels;
using Tereditor.UI.Plugins;
using Tereditor.UI.Rendering;
using Tereditor.UI.State;

namespace Tereditor.UI;

/// <summary>
/// The header's Remote segment (ThinkRail #771): the segment turns the
/// host's branch status into the branch's next step. The host owns the facts and every mutation; this only derives the
/// action and runs it, binding it to the branch and commit it showed. A provider's pull request information and Review section
/// are the plugin's, and stay out of this segment: its size must not depend on what a plugin answers.
/// </summary>
public sealed partial class WorkbenchWindow
{
    private BranchStatus? branchStatus;
    private string branchStatusKey = "";
    private long branchStatusLookup;
    private long branchStatusAt;
    private bool shipBusy;
    private bool statusLookupPending, shipExpectedShown;
    // Last-known facts of workspaces seen in this run: a switch back shows them at once, and the lookup replaces them in place.
    private readonly Dictionary<string, BranchStatus> statusCache = [];
    private readonly Dictionary<string, string> lastBranches = [];

    /// <summary>How long a switch's loading may last before the busy line shows; a quicker load never shows it.</summary>
    internal static readonly TimeSpan StatusBusyDelay = TimeSpan.FromMilliseconds(400);
    private Border BusyLine => this.FindControl<Border>("StatusBusy")!;
    private long busyTicket;
    private bool busyWaiting;

    /// <summary>True while the branch and Remote blocks wait for the workspace's git facts and keep their place meanwhile.</summary>
    private bool ShipExpected => !atHome && git.IsRepository && (gitLoading || (branchStatus is null && statusLookupPending));

    /// <summary>The busy line along the content's top edge is an overlay: it never takes room, so showing it cannot move the status area.</summary>
    internal bool StatusBusyShown => BusyLine.Opacity > 0;

    /// <summary>Forgets the facts seen in this run, as a first visit to every workspace would find them; checks use it.</summary>
    internal void ForgetBranchFacts() { statusCache.Clear(); lastBranches.Clear(); }

    /// <summary>A known status, even a cached one, is never "loading": its refresh runs unannounced.</summary>
    private bool IsStatusBusy => switchingWorkspace || (branchStatus is null && (ShipExpected || statusLookupPending));

    internal bool StatusLookupPending => statusLookupPending;
    internal bool StatusBusyPending => IsStatusBusy;

    private void SyncStatusBusy()
    {
        if (!IsStatusBusy)
        {
            busyTicket++; busyWaiting = false;
            BusyLine.Opacity = 0;
        }
        else if (!busyWaiting && !StatusBusyShown) { busyWaiting = true; _ = ShowBusyLaterAsync(++busyTicket); }
    }

    private async Task ShowBusyLaterAsync(long ticket)
    {
        try { await Task.Delay(StatusBusyDelay, lifetime.Token); }
        catch (OperationCanceledException) { return; }
        if (ticket != busyTicket || !IsStatusBusy) return;
        BusyLine.Opacity = 1;
    }

    /// <summary>The branch status the header shows; checks read it.</summary>
    public BranchStatus? BranchStatus => branchStatus;

    /// <summary>The Remote segment's next step from a status, as an action name; one pure rule for the header and checks.</summary>
    internal static string RemoteAction(BranchStatus status) =>
        !status.HasOrigin ? "" : !status.Published ? "publish" : status.Behind > 0 ? "sync" : status.Ahead > 0 ? "push" : "";

    private void RequestBranchStatus(bool fresh, bool force = false)
    {
        // While the git facts load, the branch last seen in this workspace stands in, so its status starts at once.
        var branch = git.Branch.Length > 0 ? git.Branch : gitLoading ? lastBranches.GetValueOrDefault(workspaceRoot, "") : "";
        var key = WorkspaceMounted && !atHome && git.IsRepository && branch.Length > 0 ? workspaceRoot + "\0" + branch : "";
        var expected = ShipExpected;
        if (key != branchStatusKey)
        {
            branchStatusKey = key; branchStatus = statusCache.GetValueOrDefault(key); branchStatusAt = 0;
            // The read for the new key follows below, so its wait already counts while the blocks are laid out.
            statusLookupPending = key.Length > 0; expected = ShipExpected; shipExpectedShown = expected;
            UpdateShipSegments(); UpdateBranchSegment(); force = true;
        }
        else if (expected != shipExpectedShown) { shipExpectedShown = expected; UpdateShipSegments(); UpdateBranchSegment(); }
        SyncStatusBusy();
        if (key.Length == 0) return;
        // A watcher refresh asks at most every 15 seconds: each read may call gh.
        if (!force && !fresh && Environment.TickCount64 - branchStatusAt < 15_000) return;
        branchStatusAt = Environment.TickCount64;
        _ = LookupBranchStatusAsync(key, fresh);
    }

    private async Task LookupBranchStatusAsync(string key, bool fresh)
    {
        var lookup = ++branchStatusLookup;
        statusLookupPending = true;
        BranchStatus? status;
        var session = host;
        try { status = await Task.Run(async () => await session.GetBranchStatusAsync(fresh, lifetime.Token), lifetime.Token); }
        catch (OperationCanceledException) { return; }
        catch (Exception error) { Console.Error.WriteLine(error); status = null; }
        if (lookup != branchStatusLookup) return;
        statusLookupPending = false;
        if (key != branchStatusKey) { SyncStatusBusy(); return; }
        // A read that failed leaves the facts already shown; only a value that differs is drawn.
        if (status is not null) { branchStatus = status; statusCache[key] = status; }
        UpdateShipSegments();
        SyncStatusBusy();
    }

    // The Remote block's parts are built once and only edited afterwards: a refresh never removes or re-adds a control.
    private ContentControl? remoteIcon;
    private TextBlock? remoteCaption, remoteState, remoteAhead, remoteBehind;
    private Button? remotePublish, remotePush, remoteSync;
    private (BranchStatus? Status, bool Busy)? shownShip;

    /// <summary>How many times the Remote block was actually edited (a refresh of an unchanged value is not counted); checks read it.</summary>
    internal int ShipApplies { get; private set; }

    /// <summary>The Remote block's controls in their fixed order, built on first use; checks watch them for changes.</summary>
    internal IReadOnlyList<Control> RemoteParts { get { EnsureRemoteParts(); return [remoteIcon!, remotePublish!, remotePush!, remoteSync!, remoteState!, remoteAhead!, remoteBehind!]; } }

    private static void Put(AvaloniaObject target, AvaloniaProperty property, object? value)
    {
        if (!Equals(target.GetValue(property), value)) target.SetValue(property, value);
    }

    private void EnsureRemoteParts()
    {
        if (remoteIcon is not null) return;
        var remoteRow = this.FindControl<DockPanel>("RemoteRow")!;
        remoteCaption = this.FindControl<TextBlock>("RemoteCaption")!;
        remoteIcon = ShipIcon("RemoteIcon", "cloud", Ui.Muted);
        remotePublish = ShipButton("RemotePublish", "Publish", () => { if (branchStatus is { } status) _ = PushBranchAsync(status); });
        remotePush = ShipButton("RemotePush", "Push", () => { if (branchStatus is { } status) _ = PushBranchAsync(status); });
        remoteSync = ShipButton("RemoteSync", "Sync", () => { if (branchStatus is { } status) _ = SyncBranchAsync(status); });
        remoteState = ShipText("RemoteState", "", Ui.Muted);
        remoteAhead = ShipText("RemoteAhead", "", Ui.TextBrush);
        remoteBehind = ShipText("RemoteBehind", "", Ui.Warning);
        foreach (var button in new[] { remotePublish, remotePush, remoteSync }) { button.Margin = new Thickness(8, 0, 0, 0); DockPanel.SetDock(button, Dock.Right); }
        foreach (var text in new[] { remoteState, remoteAhead, remoteBehind }) { text.Margin = new Thickness(0, 0, 8, 0); DockPanel.SetDock(text, Dock.Left); }
        DockPanel.SetDock(remoteIcon, Dock.Left);
        remoteRow.LastChildFill = false;
        foreach (var part in new Control[] { remoteIcon, remotePublish, remotePush, remoteSync, remoteState, remoteAhead, remoteBehind })
        {
            part.IsVisible = false;
            remoteRow.Children.Add(part);
        }
        // The block always holds its column, so a status arriving or going never resizes the Branch block beside it.
        this.FindControl<Grid>("RemoteBlock")!.IsVisible = true;
    }

    private void UpdateShipSegments()
    {
        EnsureRemoteParts();
        repoSurface?.Raise();
        var status = branchStatus;
        ForgePaneControl?.Refresh();
        if (shownShip is { } shown && shown.Status == status && shown.Busy == shipBusy) return;
        shownShip = (status, shipBusy); ShipApplies++;
        // Without a status the block keeps its size and shows nothing; a refresh edits what changed in place.
        if (status is null)
        {
            foreach (var part in RemoteParts) Put(part, Visual.IsVisibleProperty, false);
            Put(remoteCaption!, TextBlock.TextProperty, "Remote"); Put(remoteCaption!, ToolTip.TipProperty, null);
            return;
        }
        var action = RemoteAction(status);
        Put(remoteIcon!, Visual.IsVisibleProperty, true);
        if (((Border)remoteIcon!.Content!) is { } glyph) Put(glyph, Border.BackgroundProperty, status.HasOrigin ? Ui.Muted : Ui.Hint);
        Ship(remotePublish!, action == "publish", "Publish");
        Ship(remotePush!, action == "push", $"Push {status.Ahead}");
        Ship(remoteSync!, action == "sync", "Sync");
        var inSync = status.HasOrigin && status.Published && status.Ahead <= 0 && status.Behind <= 0;
        var plain = !status.HasOrigin || !status.Published || inSync;
        // The caption names the branch it pushes to, so the value row keeps its room for the state, the counts and the action.
        var upstream = status.HasOrigin && status.Branch.Length > 0 ? status.RemoteName + "/" + status.Branch : null;
        Put(remoteCaption!, TextBlock.TextProperty, upstream ?? "Remote");
        Put(remoteCaption!, ToolTip.TipProperty, upstream is null ? null : (status.Published ? "Pushes to " : "Publishing creates ") + upstream);
        Text(remoteState!, plain, !status.HasOrigin ? "No remote" : !status.Published ? "Not published" : "In sync", !status.HasOrigin ? Ui.Hint : Ui.Muted);
        Text(remoteAhead!, !plain && status.Ahead > 0, "↑" + status.Ahead, Ui.TextBrush);
        Text(remoteBehind!, !plain && status.Behind > 0, "↓" + status.Behind, Ui.Warning);

        void Ship(Button button, bool visible, string label)
        {
            Put(button, Visual.IsVisibleProperty, visible);
            Put(button, InputElement.IsEnabledProperty, !shipBusy);
            if (!visible) return;
            if (button.Content is TextBlock text) Put(text, TextBlock.TextProperty, label);
            Put(button, AutomationProperties.NameProperty, label);
        }

        static void Text(TextBlock block, bool visible, string text, IBrush brush)
        {
            Put(block, Visual.IsVisibleProperty, visible);
            if (!visible) return;
            Put(block, TextBlock.TextProperty, text); Put(block, TextBlock.ForegroundProperty, brush); Put(block, ToolTip.TipProperty, text);
        }
    }

    /// <summary>The Review panel's place for the repo hosting plugin's section; it follows the registry while shown (W28).</summary>
    internal ContentControl RepoHostReviewSection()
    {
        var host = new ContentControl { Name = "ReviewPullRequestHost" };
        PluginRow<RepoHostUIRegistration>? shown = null;
        // The section belongs to the forge that owns the branch, so with several forges it follows the branch's remote.
        void Sync()
        {
            var row = workbench.PluginRegistry.ActiveRepoHostUi(branchStatus?.Provider ?? "");
            if (ReferenceEquals(row, shown)) return;
            shown = row;
            host.Content = row is null ? null : Mount(row.PluginId, () => row.Value.ReviewSection(RepoHostSurface));
        }
        void Changed(PluginTables tables)
        {
            if ((tables & (PluginTables.RepoHostUis | PluginTables.Active | PluginTables.Roster)) == 0) return;
            if (Dispatcher.UIThread.CheckAccess()) Sync(); else Dispatcher.UIThread.Post(Sync);
        }
        host.AttachedToVisualTree += (_, _) => { workbench.PluginRegistry.Changed += Changed; RepoHostSurface.Changed += Sync; Sync(); };
        host.DetachedFromVisualTree += (_, _) => { workbench.PluginRegistry.Changed -= Changed; RepoHostSurface.Changed -= Sync; host.Content = null; shown = null; };
        return host;
    }

    // The field's leading icon, in the same column as the other location fields' icons.
    private static ContentControl ShipIcon(string name, string icon, IBrush brush) => new()
    {
        Name = name,
        Width = LayoutRoles.LocationIconSlot,
        Margin = new Thickness(0, 0, 4, 0),
        HorizontalContentAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Content = Ui.Icon(icon, brush, 14)
    };

    private static TextBlock ShipText(string name, string text, IBrush brush)
    {
        var block = Ui.Text(text, brush, 12);
        block.Name = name; block.VerticalAlignment = VerticalAlignment.Center;
        block.TextTrimming = TextTrimming.CharacterEllipsis;
        return block;
    }

    private Button ShipButton(string name, string label, Action action)
    {
        var button = new Button
        {
            Name = name,
            Content = Ui.Text(label, Ui.TextBrush, 12),
            Height = 20,
            Padding = new Thickness(8, 0),
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = !shipBusy
        };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => action();
        return button;
    }

    private async Task<BranchActionResult?> BranchActionAsync(ActionTarget at, BranchAction action, string? failure = null)
    {
        if (shipBusy || at.Removed.IsCancellationRequested) return null;
        var key = branchStatusKey;
        shipBusy = true; UpdateShipSegments();
        try
        {
            var result = await Task.Run(async () => await at.Host.ApplyBranchActionAsync(action, lifetime.Token), lifetime.Token);
            if (result.Outcome == "authFailed") Toasts.Push(ToastVariant.Error, "git push could not authenticate; check your SSH keys or credentials.", "Push failed");
            else if (result.Outcome == "done") Toasts.Push(ToastVariant.Success, result.Message, "Done");
            return result;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception error)
        {
            Toasts.Push(ToastVariant.Error, error.Message, failure ?? "Couldn't update the branch");
            return null;
        }
        finally
        {
            shipBusy = false;
            if (key == branchStatusKey) { UpdateShipSegments(); RequestBranchStatus(true, force: true); }
        }
    }

    private async Task PushBranchAsync(BranchStatus status)
    {
        var at = Target();
        var action = new BranchAction("push", status.Branch, status.Head) { Remote = status.Remote };
        while (await BranchActionAsync(at, action, "Push failed") is { } result)
        {
            // A branch that is its own base is shared: pushing it is asked first and names the branch.
            if (result.Outcome == "confirmBase" && !action.ConfirmBase)
            {
                if (!await Dialogs.Confirm(this, $"Push {status.Branch}?", result.Message + $" Push it to {status.RemoteName} anyway?", "Push", "RemotePushConfirm", at.Removed)) return;
                action = action with { ConfirmBase = true };
            }
            else if (result.Outcome == "confirmSubmodules" && !action.ConfirmSubmodules)
            {
                if (!await ConfirmSubmodulesAsync(result.Message, at.Removed)) return;
                action = action with { ConfirmSubmodules = true };
            }
            else return;
        }
    }

    /// <summary>Asks before a push that records submodule commits nobody else can get.</summary>
    private Task<bool> ConfirmSubmodulesAsync(string message, CancellationToken removed) =>
        Dialogs.Confirm(this, "Push without the submodules?", message, "Push anyway", "PushSubmodulesConfirm", removed);

    /// <summary>Sync shows the shell-inert integration command to copy; it never force-pushes.</summary>
    private async Task SyncBranchAsync(BranchStatus status)
    {
        var remoteName = status.RemoteName;
        if (!ShellInert(status.Branch) || !ShellInert(remoteName))
        {
            await Dialogs.Notice(this, "Integrate " + remoteName, $"Integrate {remoteName}/{status.Branch} in a terminal before pushing. Its name has shell-special characters, so no command is offered.");
            return;
        }
        var command = $"git pull --rebase {remoteName} {status.Branch}";
        if (await Dialogs.Confirm(this, "Integrate " + remoteName, $"{remoteName}/{status.Branch} has {status.Behind} commit{(status.Behind == 1 ? "" : "s")} you don't have. " +
            $"Run this in a terminal, then push:\n{command}", "Copy command", "RemoteSyncCopy"))
            await CopyIntegrateAsync(command);
    }
}