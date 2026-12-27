using System.Text.Json.Serialization.Metadata;

using Tereditor.A2ui;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Blueprint.Host;

public sealed class BlueprintHost : PluginHostModule
{
    public override PluginContract Contract => BlueprintContract.Contract;

    public override IJsonTypeInfoResolver Json => BlueprintHostJson.Default;

    /// <summary>The list item about <c>blueprint_check</c> in the instructions agent plugins give sessions (H20).</summary>
    internal const string Guidance = "`blueprint_check`: you MUST call it to verify tereditor's rendered view after writing or rewriting BLUEPRINT.md.";

    /// <summary>Where the format specification is written, in the plugin's own directory under the state directory; null when the host has no state directory.</summary>
    internal static string? FormatPath(string? stateDirectory) =>
        stateDirectory is { Length: > 0 } ? Path.Combine(Path.GetFullPath(stateDirectory), "blueprint-format.md") : null;

    /// <summary>The prompt section that names <paramref name="path"/>, the generated format specification.</summary>
    internal static string FormatGuidance(string path) =>
        $"The Blueprint format (BLUEPRINT.md: one yaml block with an A2UI tree, then Markdown with comments that name its components) is specified at {path}. When asked to use a blueprint, read that file before writing or editing a BLUEPRINT.md, and call `blueprint_check` afterwards to verify it.";

