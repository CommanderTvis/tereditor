using System.Text.Json.Serialization;

namespace Tereditor.Plugins.Blueprint;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(BlueprintProse), "prose")]
[JsonDerivedType(typeof(BlueprintReference), "reference")]
public abstract record BlueprintBlock(string Id);
public sealed record BlueprintProse(string Id, string Text) : BlueprintBlock(Id);

/// <summary>The place of an A2UI component in the text. <paramref name="Problem"/> says why it does not show.</summary>
public sealed record BlueprintReference(string Id, string ComponentId, string? Problem = null) : BlueprintBlock(Id);
public sealed record BlueprintBlockLines(int StartLine, int EndLine);

/// <param name="Blocks">The text after the tree, in order.</param>
/// <param name="Surface">The A2UI session snapshot (one surface) as JSON; null when the file has no readable tree.</param>
/// <param name="Problem">Why the tree cannot be read.</param>
public sealed record BlueprintDoc(IReadOnlyList<BlueprintBlock> Blocks, string? Surface = null, string? Problem = null);

/// <summary>The agent that writes the file. New blueprints take Claude or Codex only; Pi stays so that records older versions stored still read.</summary>
public enum BlueprintAgentId { Pi, Claude, Codex }

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(BlueprintIdea), "idea")]
[JsonDerivedType(typeof(BlueprintProduct), "product")]
[JsonDerivedType(typeof(BlueprintSpec), "spec")]
public abstract record BlueprintSource;
public sealed record BlueprintIdea(string Brief) : BlueprintSource;
public sealed record BlueprintProduct : BlueprintSource;
public sealed record BlueprintSpec(string Path) : BlueprintSource;

/// <summary>A rewritten passage that is not in the file yet.</summary>
/// <param name="Conflict">The passage changed or left the file meanwhile, so the rewrite has no place to go.</param>
public sealed record BlueprintEdit(string BlockId, string Before, string After, bool Conflict = false);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(BlueprintComponentAdded), "component-added")]
[JsonDerivedType(typeof(BlueprintComponentRemoved), "component-removed")]
[JsonDerivedType(typeof(BlueprintValueChanged), "value-changed")]
[JsonDerivedType(typeof(BlueprintComponentChanged), "component-changed")]
[JsonDerivedType(typeof(BlueprintProseChanged), "prose-changed")]
public abstract record BlueprintChange;
public sealed record BlueprintComponentAdded(string ComponentId, string Title) : BlueprintChange;
public sealed record BlueprintComponentRemoved(string ComponentId, string Title) : BlueprintChange;

/// <param name="ComponentId">The component the text refers to; the changed input is it or stands inside it.</param>
/// <param name="YouSet">The user had set the value that is gone.</param>
public sealed record BlueprintValueChanged(string ComponentId, string Title, string From, string To, bool YouSet = false) : BlueprintChange;
public sealed record BlueprintComponentChanged(string ComponentId, string Title) : BlueprintChange;
public sealed record BlueprintProseChanged(int Count) : BlueprintChange;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(BlueprintChatAuthor), "chat")]
[JsonDerivedType(typeof(BlueprintTerminalAuthor), "terminal")]
public abstract record BlueprintAuthor;

/// <summary>Never set any more: an author is a visible terminal. It stays so that records older versions stored still read.</summary>
public sealed record BlueprintChatAuthor(string SessionId) : BlueprintAuthor;
public sealed record BlueprintTerminalAuthor(string TabKey, string? AgentSessionId = null) : BlueprintAuthor;
public enum BlueprintPhase { Awaiting, Ready }

// A null Author or State is written out: the plugin serializer refuses a record whose constructor parameter is missing.
public sealed record BlueprintState(string WorkspaceId, BlueprintSource Source, string Brief, BlueprintAgentId AgentId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] BlueprintAuthor? Author, BlueprintPhase Phase, BlueprintDoc Doc, IReadOnlyList<BlueprintChange> Changes,
    IReadOnlyList<BlueprintEdit> PendingEdits, IReadOnlyDictionary<string, BlueprintBlockLines> Lines);
public sealed record BlueprintChangedPayload(string WorkspaceId, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] BlueprintState? State);