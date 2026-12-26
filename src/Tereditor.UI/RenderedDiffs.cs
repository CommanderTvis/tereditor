using Avalonia.Controls;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Plugins.Api.UI;
using Tereditor.UI.Docking;
using Tereditor.UI.Editor;
using Tereditor.UI.Rendering;
using Tereditor.UI.Resources;

namespace Tereditor.UI;

public sealed partial class WorkbenchWindow
{
    /// <summary>Merges two Markdown sources for a rendered diff; runs on a thread-pool thread.</summary>
    public Func<string, string, CancellationToken, string> RenderedDiffMerge { get; set; } = MarkdownDiff.Merge;

    private DiffView DiffDocument(FileDocument document, DockTab tab, string key, DiffTriage? triage = null, bool naturalHeight = false, bool embedded = false)
    {
        // Bytes, and text that may be a Git LFS pointer, are described by their sides' metadata, which only the host
        // knows; any other text diff is described by its path.
        var described = DiffView.IsBinaryDiff(document.Text) || document.Text.Contains("version https://git-lfs.github.com/spec/v1\n", StringComparison.Ordinal);
        // A submodule's commit is drawn from its sides too, and has no lines to revert.
        var submodule = DiffView.IsSubmoduleDiff(document.Text);
        described |= submodule;
        var view = new DiffView(document.Text, tab.Path, LineWidths.File(Preferences.FileLineWidth, Preferences.FileLineWidthBounded),
            described ? null : DiffChoices(tab, key, new(workspaceRoot, tab.Path, ResourceRegistry.InferredMime(tab.Path), true, null), null),
            tabViews.GetValueOrDefault(key)?.RendererId, id => WriteTabView(key, new(id)), pending: described,
            revert: submodule ? null : DiffRevert(tab, key), canRevert: state.Supports(HostProtocol.ChangeWritePath), triage: triage, naturalHeight: naturalHeight, embedded: embedded,
            guard: DiffGuard(tab, key), softWrap: state.Current.Settings.DiffSoftWrap, language: DiffLanguage(tab));
        var workspace = workspaceRoot;
        view.SelectionChanged += (path, selection) => ReportDiffSelection(workspace, tab, path, selection);
        if (described) _ = DescribeDiffAsync(view, tab, key);
        return view;
    }

    // A diff resolves language requests against its file as it is now. Its modified side is the working file for the
    // scopes Revert covers; any other side (the index, a commit) is read whole and matched to the file line by line.
    private DiffLanguage DiffLanguage(DockTab tab, Func<CancellationToken, Task<string>>? modified = null)
    {
        var workspace = workspaceRoot;
        var session = host;
        var path = tab.Path;
        var working = modified is null && ModifiesWorkingFile(tab);
        return new(session, workspace, path, working,
            modified ?? (async token => working
                ? (await session.ReadFileAsync(path, token)).Text
                : (await session.GetDiffSidesAsync(path, tab.Scope, tab.Comparison, token)).Modified),
            () => OpenEditor(workspace, path),
            item => workspaceRoot == workspace ? OpenLanguageDocumentAsync(item) : Task.CompletedTask);
    }

    /// <summary>The open editor of <paramref name="path"/> in <paramref name="workspace"/>, whose buffer is what its language server reads.</summary>
    private CodeDocumentView? OpenEditor(string workspace, string path) =>
        documentContent.Where(pair => pair.Key.StartsWith(workspace + ":", StringComparison.Ordinal)).Select(pair => EditableDocument(pair.Value))
            .FirstOrDefault(view => view is { IsDisposed: false } && view.Workspace == workspace && view.FilePath == path);

    // Show diff anyway is remembered per diff tab and per review section, for this window's session.
    private readonly Dictionary<string, DiffGuardMemory> diffGuards = [];

    internal int DiffGuardCount => diffGuards.Count;

    internal DiffGuardMemory DiffGuard(DockTab tab, string key)
    {
        if (diffGuards.TryGetValue(key, out var memory)) return memory;
        var path = tab.Path;
        return diffGuards[key] = new DiffGuardMemory(DiffRevert(tab, key) is null ? null : () => _ = OpenDocumentAsync(path, keep: true));
    }

