using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Chat.UI;

/// <summary>
/// The "Resume a session…" list of an agent's start button: the chat's own Past conversations list (search box, date buckets, newest first), shown
/// in a flyout at the button for a workspace that has no chat view yet. It loads the sessions off the UI thread; a second request cancels the first,
/// and a load that takes too long ends with a toast instead of hanging the button.
/// </summary>
public sealed class ChatSessionPicker(IPluginUIContext context)
{
    /// <summary>How long a load may take before the list is given up.</summary>
    public static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(20);

    private CancellationTokenSource? loading;

    /// <summary>
    /// Loads the sessions with <paramref name="load"/> (called off the UI thread, with a token that cancels), then shows them at
    /// <paramref name="anchor"/>; choosing one closes the list and calls <paramref name="pick"/> on the UI thread. <paramref name="none"/> is said when
    /// there is nothing to resume.
    /// </summary>
    public async Task ShowAsync(Control anchor, Func<CancellationToken, Task<IReadOnlyList<ChatSessionInfo>>> load, Action<ChatSessionInfo> pick, string none)
    {
        var source = new CancellationTokenSource(LoadTimeout);
        var previous = Interlocked.Exchange(ref loading, source);
        if (previous is not null) { try { previous.Cancel(); } catch (ObjectDisposedException) { } }
        IReadOnlyList<ChatSessionInfo> found;
        try { found = await Task.Run(() => load(source.Token), source.Token); }
        catch (OperationCanceledException)
        {
            // Superseded by a newer request: say nothing. Timed out: say so.
            if (ReferenceEquals(loading, source)) context.Notify(PluginNotificationKind.Error, "Couldn't list sessions", "Reading them took too long.");
            return;
        }
        catch (Exception error)
        {
            context.Notify(PluginNotificationKind.Error, "Couldn't list sessions", ChatErrors.Text(error));
            return;
        }
        finally
        {
            Interlocked.CompareExchange(ref loading, null, source);
            source.Dispose();
        }
        if (found.Count == 0) { context.Notify(PluginNotificationKind.Info, none); return; }
        await Dispatcher.UIThread.InvokeAsync(() => Show(anchor, found, pick));
    }

    /// <summary>The list's panel: a search box over the sessions in date buckets, newest first. <paramref name="pick"/> runs when a row is chosen.</summary>
    public static Control Build(IReadOnlyList<ChatSessionInfo> sessions, Action<ChatSessionInfo> pick, double width, DateTime? now = null) =>
        ChatView.BuildSessionList(sessions, pick, now ?? DateTime.Now, null, "", 360, Math.Clamp(width, 280, ChatView.MenuMaxWidth)).Panel;

    /// <summary>Shows the list at <paramref name="anchor"/>; the flyout is returned so a caller can close it.</summary>
    public static Flyout Show(Control anchor, IReadOnlyList<ChatSessionInfo> sessions, Action<ChatSessionInfo> pick, DateTime? now = null)
    {
        var flyout = new Flyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        flyout.Content = Build(sessions, session =>
        {
            flyout.Hide();
            pick(session);
        }, TopLevel.GetTopLevel(anchor)?.ClientSize.Width - 32 ?? ChatView.MenuMaxWidth, now);
        ChatPopup.Show(flyout, anchor);
        return flyout;
    }
}