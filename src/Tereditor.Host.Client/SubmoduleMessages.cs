using Tereditor.Host.Abstractions;
using Tereditor.Host.Protocol;

namespace Tereditor.Host.Client;

internal static class SubmoduleMessages
{
    internal static Submodule Map(SubmoduleMessage message) => new(message.Name, message.Path, message.RecordedCommit, message.CheckedOutCommit, message.Branch,
        Enum.TryParse<SubmoduleState>(message.State, out var state) ? state : SubmoduleState.Unreadable)
    {
        Parent = message.Parent,
        Changes = message.Changes,
        Detail = message.Detail,
        Remotes = message.Remotes.Select(remote => new SubmoduleRemote(remote.Name, remote.Url)).ToArray()
    };

    internal static SubmoduleCheckout? Map(SubmoduleCheckoutMessage? message) => message is null ? null : new(message.Id, message.Running, message.Done, message.Total, message.Current)
    {
        Network = message.Network,
        Canceled = message.Canceled,
        Failures = message.Failures.Select(failure => new SubmoduleFailure(failure.Path, failure.Reason, failure.NeedsFetch)).ToArray()
    };

    internal static SubmodulePointer? Map(SubmodulePointerMessage? message) => message is null ? null : new(message.OldCommit, message.NewCommit, message.Conflict);

    internal static SubmoduleDiff? Map(SubmoduleDiffMessage? message, Func<CommitReply, GitCommit> commit) => message is null ? null : new(message.Kind, message.OldCommit, message.NewCommit)
    {
        BaseCommit = message.BaseCommit,
        Known = message.Known,
        AddedCount = message.AddedCount,
        RemovedCount = message.RemovedCount,
        Added = message.Added.Select(commit).ToArray(),
        Removed = message.Removed.Select(commit).ToArray()
    };
}