    private IReadOnlyList<DiffChoice> DiffChoices(DockTab tab, string key, ResourceDescriptor resource, DiffSides? known) =>
        [.. Renderers.Resolve(resource, ResourceIntent.Diff).Select(renderer => renderer.Diff is not { } render
            ? new DiffChoice(renderer.Id, renderer.Label, null)
            : new DiffChoice(renderer.Id, renderer.Label, async token =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
                var session = sessions.For(resource.Workspace);
                var sides = known ?? await Task.Run(async () => await session.GetDiffSidesAsync(tab.Path, tab.Scope, tab.Comparison, linked.Token), linked.Token);
                var state = tabViews.GetValueOrDefault(key);
                var content = await render(new(resource, tab.Id,
                    DiffSide(session, tab.Path, sides.OriginalInfo, sides.Original, sides.OriginalRevision),
                    DiffSide(session, tab.Path, sides.ModifiedInfo, sides.Modified, sides.ModifiedRevision),
                    state is null || state.RendererId is null || state.RendererId == renderer.Id ? state?.ViewState : null,
                    value => WriteTabView(key, new(renderer.Id, value))) { OriginalPath = DiffView.OriginalFilePath(documents.GetValueOrDefault(key)?.Text ?? "", tab.Path) }, linked.Token);
                linked.Token.ThrowIfCancellationRequested();
                return content;
            }))];

    private static ResourceContent DiffSide(IProjectServices session, string path, ContentMetadata? info, string text, string? revision) =>
        ResourceContent.Of(info, text, token => ReadBytesAsync(session, path, revision, info?.Sha256, token));

    // Bytes have no line counts: the card says what happened to the file and how big it is.
    private static string? ByteSummary(ContentMetadata original, ContentMetadata modified)
    {
        if (original.IsText && modified.IsText) return null;
        static string Size(ContentMetadata info) => ResourceCards.Bytes(info.ByteLength ?? 0);
        return original.Sha256 is null ? "Added · " + Size(modified)
            : modified.Sha256 is null ? "Deleted · " + Size(original)
            : "Modified · " + (original.ByteLength == modified.ByteLength ? Size(modified) : Size(original) + " → " + Size(modified));
    }

    private static string SidesIdentity(DiffSides sides) => sides.Submodule is { } submodule
        ? $"submodule:{submodule.Kind}:{submodule.OldCommit}:{submodule.NewCommit}:{submodule.Known}:{submodule.AddedCount}:{submodule.RemovedCount}"
        : sides.OriginalInfo?.Sha256 + ":" + sides.ModifiedInfo?.Sha256;

    private async Task DescribeDiffAsync(DiffView view, DockTab tab, string key)
    {
        // A refresh this supersedes was also reading the text, so this one reads it in its place.
        try { await RefreshDiffAsync(view, tab, key, DocumentRequest(key).Pending, lifetime.Token); }
        catch (Exception error) when (error is not OperationCanceledException) { Console.Error.WriteLine(error); }
    }

    // One read of a diff: its text when asked for, and its sides or why they could not be read.
    private sealed record DiffRead(string? Text, DiffSides? Sides = null, string? Failure = null);

    // Reads what a diff tab or review section shows, its text and, for a diff drawn from its sides, their metadata, then
    // applies both at once, unless a newer read of the same document started meanwhile.
    private async Task RefreshDiffAsync(DiffView? view, DockTab tab, string key, bool text, CancellationToken scope)
    {
        var request = projectRequest;
        var session = host;
        // Git's notice for a byte diff does not change with the bytes; the sides' hashes do.
        var described = view is { DescribedBySides: true };
        await DocumentRequest(key).RunAsync(async token =>
        {
            var diff = text ? await Task.Run(async () => await session.GetDiffAsync(tab.Path, tab.Scope, tab.Comparison, token), token) : null;
            if (!described) return new DiffRead(diff);
            try { return new DiffRead(diff, await Task.Run(async () => await session.GetDiffSidesAsync(tab.Path, tab.Scope, tab.Comparison, token), token)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException || RemoteErrors.IsTransport(error))
            {
                return new DiffRead(diff, Failure: "Could not load this file's bytes: " + error.Message);
            }
        }, loaded =>
        {
            if (request != projectRequest) return;
            if (view is not null && IsCurrentDiff(key, view))
            {
                if (loaded.Failure is { } failure) view.ShowError(failure);
                else if (loaded.Sides is { } sides) ShowDiffSides(view, tab, key, sides);
            }
            if (loaded.Text is not { } diff || !LiveDocuments().Contains(key) || !documents.TryGetValue(key, out var current) || current.Text == diff) return;
            documents[key] = new(tab.Path, diff);
            if (documentContent.GetValueOrDefault(key) is DiffView shown) shown.Update(diff);
        }, scope);
    }

    private void ShowDiffSides(DiffView view, DockTab tab, string key, DiffSides sides)
    {
        if (view.Identity == SidesIdentity(sides)) return;
        if (sides.Submodule is { } submodule)
        {
            view.SetChoices([new("submodule", "Submodule", _ => Task.FromResult<Control?>(new SubmoduleDiffCard(submodule)))], null, SidesIdentity(sides),
                submodule.Kind switch { "conflict" => "conflict", "repository" => "repository", _ => SubmoduleDiffCard.Move(submodule.OldCommit, submodule.NewCommit) });
            return;
        }
        var original = sides.OriginalInfo ?? new(null, null, true, null);
        var modified = sides.ModifiedInfo ?? new(null, null, true, null);
        var named = modified.Sha256 is null ? original : modified;
        var resource = ResourceRegistry.Describe(workspaceRoot, tab.Path, named) with { IsText = original.IsText && modified.IsText };
        view.SetChoices(DiffChoices(tab, key, resource, sides), tabViews.GetValueOrDefault(key)?.RendererId, SidesIdentity(sides), ByteSummary(original, modified));
    }

    private async Task<Control?> RenderMergedAsync(ResourceDiff diff, CancellationToken token)
    {
        if (diff.Original is ResourceContent.Bytes || diff.Modified is ResourceContent.Bytes) return null;
        string original = (diff.Original as ResourceContent.Text)?.Value ?? "", modified = (diff.Modified as ResourceContent.Text)?.Value ?? "";
        if (original.Length + modified.Length > ViewerLimits.RenderedMarkdown) return null;
        var merge = RenderedDiffMerge;
        // The runs the reader expanded are the tab's view state for this renderer.
        var expanded = diff.ViewState as HashSet<string> ?? [];
        var sourceLines = new List<((int Start, int End)? Old, (int Start, int End)? New)>();
        var (parsed, focus) = await Task.Run(() =>
        {
            var merged = merge == MarkdownDiff.Merge
                ? MarkdownDiff.MergeWithSourceLines(original, modified, (oldLines, newLines) => sourceLines.Add((oldLines, newLines)), token)
                : merge(original, modified, token);
            var document = MarkdownPreview.Parse(merged);
            return (document, DiffFocus.Create(original, merged, document, expanded, () => diff.SaveViewState(expanded), token));
        }, token);
        token.ThrowIfCancellationRequested();
        var preview = new MarkdownPreview(parsed, diff.Resource.Path, MarkdownContexts.For(sessions.For(diff.Resource.Workspace), Preferences, FollowLink), renderDiagrams: true, focus, Frontmatter.Parse(modified), Frontmatter.Parse(original))
        { Name = "RenderedDiff" };
        var workspace = diff.Resource.Workspace;
        var tab = new DockTab(diff.TabId, "", "diff", diff.Resource.Path);
        preview.SelectionChanged += _ =>
        {
            var text = preview.SelectedText;
            var spans = preview.SelectedLines is { } lines
                ? sourceLines.Skip(Math.Max(0, lines.Start - 1)).Take(lines.End - lines.Start + 1).ToArray() : [];
            var originalOnly = spans.Length > 0 && spans.All(span => span.New is null);
            var ranges = spans.Select(span => originalOnly ? span.Old : span.New).OfType<(int Start, int End)>().ToArray();
            ReportDiffSelection(workspace, tab, originalOnly ? diff.OriginalPath ?? diff.Resource.Path : diff.Resource.Path, text.Length == 0 || ranges.Length == 0 ? null
                : new(ranges.Min(range => range.Start), 1, ranges.Max(range => range.End) + 1, 1, text));
        };
        return preview;
    }
}