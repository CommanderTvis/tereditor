using System.Diagnostics;
using System.Text.RegularExpressions;

using Avalonia.Controls;
using Avalonia.Input.Platform;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api.UI;
using Tereditor.UI.Panels;
using Tereditor.UI.Plugins;
using Tereditor.UI.State;

namespace Tereditor.UI;

/// <summary>
/// What the window gives a repo hosting plugin's UI (W28): the branch status it already follows, the host calls its pull
/// request flow needs and the window's own toasts, dialogs and clipboard. The window itself keeps only the Remote segment.
/// </summary>
public sealed partial class WorkbenchWindow
{
    private sealed class RepoSurface(WorkbenchWindow window) : IRepoHostSurface
    {
        // The workspace a pull request draft was read in; opening the request acts there, wherever the window is by then.
        private ActionTarget? drafted;
        private string draftedRemote = "";

        public RepoBranchStatus? Status => window.branchStatus is { } status ? Map(status) : null;
        public bool IsBusy => window.shipBusy;
        public event Action? Changed;
        public bool IsRemote => window.remote;
        public Window Owner => window;
        public void Raise() => Changed?.Invoke();

        public async Task<RepoActionResult?> ApplyAsync(RepoAction action, string? failureTitle = null)
        {
            if (window.branchStatus is not { } status) return null;
            var result = await window.BranchActionAsync(window.Target(), new(action.Kind, action.Branch, action.Head, Method: action.Method, DeleteBranch: action.DeleteBranch) { Remote = status.Remote }, failureTitle);
            return result is null ? null : new(result.Outcome, result.Message);
        }

        public async Task<RepoPrDraft> PreviewAsync(CancellationToken cancellationToken)
        {
            var at = window.Target();
            drafted = at;
            draftedRemote = window.branchStatus?.Remote ?? "";
            var draft = await Task.Run(async () => await at.Host.PreviewPrAsync(cancellationToken), cancellationToken);
            return new(draft.Title, draft.Body);
        }

        public async Task<RepoPrResult> OpenPrAsync(RepoPrRequest request, CancellationToken cancellationToken)
        {
            var at = drafted ?? window.Target();
            // The remote the user saw when the dialog opened; the host refuses when the branch belongs to another one by now.
            var remote = drafted is null ? window.branchStatus?.Remote ?? "" : draftedRemote;
            var wire = new PrRequest(request.Title, request.TitleEdited, request.Body, request.Draft) { Remote = remote };
            var result = await Task.Run(async () => await at.Host.OpenPrAsync(wire, cancellationToken), cancellationToken);
            if (result.Action == "confirmSubmodules")
            {
                if (!await window.ConfirmSubmodulesAsync(result.Problem, at.Removed)) return new("canceled", "", 0, 0, "");
                result = await Task.Run(async () => await at.Host.OpenPrAsync(wire with { ConfirmSubmodules = true }, cancellationToken), cancellationToken);
            }
            return new(result.Action, result.Url, result.Number, result.DirtyFiles, result.Problem);
        }

        public void RefreshStatus(bool fresh = true) => window.RequestBranchStatus(fresh, force: true);

        public void Toast(string kind, string title, string message) =>
            window.Toasts.Push(kind switch { "error" => ToastVariant.Error, "success" => ToastVariant.Success, _ => ToastVariant.Info }, message, title);

        public Task<bool> ConfirmAsync(string title, string explanation, string confirmLabel, string automationName) =>
            Dialogs.Confirm(window, title, explanation, confirmLabel, automationName, window.Target().Removed);

        public Task NoticeAsync(string title, string description) => Dialogs.Notice(window, title, description);
        public Task CopyCommandAsync(string command) => window.CopyIntegrateAsync(command);
        public void OpenLink(string url) => window.OpenLink(url);

        public string? MergePreference
        {
            get => window.profile.Data.MergePreferences.GetValueOrDefault(window.projectRoot);
            set
            {
                if (value is null) window.profile.Data.MergePreferences.Remove(window.projectRoot);
                else window.profile.Data.MergePreferences[window.projectRoot] = value;
                window.SaveProfile();
            }
        }

        private static RepoBranchStatus Map(BranchStatus status) => new(status.Branch, status.Head, status.Provider, status.Published, status.OnBase, status.Ahead, status.Behind,
            status.Review is { } review ? new(review.Number, review.Title, review.Url, review.State, review.Draft, review.Checks, review.Review, review.Mergeability, review.MergeMethods,
                review.SameRepository, review.Unpushed, review.Behind) : null)
        { Remote = status.RemoteName };
    }

    /// <summary>Asks for a fresh branch status, past the host's cache with a fetch; checks use it after changing the remote.</summary>
    public void RefreshBranchStatus() => RequestBranchStatus(true, force: true);

    private RepoSurface? repoSurface;
    private IRepoHostSurface RepoHostSurface => repoSurface ??= new(this);

    /// <summary>Opens an https link outside the app; checks replace it.</summary>
    public Action<string> OpenLink { get; set; } = url => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    private static bool ShellInert(string branch) => InertBranch().IsMatch(branch);

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._/-]*$")]
    private static partial Regex InertBranch();

    private async Task CopyIntegrateAsync(string command)
    {
        try
        {
            if (Clipboard is null) throw new InvalidOperationException("No clipboard.");
            await Clipboard.SetTextAsync(command);
            Toasts.Push(ToastVariant.Success, "Run it in a terminal to integrate the remote changes, then push.", "Command copied");
        }
        catch (Exception) { Toasts.Push(ToastVariant.Error, "Couldn't write to the clipboard.", "Copy failed"); }
    }
}