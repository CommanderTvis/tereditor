using Avalonia.Threading;

using Tereditor.Host.Abstractions;
using Tereditor.UI.State;

namespace Tereditor.UI;

/// <summary>What a submodule check-out says while it runs and when it ended. The host reports it with the workspace's file changes.</summary>
public sealed partial class WorkbenchWindow
{
    private const int NamedSubmodules = 3;

    private SubmoduleCheckout? submoduleCheckout;
    private long submoduleToast;
    // Check-outs whose end this window told, so a workspace opened again does not repeat it.
    private readonly HashSet<string> toldSubmodules = [];

    /// <summary>How long a check-out may run before it shows a notice; most local copies are done by then.</summary>
    internal static TimeSpan SubmoduleNoticeDelay { get; set; } = TimeSpan.FromMilliseconds(400);

    private void DropSubmoduleNotice()
    {
        submoduleCheckout = null;
        if (submoduleToast != 0) Toasts.Dismiss(submoduleToast);
        submoduleToast = 0;
    }

    private void ShowSubmoduleCheckout(SubmoduleCheckout checkout)
    {
        var fresh = submoduleCheckout?.Id != checkout.Id;
        if (fresh) DropSubmoduleNotice();
        submoduleCheckout = checkout;
        var at = Target();
        if (checkout.Running)
        {
            if (submoduleToast != 0) { Toasts.Update(submoduleToast, SubmoduleProgress(checkout)); return; }
            if (!fresh) return;
            DispatcherTimer.RunOnce(() =>
            {
                if (submoduleCheckout is not { Running: true } current || current.Id != checkout.Id || at.Workspace != workspaceRoot || submoduleToast != 0) return;
                submoduleToast = Toasts.Push(ToastVariant.Info, SubmoduleProgress(current), "Checking out submodules", sticky: true,
                    action: ToastAction.Async("Cancel", () => SubmoduleActionAsync(at, new("cancel", [])), closes: false));
            }, SubmoduleNoticeDelay);
            return;
        }
        var seen = submoduleToast != 0;
        if (seen) Toasts.Dismiss(submoduleToast);
        submoduleToast = 0;
        if (!toldSubmodules.Add(checkout.Id)) return;
        ScheduleWatchRefresh([], true);
        if (checkout.Failures.Count > 0)
        {
            var again = checkout.Failures.Where(failure => failure.NeedsFetch).Select(failure => failure.Path).ToArray();
            Toasts.Push(ToastVariant.Error, SubmoduleFailures(checkout.Failures), checkout.Failures.Count == 1 ? "Submodule not checked out" : $"{checkout.Failures.Count} submodules not checked out",
                action: again.Length == 0 ? null : ToastAction.Async(checkout.Network ? "Try again" : again.Length == 1 ? "Fetch submodule" : "Fetch submodules", () => SubmoduleActionAsync(at, new("check-out", again))));
        }
        else if (checkout.Canceled) Toasts.Push(ToastVariant.Info, "Right-click a submodule in Files to check it out.", "Submodule check-out canceled");
        else if (seen && checkout.Total > 0) Toasts.Push(ToastVariant.Success, checkout.Total == 1 ? "Submodule checked out" : $"{checkout.Total} submodules checked out");
    }

    private static string SubmoduleProgress(SubmoduleCheckout checkout) =>
        checkout.Current.Length == 0 ? "Reading the list of submodules…" : $"{checkout.Current} ({Math.Min(checkout.Done + 1, checkout.Total)} of {checkout.Total})";

    internal static string SubmoduleFailures(IReadOnlyList<SubmoduleFailure> failures) =>
        string.Join("\n", failures.Take(NamedSubmodules).Select(failure => failure.Path.Length == 0 ? failure.Reason : $"{failure.Path}: {failure.Reason}")) +
        (failures.Count > NamedSubmodules ? $"\n{failures.Count - NamedSubmodules} more" : "");

    private Task SubmoduleActionAsync(ActionTarget at, SubmoduleAction action) =>
        Task.Run(async () => await at.Host.ApplySubmoduleActionAsync(action, lifetime.Token), lifetime.Token);

    private async Task CheckOutSubmodulesAsync(ActionTarget at, IReadOnlyList<string> paths)
    {
        try { await SubmoduleActionAsync(at, new("check-out", paths)); }
        catch (OperationCanceledException) { }
        catch (Exception error) { Toasts.Push(ToastVariant.Error, error.Message, "Couldn't check out submodules"); }
    }
}