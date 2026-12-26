using Tereditor.Host.Abstractions;
using Tereditor.Host.Protocol;

namespace Tereditor.Host.Remote;

internal static class SubmoduleMessages
{
    internal static SubmoduleMessage Map(Submodule submodule) => new()
    {
        Name = submodule.Name,
        Path = submodule.Path,
        RecordedCommit = submodule.RecordedCommit,
        CheckedOutCommit = submodule.CheckedOutCommit,
        Branch = submodule.Branch,
        State = submodule.State.ToString(),
        Parent = submodule.Parent,
        Changes = submodule.Changes,
        Detail = submodule.Detail,
        Remotes = submodule.Remotes.Select(remote => new SubmoduleRemoteMessage { Name = remote.Name, Url = remote.Url }).ToList()
    };

    internal static SubmoduleCheckoutMessage? Map(SubmoduleCheckout? checkout) => checkout is null ? null : new()
    {
        Id = checkout.Id,
        Running = checkout.Running,
        Done = checkout.Done,
        Total = checkout.Total,
        Current = checkout.Current,
        Network = checkout.Network,
        Canceled = checkout.Canceled,
        Failures = checkout.Failures.Select(failure => new SubmoduleFailureMessage { Path = failure.Path, Reason = failure.Reason, NeedsFetch = failure.NeedsFetch }).ToList()
    };

    internal static SubmodulePointerMessage? Map(SubmodulePointer? pointer) =>
        pointer is null ? null : new() { OldCommit = pointer.OldCommit, NewCommit = pointer.NewCommit, Conflict = pointer.Conflict };

    internal static SubmoduleDiffMessage? Map(SubmoduleDiff? diff, Func<GitCommit, CommitReply> commit) => diff is null ? null : new()
    {
        Kind = diff.Kind,
        OldCommit = diff.OldCommit,
        NewCommit = diff.NewCommit,
        BaseCommit = diff.BaseCommit,
        Known = diff.Known,
        AddedCount = diff.AddedCount,
        RemovedCount = diff.RemovedCount,
        Added = diff.Added.Select(commit).ToList(),
        Removed = diff.Removed.Select(commit).ToList()
    };
}