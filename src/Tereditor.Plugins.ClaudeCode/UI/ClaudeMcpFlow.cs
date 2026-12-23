using System.Diagnostics;

using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.ClaudeCode.UI;

/// <summary>
/// The client's part of an action on an MCP server, shared by the Capabilities tab's rows and the chat's card: ask the host, then open the page it
/// answers in this computer's browser. Only a click runs it.
/// </summary>
internal static class ClaudeMcpFlow
{
    public const string ElsewhereNote = "Sign in on the computer that runs tereditor's host. The browser can only come back to that computer.";

    /// <summary>Opens a checked address in the browser; a check replaces it.</summary>
    internal static Action<Uri> OpenBrowser { get; set; } = page => Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true })?.Dispose();

    /// <summary>
    /// Whether a sign-in to this server can finish here. A claude.ai connector signs in on claude.ai, from any computer; for the other servers the
    /// browser comes back to a port on the host's computer.
    /// </summary>
    public static bool CanSignIn(string server, bool hostIsHere) => hostIsHere || ClaudeMcpActions.LooksLikeConnector(server);

    /// <summary>Runs one action off the UI thread; null when the host took it (the server's row says how it went), else a sentence for the user.</summary>
    public static async Task<string?> RunAsync(IPluginUIContext context, ClaudeMcpActionParams action)
    {
        if (action.Action == ClaudeMcpAction.SignIn && !CanSignIn(action.Server, context.RevealLabel() is not null)) return ElsewhereNote;
        return await RunAsync(asked => Task.Run(() => context.RequestAsync(ClaudeCodeContract.McpAct, asked).AsTask()), action);
    }

    internal static async Task<string?> RunAsync(Func<ClaudeMcpActionParams, Task<ClaudeMcpActionResult>> request, ClaudeMcpActionParams action)
    {
        try
        {
            var answer = await request(action);
            if (answer.Url.Length == 0) return null;
            try
            {
                // The host checked it too, but this is where it reaches the system.
                var page = ClaudeMcpPage.Check(answer.Url, answer.Connector);
                await Task.Run(() => OpenBrowser(page));
                return null;
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or PlatformNotSupportedException)
            {
                await request(action with { Action = ClaudeMcpAction.CancelSignIn });
                // The system's own message can name the address, which stays out of the UI.
                return error is InvalidOperationException ? error.Message : "tereditor could not open your browser.";
            }
        }
        catch (Exception error) when (error is not OperationCanceledException) { return ClaudeParts.ErrorText(error); }
    }

    /// <summary>The handler of the buttons on a chat's servers card.</summary>
    public static Task<string?> ChatRequestAsync(IPluginUIContext context, string request) =>
        ClaudeMcpActionParams.Decode(request) is { } action ? RunAsync(context, action) : Task.FromResult<string?>("That button is not known.");
}