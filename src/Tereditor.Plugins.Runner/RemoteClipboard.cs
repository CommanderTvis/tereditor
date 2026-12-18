using Avalonia.Input;
using Avalonia.Input.Platform;

namespace Tereditor.Plugins.Runner;

/// <summary>
/// The plugin process's clipboard, text only. What the plugin copies goes to the client that last gave it input
/// (<see cref="Copied"/>), which puts it on the app's clipboard; what it pastes is the text that client pushed when the
/// user focused the plugin or pressed the paste shortcut in it. The plugin never reads the app's clipboard by itself.
/// </summary>
internal sealed class RemoteClipboard : IClipboardImpl, IClipboard
{
    /// <summary>Text the plugin may copy at once: 1 MiB of characters.</summary>
    public const int MostText = 1024 * 1024;

    public static RemoteClipboard Shared { get; } = new();

    /// <summary>The clipboard Avalonia hands the plugin's controls.</summary>
    public static IClipboard Clipboard => Shared;

    private string? text;

    /// <summary>Sends the copied text on; set by the surface renderer.</summary>
    public Action<string>? Copied { get; set; }

    /// <summary>The client's clipboard text, pushed with its input.</summary>
    public void Pushed(string value) => text = value.Length <= MostText ? value : null;

    public Task ClearAsync()
    {
        text = null;
        return Task.CompletedTask;
    }

    public async Task SetDataAsync(IAsyncDataTransfer? data)
    {
        if (data is null)
        {
            text = null;
            return;
        }
        if (await data.TryGetTextAsync() is not { Length: <= MostText } copied) return;
        text = copied;
        Copied?.Invoke(copied);
    }

    public Task FlushAsync() => Task.CompletedTask;

    public Task<IAsyncDataTransfer?> TryGetInProcessDataAsync() => TryGetDataAsync();

    public Task<IAsyncDataTransfer?> TryGetDataAsync()
    {
        if (text is not { } value) return Task.FromResult<IAsyncDataTransfer?>(null);
        var data = new DataTransfer();
        data.Add(DataTransferItem.CreateText(value));
        return Task.FromResult<IAsyncDataTransfer?>(data);
    }
}