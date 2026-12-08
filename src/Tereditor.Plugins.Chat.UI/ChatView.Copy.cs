using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Chat.UI;

internal sealed partial class ChatView
{
    bool IChatRowActions.CanCopyConversation => true;

    private CancellationTokenSource? copyJob;

    /// <summary>The conversation text as "Copy Whole Conversation" would put it on the clipboard. Reads the items, so folded and off-screen rows are in it.</summary>
    internal async Task<string> ConversationTextAsync(CancellationToken cancel = default)
    {
        var items = transcript.AllItems();
        // A tool output the wire cut is fetched whole first, so the copy is never silently short.
        var cut = ChatConversationText.NeedingFull(items, id => transcript.HasFull(id) ? transcript.Row(id)?.Full : null);
        var fetched = new Dictionary<string, string>();
        foreach (var tool in cut)
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                var detail = await env.Client.RequestAsync(ChatContract.ItemDetail, new ChatDetailParams(workspaceId, chatId, tool.Id));
                fetched[tool.Id] = detail.Text;
            }
            catch (Exception error) when (error is not OperationCanceledException) { env.Notify(PluginNotificationKind.Error, "Couldn't load a full output", ChatErrors.Text(error)); }
        }
        // The transcript belongs to the UI thread: the whole outputs it already holds are read here, before formatting moves off it.
        foreach (var tool in items.OfType<ChatToolItem>())
            if (!fetched.ContainsKey(tool.Id) && transcript.HasFull(tool.Id) && transcript.Row(tool.Id)?.Full is { } known) fetched[tool.Id] = known;
        return await Task.Run(() => ChatConversationText.FormatAsync(items, id => fetched.GetValueOrDefault(id), cancel), cancel);
    }

    async Task IChatRowActions.CopyConversationAsync()
    {
        copyJob?.Cancel();
        using var source = copyJob = new CancellationTokenSource();
        try
        {
            if (ChatConversationText.NeedingFull(transcript.AllItems(), id => transcript.HasFull(id) ? transcript.Row(id)?.Full : null).Count > 0)
                env.Notify(PluginNotificationKind.Info, "Copying the conversation", "Loading the full tool outputs first.");
            var text = await ConversationTextAsync(source.Token);
            if (source.IsCancellationRequested || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
            await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, text);
            env.Notify(PluginNotificationKind.Info, "Copied the conversation", $"{text.Length:N0} characters.");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { env.Notify(PluginNotificationKind.Error, "Couldn't copy the conversation", ChatErrors.Text(error)); }
        finally { if (ReferenceEquals(copyJob, source)) copyJob = null; }
    }
}