    public override ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context)
    {
        context.Prompt(new PromptContribution { Id = "blueprint-check", Title = "Blueprint check", Description = "Verify the rendered view with blueprint_check after writing BLUEPRINT.md.", Text = Guidance, Order = 30 });
        // Regenerated on every activation, like the system prompt files; a host without a state directory offers no section.
        if (FormatPath(context.StateDirectory) is { } formatPath)
        {
            try
            {
                GeneratedInstructions.Write(formatPath, BlueprintPrompts.FormatDocument);
                context.Prompt(new PromptContribution { Id = "blueprint-format", Title = "Blueprint format", Description = "Where the Blueprint format specification is, for any session that is asked to use a blueprint.", Text = FormatGuidance(formatPath), Placement = PromptPlacement.Section, Order = 30 });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        var gate = new object();
        // Keeps messages to an author's terminal in the order of the choices. Only delivering calls take it, so it may be held
        // across the terminal write. The state lock may not: the terminal service calls the revive hook, which takes it.
        var delivery = new object();
        var sessions = new BlueprintSessions(() => context.ReadState<Dictionary<string, PersistedBlueprint>>("blueprints", []),
            records => context.WriteState("blueprints", records), payload => context.Publish(BlueprintContract.Changed, payload));

        ValueTask<BlueprintAck> Change(Action action)
        {
            lock (gate) action();
            return ValueTask.FromResult(new BlueprintAck());
        }

        // Applies a choice and types what it says into the author's terminal, outside the state lock.
        ValueTask<BlueprintAck> Deliver(string workspaceId, Func<string?> choose)
        {
            lock (delivery)
            {
                TerminalRef? terminal = null;
                string? text;
                lock (gate)
                {
                    text = choose();
                    if (text is not null && sessions.Author(workspaceId) is BlueprintTerminalAuthor author) terminal = new(workspaceId, author.TabKey);
                }
                if (terminal is not null) context.WriteTerminal(terminal, BlueprintPrompts.Plain(text!) + "\r");
                return ValueTask.FromResult(new BlueprintAck(text is null || terminal is not null));
            }
        }

        context.Method(BlueprintContract.Open, async (parameters, _, ct) =>
        {
            if (parameters.AgentId is not (BlueprintAgentId.Claude or BlueprintAgentId.Codex))
                throw new InvalidOperationException("Blueprint authoring uses a Claude Code or Codex terminal in tereditor.");
            var workspace = await context.WorkspaceAsync(parameters.WorkspaceId, ct)
                ?? throw new InvalidOperationException($"Unknown workspace: {parameters.WorkspaceId}");
            await context.WatchWorkspaceAsync(parameters.WorkspaceId, ct);
            return await Task.Run(() =>
            {
                BlueprintSource source;
                string? ideaFile = null;
                bool existing;
                BlueprintState state;
                lock (gate)
                {
                    existing = File.Exists(Path.Combine(workspace.Path, BlueprintContract.File));
                    // An existing blueprint opens even when the document it was made from has moved or gone.
                    source = existing ? parameters.Source : ResolveSource(workspace.Path, parameters.Source);
                    // The long text goes to disk before the session opens; the agent reads the file, so it never rides a command line.
                    if (!existing && BlueprintPrompts.IdeaInFile(source) && parameters.Source is BlueprintIdea typed) ideaFile = WriteIdea(workspace.Path, typed.Brief);
                    state = sessions.Open(parameters.WorkspaceId, workspace.Path, source, parameters.AgentId);
                }
                return new BlueprintOpened(state, existing ? BlueprintPrompts.ExistingBlueprint() : BlueprintPrompts.Opening(source, ideaFile),
                    BlueprintPrompts.Appendix);
            }, ct);
        });
        context.Method(BlueprintContract.Get, async (parameters, _, ct) =>
        {
            var workspace = await context.WorkspaceAsync(parameters.WorkspaceId, ct);
            if (workspace is not null) await context.WatchWorkspaceAsync(parameters.WorkspaceId, ct);
            return await Task.Run(() =>
            {
                lock (gate) return new BlueprintChangedPayload(parameters.WorkspaceId, sessions.Get(parameters.WorkspaceId, workspace?.Path));
            }, ct);
        });
        context.Method(BlueprintContract.SetAuthor, (parameters, _, _) => Change(() =>
        {
            if (parameters.Author is not BlueprintTerminalAuthor)
                throw new InvalidOperationException("Blueprint authors must run in a visible terminal.");
            sessions.SetAuthor(parameters.WorkspaceId, parameters.Author);
        }));
        context.Method(BlueprintContract.Close, (parameters, _, _) => Change(() => sessions.Close(parameters.WorkspaceId)));
        context.Method(BlueprintContract.Set, (parameters, _, _) => Deliver(parameters.WorkspaceId, () => sessions.Set(parameters.WorkspaceId, parameters.Values)));
        context.Method(BlueprintContract.Act, (parameters, _, _) => Deliver(parameters.WorkspaceId, () => sessions.Act(parameters.WorkspaceId, parameters.ComponentId, parameters.Action)));
        context.Method(BlueprintContract.Edit, (parameters, _, _) => Change(() => sessions.Edit(parameters.WorkspaceId, parameters.BlockId, parameters.Before, parameters.Text)));
        context.Method(BlueprintContract.Media, async (parameters, _, ct) =>
        {
            string? folder;
            lock (gate) folder = sessions.Folder(parameters.WorkspaceId);
            if (folder is null) return new BlueprintMedia(Error: "This workspace has no blueprint open.");
            var file = await A2uiMediaLoader.LoadAsync(parameters.Url, [folder], ct);
            return new BlueprintMedia(file.Bytes is { } bytes ? Convert.ToBase64String(bytes) : null, file.MimeType, file.Error);
        });
        context.Method(BlueprintContract.ConfirmEdits, (parameters, _, _) => Deliver(parameters.WorkspaceId, () => sessions.ConfirmEdits(parameters.WorkspaceId)));
        context.Method(BlueprintContract.DiscardEdits, (parameters, _, _) => Change(() => sessions.DiscardEdits(parameters.WorkspaceId)));
        context.OnFilesChanged(change =>
        {
            if (change.Truncated || change.Paths.Any(path => path.EndsWith(BlueprintContract.File, StringComparison.Ordinal)))
                lock (gate) sessions.NoteFileChanged(change.WorkspaceId);
        });
        context.OnTerminal(change =>
        {
            if (change is TerminalAgentChanged { Record.SessionId: { Length: > 0 } id } agent)
                lock (gate) sessions.NoteAuthorSession(agent.Terminal.WorkspaceId, agent.Terminal.TabKey, id);
        });
        context.RevivePrefill((terminal, _) =>
        {
            lock (gate) return sessions.Author(terminal.WorkspaceId) is BlueprintTerminalAuthor author && author.TabKey == terminal.TabKey
                ? new RevivePrefill(Submit: true) : null;
        });
        context.Tool(new PluginTool<BlueprintCheckParams>("blueprint_check", "Check Blueprint", BlueprintCheck.Description,
            async (parameters, toolContext, ct) => await Task.Run(() => BlueprintCheck.Run(toolContext.Cwd, parameters.Reference), ct)));
        return ValueTask.FromResult<PluginDisposer?>(null);
    }

    /// <summary>
    /// Writes the idea exactly as typed (UTF-8, no byte order mark, line endings and outer whitespace kept) through a temporary file, so
    /// the agent never reads half of it. A file that already holds this text is reused; one that holds other text is kept and the idea
    /// takes the next free name; the same idea, ignoring outer whitespace, reuses its file. Returns the file name, relative to <paramref name="root"/>.
    /// </summary>
    internal static string WriteIdea(string root, string brief)
    {
        var bytes = new System.Text.UTF8Encoding(false).GetBytes(brief);
        for (var number = 1; ; number++)
        {
            var name = number == 1 ? BlueprintContract.IdeaFile : $"{Path.GetFileNameWithoutExtension(BlueprintContract.IdeaFile)}-{number}{Path.GetExtension(BlueprintContract.IdeaFile)}";
            var path = Path.Combine(root, name);
            if (File.Exists(path))
            {
                // A reopened blueprint holds the trimmed idea; the file written the first time (untrimmed) is the same idea.
                if (File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes) || File.ReadAllText(path).AsSpan().Trim().SequenceEqual(brief.AsSpan().Trim())) return name;
                continue;
            }
            var temporary = path + ".tmp";
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, false);
            return name;
        }
    }

    private static BlueprintSource ResolveSource(string root, BlueprintSource source)
    {
        if (source is BlueprintIdea idea)
        {
            if (idea.Brief.Trim() is not { Length: > 0 } brief) throw new ArgumentException("Describe what you want to build first.");
            return brief.Length <= BlueprintContract.MaxIdeaLength ? new BlueprintIdea(brief)
                : throw new ArgumentException(BlueprintContract.IdeaTooLong(brief.Length));
        }
        if (source is BlueprintProduct) return source;
        var spec = (BlueprintSpec)source;
        var absolute = Path.GetFullPath(spec.Path, root);
        var path = Path.GetRelativePath(root, absolute);
        if (path is "." or ".." || path.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(path))
            throw new ArgumentException("Choose a document inside this project.");
        if (!File.Exists(absolute)) throw new ArgumentException($"There is no file at {path}.");
        return new BlueprintSpec(path);
    }
}