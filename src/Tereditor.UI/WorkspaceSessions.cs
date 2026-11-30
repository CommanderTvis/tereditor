using Tereditor.Host.Abstractions;

namespace Tereditor.UI;

/// <summary>
/// A window's project sessions: one fixed session per workspace. A session is opened on one workspace and never pointed at
/// another, so a call made on it, however late, reaches the checkout it was prepared for. Sessions live until the window
/// closes, because open documents, panels and toasts keep theirs. UI thread only.
/// </summary>
internal sealed class WorkspaceSessions(IProjectServices first, Func<IProjectServices>? open) : IDisposable
{
    private readonly Dictionary<string, IProjectServices> bound = new(StringComparer.Ordinal);
    // Sessions of removed workspaces, which something may still hold, by the workspace they belonged to last.
    private readonly Dictionary<string, IProjectServices> retired = new(StringComparer.Ordinal);
    private readonly List<IProjectServices> retiredEarlier = [];
    private readonly Dictionary<string, CancellationTokenSource> removals = new(StringComparer.Ordinal);
    private readonly IProjectServices window = first;
    private bool firstTaken, disposed;

    /// <summary>The session of the workspace entered last; the window's first session until one is entered.</summary>
    public IProjectServices Current { get => field ?? window; private set; }

    /// <summary>
    /// The session of an entered workspace; for a removed one the session it had, which still names its gone folder, never
    /// another checkout. A workspace never entered gets the current session.
    /// </summary>
    public IProjectServices For(string workspace) => bound.GetValueOrDefault(workspace) ?? retired.GetValueOrDefault(workspace) ?? Current;

    /// <summary>
    /// A session no workspace owns, for one switch to open its target on; pass it to <see cref="Enter"/> or
    /// <see cref="Discard"/>. A window composed without a session factory (checks) has only its first one.
    /// </summary>
    public IProjectServices Prepare()
    {
        if (open is null || disposed) return window;
        if (firstTaken) return open();
        firstTaken = true;
        return window;
    }

    /// <summary>Makes a workspace current, on the session it already has or else on <paramref name="prepared"/>, fixed to it from now on.</summary>
    public void Enter(string workspace, IProjectServices prepared)
    {
        if (open is null || disposed) return;
        if (bound.TryGetValue(workspace, out var kept)) Discard(prepared);
        else bound[workspace] = kept = prepared;
        Current = kept;
    }

    /// <summary>Releases a prepared session that no workspace took.</summary>
    public void Discard(IProjectServices prepared)
    {
        if (!ReferenceEquals(prepared, window) && !bound.ContainsValue(prepared)) (prepared as IDisposable)?.Dispose();
    }

    /// <summary>Canceled when the workspace is removed, for what was prepared for it and is still waiting for the user.</summary>
    public CancellationToken Removal(string workspace) =>
        (removals.TryGetValue(workspace, out var removal) ? removal : removals[workspace] = new()).Token;

    /// <summary>The workspace is gone: cancels its <see cref="Removal"/> token and never hands its session to a new checkout at the same path.</summary>
    public void Remove(string workspace)
    {
        if (bound.Remove(workspace, out var session))
        {
            // A path removed twice keeps both sessions for disposal; the newest answers For.
            if (retired.Remove(workspace, out var older)) retiredEarlier.Add(older);
            retired[workspace] = session;
        }
        if (removals.Remove(workspace, out var removal)) { removal.Cancel(); removal.Dispose(); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var session in bound.Values.Concat(retired.Values).Concat(retiredEarlier).Append(window).Distinct()) (session as IDisposable)?.Dispose();
        foreach (var removal in removals.Values) removal.Dispose();
        bound.Clear(); retired.Clear(); retiredEarlier.Clear(); removals.Clear();
    }
}