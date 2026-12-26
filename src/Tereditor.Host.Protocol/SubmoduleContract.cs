namespace Tereditor.Host.Protocol;

[ProtoContract]
public sealed class SubmoduleRemoteMessage
{
    [ProtoMember(1)] public string Name { get; set; } = "";
    [ProtoMember(2)] public string Url { get; set; } = "";
}

[ProtoContract]
public sealed class SubmoduleMessage
{
    [ProtoMember(1)] public string Name { get; set; } = "";
    [ProtoMember(2)] public string Path { get; set; } = "";
    [ProtoMember(3)] public string RecordedCommit { get; set; } = "";
    [ProtoMember(4)] public string CheckedOutCommit { get; set; } = "";
    [ProtoMember(5)] public string Branch { get; set; } = "";
    /// <summary>The name of a <c>SubmoduleState</c>; a client that does not know it shows the submodule as unreadable.</summary>
    [ProtoMember(6)] public string State { get; set; } = "";
    [ProtoMember(7)] public string Parent { get; set; } = "";
    [ProtoMember(8)] public int Changes { get; set; }
    [ProtoMember(9)] public string Detail { get; set; } = "";
    [ProtoMember(10)] public List<SubmoduleRemoteMessage> Remotes { get; set; } = [];
}

[ProtoContract]
public sealed class SubmodulesReply
{
    [ProtoMember(1)] public List<SubmoduleMessage> Submodules { get; set; } = [];
}

[ProtoContract]
public sealed class SubmoduleFailureMessage
{
    [ProtoMember(1)] public string Path { get; set; } = "";
    [ProtoMember(2)] public string Reason { get; set; } = "";
    [ProtoMember(3)] public bool NeedsFetch { get; set; }
}

[ProtoContract]
public sealed class SubmoduleCheckoutMessage
{
    [ProtoMember(1)] public string Id { get; set; } = "";
    [ProtoMember(2)] public bool Running { get; set; }
    [ProtoMember(3)] public int Done { get; set; }
    [ProtoMember(4)] public int Total { get; set; }
    [ProtoMember(5)] public string Current { get; set; } = "";
    [ProtoMember(6)] public bool Network { get; set; }
    [ProtoMember(7)] public bool Canceled { get; set; }
    [ProtoMember(8)] public List<SubmoduleFailureMessage> Failures { get; set; } = [];
}

[ProtoContract]
public sealed class SubmoduleActionRequest
{
    [ProtoMember(1)] public string Kind { get; set; } = "";
    [ProtoMember(2)] public List<string> Paths { get; set; } = [];
}

/// <summary>A changed submodule commit in a status row; null on the wire for an ordinary file.</summary>
[ProtoContract]
public sealed class SubmodulePointerMessage
{
    [ProtoMember(1)] public string OldCommit { get; set; } = "";
    [ProtoMember(2)] public string NewCommit { get; set; } = "";
    [ProtoMember(3)] public bool Conflict { get; set; }
}

[ProtoContract]
public sealed class SubmoduleDiffMessage
{
    [ProtoMember(1)] public string Kind { get; set; } = "";
    [ProtoMember(2)] public string OldCommit { get; set; } = "";
    [ProtoMember(3)] public string NewCommit { get; set; } = "";
    [ProtoMember(4)] public string BaseCommit { get; set; } = "";
    [ProtoMember(5)] public bool Known { get; set; }
    [ProtoMember(6)] public int AddedCount { get; set; }
    [ProtoMember(7)] public int RemovedCount { get; set; }
    [ProtoMember(8)] public List<CommitReply> Added { get; set; } = [];
    [ProtoMember(9)] public List<CommitReply> Removed { get; set; } = [];
}