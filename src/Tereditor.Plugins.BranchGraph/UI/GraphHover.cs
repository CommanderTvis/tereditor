using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.BranchGraph.UI;

/// <summary>
/// The commit hover card: opens after a short delay over a row, or at once from the keyboard, and closes when the pointer leaves, the list
/// scrolls or the history is read again. The message and the file counts are read by the host in the background, each in its own call,
/// and a call still running when the card closes is canceled; nothing waits on the UI thread. The card takes no pointer input, so moving
/// toward it never keeps it open.
/// </summary>
internal sealed class GraphHover
{
    private readonly IPluginUIContext context;
    private readonly Func<string?> project;
    private readonly Func<DateTimeOffset> clock;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly Popup popup;
    private GraphCommitRow? pending;
    private CancellationTokenSource? loading;

    internal GraphHover(IPluginUIContext context, Func<string?> project, Func<DateTimeOffset>? clock = null)
    {
        this.context = context;
        this.project = project;
        this.clock = clock ?? (() => DateTimeOffset.Now);
        Card = new();
        popup = new() { Child = Card, Placement = PlacementMode.Left, IsLightDismissEnabled = false, WindowManagerAddShadowHint = false };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (pending is { IsEffectivelyVisible: true } row) Open(row);
        };
    }

    internal GraphHoverCard Card { get; }
    internal bool IsOpen => popup.IsOpen;
    /// <summary>The commit the card shows, or the one it is about to show.</summary>
    internal string? Sha { get; private set; }
    internal TimeSpan Delay { get => timer.Interval; set => timer.Interval = value; }
    /// <summary>How many reads of details and file counts the card has started, for the checks.</summary>
    internal int Reads { get; private set; }

    /// <summary>A row is hovered or focused: the card opens for it after the delay.</summary>
    internal void Arm(GraphCommitRow row)
    {
        Close();
        pending = row;
        Sha = row.Model.Commit.Sha;
        timer.Start();
    }

    /// <summary>The keyboard shortcut: opens the card for the row at once, or closes it when it is already showing that row.</summary>
    internal void Toggle(GraphCommitRow row)
    {
        var open = IsOpen && Sha == row.Model.Commit.Sha;
        Close();
        if (!open) Open(row);
    }

    internal void Close()
    {
        timer.Stop();
        pending = null;
        Sha = null;
        loading?.Cancel();
        loading = null;
        popup.IsOpen = false;
    }

    private void Open(GraphCommitRow row)
    {
        timer.Stop();
        pending = null;
        var commit = row.Model.Commit;
        Sha = commit.Sha;
        Card.Start(commit, clock());
        popup.PlacementTarget = row;
        popup.IsOpen = true;
        if (project() is not { } projectId) { Card.Fail(); return; }
        loading?.Cancel();
        var source = loading = new CancellationTokenSource();
        Reads++;
        _ = LoadAsync(projectId, commit.Sha, source.Token);
    }

    private async Task LoadAsync(string projectId, string sha, CancellationToken token)
    {
        var parameters = new GitCommitParams(projectId, sha);
        // Both reads start now, so the file counts of a large commit never hold up the message.
        var details = context.RequestAsync(BranchGraphContract.Details, parameters, token).AsTask();
        var stats = context.RequestAsync(BranchGraphContract.Stats, parameters, token).AsTask();
        try { var found = await details; if (!token.IsCancellationRequested) Card.Fill(found, clock()); }
        catch (Exception error) when (error is not OperationCanceledException) { context.Log.Warn("The commit could not be read: " + error.Message); }
        catch (OperationCanceledException) { }
        try { var found = await stats; if (!token.IsCancellationRequested) Card.Fill(found); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (!token.IsCancellationRequested) Card.Fail();
            context.Log.Warn("The commit's changes could not be read: " + error.Message);
        }
        catch (OperationCanceledException) { }
    }
}