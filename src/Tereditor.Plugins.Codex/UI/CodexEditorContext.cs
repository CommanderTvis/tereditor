using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Codex.UI;

/// <summary>
/// The editor projection Codex's <c>/ide</c> reads: open file editors, the active one and its selection, retained per
/// workspace so focusing a terminal keeps its context. Diff views carry their selected source-side path and text; a closed editor drops its selection.
/// </summary>
public static class CodexEditorContext
{
    /// <summary>Codex positions are zero-based; editor selections are one-based, converted here exactly once.</summary>
    public static CodexIdeContext Build(IReadOnlyList<EditorRef> editors, EditorRef? active, EditorSelection? selection)
    {
        var files = editors.Where(editor => editor.Path.Length > 0).ToArray();
        static CodexIdeFile Descriptor(EditorRef editor) => new(editor.Path.Split('/', '\\')[^1], editor.Path);
        var current = files.FirstOrDefault(editor => editor.Id == active?.Id);
        return new([.. files.Select(Descriptor)])
        {
            ActiveFile = current is null ? null : new CodexIdeActiveFile(Descriptor(current).Label, current.Path,
                new(new(Math.Max(0, (selection?.StartLine ?? 1) - 1), Math.Max(0, (selection?.StartColumn ?? 1) - 1)),
                    new(Math.Max(0, (selection?.EndLine ?? 1) - 1), Math.Max(0, (selection?.EndColumn ?? 1) - 1))),
                selection?.Text ?? "")
        };
    }

    /// <summary>Answers the host's IDE requests for the workspace this app is showing.</summary>
    public static void Register(IPluginUIContext context)
    {
        var tracker = new EditorContextTracker(context);
        context.Subscribe(CodexContract.IdeRequest, request =>
        {
            // The fork answers once per frontend, each with its own focus. Here the active window answers for its
            // workspace and is focused only while the app is; a background window showing the workspace answers
            // unfocused, so the host's 1200 ms fallback still finds it when the active window shows another.
            // The open tabs are those of all windows, not only the answering one's.
            if (tracker.Read(request.WorkspaceId) is not { } shown) return;
            var ideContext = Build(shown.Editors, shown.Active, shown.Selection);
            var focused = shown.Focused;
            _ = Reply();

            async Task Reply()
            {
                try { await context.RequestAsync(CodexContract.IdeReply, new CodexIdeReply(request.RequestId, request.WorkspaceId, focused, ideContext)); }
                catch (Exception) { }
            }
        });
    }
}