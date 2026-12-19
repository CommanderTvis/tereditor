using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Host.Abstractions;
using Tereditor.UI.Docking;
using Tereditor.UI.Editor;
using Tereditor.UI.Rendering;
using Tereditor.UI.Resources;

namespace Tereditor.UI;

public sealed partial class WorkbenchWindow
{
    // The renderer each tab chose and that renderer's view state, by owning workspace and tab.
    private readonly Dictionary<string, TabView> tabViews = [];
    private ResourceRegistry? resources;

    internal ResourceRegistry Renderers => resources ??= BuildResources();

    private ResourceRegistry BuildResources()
    {
        var registry = new ResourceRegistry();
        BundledRenderers.Register(registry);
        registry.Register(new(ResourceRegistry.Code, "Source", new(Text: true), 100) { View = CodeBody, DiffsInPane = true });
        registry.Register(new(ResourceRegistry.Markdown, "Preview", new(Glob: ["*.md", "*.markdown"], Text: true), 110)
        {
            View = view => new MarkdownPreviewBody(view, text =>
            {
                var document = new MarkdownDocumentView(text, view.Resource.Path, MarkdownContexts.For(sessions.For(view.Resource.Workspace), Preferences, FollowLink, SpecLink()), _ => CodeBody(view));
                if (Tereditor.Scintilla.ScintillaEditor.IsSupported)
                    document.EnableFrontmatterEditing(next =>
                    {
                        if (document.EnsureSource() is not CodeDocumentView code) return;
                        var previous = code.Editor.Text;
                        var prefix = 0;
                        while (prefix < previous.Length && prefix < next.Length && previous[prefix] == next[prefix]) prefix++;
                        if (prefix > 0 && prefix < previous.Length && char.IsLowSurrogate(previous[prefix]) && char.IsHighSurrogate(previous[prefix - 1])) prefix--;
                        var suffix = 0;
                        while (suffix < previous.Length - prefix && suffix < next.Length - prefix && previous[^(suffix + 1)] == next[^(suffix + 1)]) suffix++;
                        if (suffix > 0 && suffix < previous.Length && char.IsLowSurrogate(previous[previous.Length - suffix]) && char.IsHighSurrogate(previous[previous.Length - suffix - 1])) suffix--;
                        code.Editor.ReplaceRange(prefix, previous.Length - prefix - suffix, next.Substring(prefix, next.Length - prefix - suffix));
                    });
                void ObservePreview()
                {
                    ReportSelections(document.Preview, new DockTab(view.TabId, Path.GetFileName(view.Resource.Path), "markdown", view.Resource.Path));
                    OfferFileActions(document.Preview, view.Resource.Path);
                }
                document.PreviewChanged += ObservePreview;
                ObservePreview();
                return document;
            }),
            Diff = RenderMergedAsync
        });
        registry.Register(new("tereditor/pdf", "PDF", new(Glob: ["*.pdf"]), 120)
        {
            View = view => new Resources.Pdf.PdfPreview(
                token => workbench.ReadWorkspaceFileAsync(view.Resource.Workspace, view.Resource.Path, token),
                handler => workbench.ObserveFileRevision(view.Resource.Workspace, view.Resource.Path, handler))
        });
        return registry;
    }

    private static CodeDocumentView? EditableDocument(Control? content) => content as CodeDocumentView
        ?? (content as ResourcePane)?.Find<CodeDocumentView>()
        ?? (content as MarkdownDocumentView)?.Source as CodeDocumentView;

    internal T? Body<T>(string key) where T : class => documentContent.GetValueOrDefault(key) switch
    {
        T direct => direct,
        ResourcePane pane => pane.Find<T>(),
        _ => null
    };

    // The rendered Markdown view builds a control per block, so a document past its limit keeps only the editor.
    private IReadOnlyList<ResourceRenderer> ViewCandidates(ResourceDescriptor resource, FileDocument document)
    {
        var candidates = Renderers.Resolve(resource, ResourceIntent.View).Where(renderer =>
            renderer.Id != ResourceRegistry.Markdown || document.Text.Length <= ViewerLimits.RenderedMarkdown || !Tereditor.Scintilla.ScintillaEditor.IsSupported).ToArray();
        return candidates.Any(renderer => renderer.Id == ResourceRegistry.Markdown)
            ? [.. candidates.Where(renderer => renderer.Id != ResourceRegistry.Code)] : candidates;
    }

