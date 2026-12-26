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