namespace Tereditor.Host.Abstractions;

/// <summary>How a submodule stands against what the project records for it.</summary>
public enum SubmoduleState
{
    /// <summary>The folder is empty: Git has not checked the submodule out here.</summary>
    NotCheckedOut,
    /// <summary>The checked-out commit is the recorded one.</summary>
    Current,
    /// <summary>Another commit than the recorded one is checked out.</summary>
    Different,
    /// <summary>A merge left the recorded commit unresolved.</summary>
    Conflict,
    /// <summary>The submodule cannot be read; <see cref="Submodule.Detail"/> says why.</summary>
    Unreadable
}

/// <summary>One remote of a submodule; <paramref name="Url"/> never carries user info.</summary>
public sealed record SubmoduleRemote(string Name, string Url);

/// <summary>
/// One submodule of the opened workspace. <paramref name="Path"/> is relative to the workspace root, with slashes, also for a
/// submodule of a submodule; <paramref name="Name"/> is Git's own name for it. Commits are full ids, empty when there is none;
/// <paramref name="Branch"/> is empty on a detached HEAD.
/// </summary>
public sealed record Submodule(string Name, string Path, string RecordedCommit, string CheckedOutCommit, string Branch, SubmoduleState State)
{
    /// <summary>The path of the submodule that holds this one; empty for one the project records itself.</summary>
    public string Parent { get; init; } = "";
    /// <summary>How many files in it have uncommitted changes.</summary>
    public int Changes { get; init; }
    /// <summary>Why it cannot be read or checked out; empty otherwise.</summary>
    public string Detail { get; init; } = "";
    /// <summary>Its remotes. Only <see cref="IProjectServices.ListSubmodulesAsync"/> fills them.</summary>
    public IReadOnlyList<SubmoduleRemote> Remotes { get; init; } = [];
}
/// <summary>A submodule that could not be checked out, and why. <paramref name="NeedsFetch"/>: only its remote can have the commit, so a check-out over the network can help.</summary>
public sealed record SubmoduleFailure(string Path, string Reason, bool NeedsFetch);

/// <summary>
/// The check-out of submodules a workspace is having or had last: how many are done, how many are known so far and which one
/// is being worked on. It arrives with <see cref="IProjectServices.WatchFilesAsync"/>; <paramref name="Id"/> tells one run from the next.
/// </summary>
public sealed record SubmoduleCheckout(string Id, bool Running, int Done, int Total, string Current)
{
    /// <summary>Whether it uses the network: a clone or a click on Check out submodules, never a new workspace on its own.</summary>
    public bool Network { get; init; }
    public bool Canceled { get; init; }
    public IReadOnlyList<SubmoduleFailure> Failures { get; init; } = [];
}

/// <summary>
/// Kind is check-out (over the network, <paramref name="Paths"/> with what they hold, or every submodule that is not checked out
/// when empty; it starts and returns) or cancel (stops the running check-out).
/// </summary>
public sealed record SubmoduleAction(string Kind, IReadOnlyList<string> Paths);

public partial interface IProjectServices
{
    /// <summary>The submodules of the opened workspace, those of submodules included, with their remotes; empty from a host that predates <see cref="HostProtocol.Submodules"/>.</summary>
    ValueTask<IReadOnlyList<Submodule>> ListSubmodulesAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<IReadOnlyList<Submodule>>([]);
    /// <summary>Starts or stops the check-out of submodules in the opened workspace. Only a user's click may ask for it: it uses the network.</summary>
    ValueTask ApplySubmoduleActionAsync(SubmoduleAction action, CancellationToken cancellationToken = default)
        => ValueTask.FromException(new NotSupportedException("This host cannot check out submodules."));
}

/// <summary>What a status row says when the changed thing is a submodule's commit: full ids, empty on the side that has no submodule. In a conflict they are ours and theirs.</summary>
public sealed record SubmodulePointer(string OldCommit, string NewCommit, bool Conflict = false);

/// <summary>
/// The diff of a submodule's recorded commit, in place of file contents. Kind is changed, added, removed, conflict, or repository for a
/// folder that is a repository of its own but no submodule. In a conflict the old commit is ours, the new one theirs.
/// </summary>
public sealed record SubmoduleDiff(string Kind, string OldCommit, string NewCommit)
{
    /// <summary>The commit both sides of a conflict started from; empty otherwise.</summary>
    public string BaseCommit { get; init; } = "";
    /// <summary>Whether the submodule's repository has both commits here, so the commits between them are listed.</summary>
    public bool Known { get; init; }
    /// <summary>How many commits only the new side has; <see cref="Added"/> lists the newest of them.</summary>
    public int AddedCount { get; init; }
    /// <summary>How many commits only the old side has; <see cref="Removed"/> lists the newest of them.</summary>
    public int RemovedCount { get; init; }
    public IReadOnlyList<GitCommit> Added { get; init; } = [];
    public IReadOnlyList<GitCommit> Removed { get; init; } = [];
}