    // A host that predates content metadata still sends a picture's bytes; describe them by the file name.
    private static ContentMetadata? Described(FileDocument document) => document.Info ??
        (document.ImageData is { } data ? new("", data.Length, false, ResourceRegistry.InferredMime(document.Path) ?? "image/png") : null);

    private ResourceContent FileContent(FileDocument document)
    {
        var session = host;
        return ResourceContent.Of(Described(document), document.Text,
            token => document.ImageData is { } data ? Task.FromResult(data) : ReadBytesAsync(session, document.Path, null, document.Info?.Sha256, token));
    }

    // The hash is the identity: bytes that moved since the metadata was read are not what the view describes. The session is
    // the one of the workspace the content was described in, however late the viewer asks for the bytes.
    private static async Task<byte[]> ReadBytesAsync(IProjectServices session, string path, string? revision, string? hash, CancellationToken token)
    {
        var content = await Task.Run(async () => await session.ReadContentBytesAsync(path, revision, token), token);
        return string.IsNullOrEmpty(hash) || content.Info.Sha256 == hash ? content.Data : throw new IOException("The file changed since it was opened.");
    }

    private void WriteTabView(string key, TabView view)
    {
        if (LiveDocuments().Contains(DocumentOwner(key))) tabViews[key] = view;
    }

    private Control FileBody(FileDocument document, DockTab tab, string key)
    {
        if (document.Text.Length > ViewerLimits.Scintilla) return ViewerLimits.TooLarge("file", document.Text.Length);
        var resource = ResourceRegistry.Describe(workspaceRoot, tab.Path, Described(document));
        return new ResourcePane(ViewCandidates(resource, document), resource, tab.Id, FileContent(document),
            () => tabViews.GetValueOrDefault(key) ?? new(), view => WriteTabView(key, view), document.ReadOnlyNotice);
    }

    private Control CodeBody(ResourceView view)
    {
        var key = view.Resource.Workspace + ":" + view.TabId;
        var document = documents[key];
        var hasPreview = view.TabId.StartsWith("markdown:", StringComparison.Ordinal) && document.Text.Length <= ViewerLimits.RenderedMarkdown;
        if (!Tereditor.Scintilla.ScintillaEditor.IsSupported)
            return new PlainSourceBody(document.Text) { Name = hasPreview ? "MarkdownSource" : null };
        var code = CodeDocument(document, view.TabId, key, !hasPreview);
        if (hasPreview)
        {
            code.Editor.Name = "MarkdownSource";
            code.Editor.TextChanged += (_, _) =>
            {
                if (documentContent.GetValueOrDefault(key) is ResourcePane pane)
                    pane.Reload(view.Resource, ResourceContent.Of(Described(document), code.Editor.Text,
                        token => ReadBytesAsync(sessions.For(view.Resource.Workspace), document.Path, null, document.Info?.Sha256, token)), code);
            };
        }
        return code;
    }

    /// <summary>Shows a reloaded file in its open body, keeping every view that can take the new content.</summary>
    private bool ReloadFileBody(string key, DockTab tab, FileDocument file)
    {
        if (documentContent.GetValueOrDefault(key) is not ResourcePane pane) return false;
        var resource = ResourceRegistry.Describe(workspaceRoot, tab.Path, Described(file));
        var candidates = ViewCandidates(resource, file);
        // The fallback view changes when a file turns from bytes to text and back; the view on screen stays if it still fits.
        if (file.Text.Length > ViewerLimits.Scintilla || !pane.Keeps(candidates)) return false;
        pane.Offer(candidates);
        var editor = pane.Find<CodeDocumentView>();
        if (editor is not null && !editor.Reload(file.Text)) return true;
        documents[key] = file;
        pane.Reload(resource, FileContent(file), editor);
        // Beside a Markdown preview the plain source is that view's child, which the pane does not reload.
        pane.Find<PlainSourceBody>()?.Reload(FileContent(file));
        return true;
    }

    private void ScrollToAnchor(string key, string anchor)
    {
        if (documentContent.GetValueOrDefault(key) is not ResourcePane pane || !pane.Candidates.Contains(ResourceRegistry.Markdown)) return;
        pane.Select(ResourceRegistry.Markdown);
        Dispatcher.UIThread.Post(() => pane.Find<MarkdownPreviewBody>()?.ScrollToAnchor(anchor), DispatcherPriority.Loaded);
    }
}