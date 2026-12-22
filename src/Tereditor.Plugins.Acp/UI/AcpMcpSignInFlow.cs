using System.Diagnostics;

using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>
/// The client's part of an MCP server's sign-in, shared by the row in the Capabilities tab and the chat's card: ask the host to start it, then
/// open the page it answers in this computer's browser. Only a click runs it. The browser comes back to a port on the host's computer, so it works
/// only where the host is this computer.
/// </summary>
internal static class AcpMcpSignInFlow
{
    public const string ElsewhereNote = "Sign in on the computer that runs tereditor's host. The browser can only come back to that computer.";

    /// <summary>Opens a checked address in the browser; a check replaces it.</summary>
    internal static Action<Uri> OpenBrowser { get; set; } = uri => Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();

    /// <summary>Whether the host runs on this computer.</summary>
    public static bool Here(IPluginUIContext context) => context.RevealLabel() is not null;

    /// <summary>
    /// Starts the sign-in, off the UI thread. True when the browser opened, false when the server asks for no sign-in; a failure is thrown with a
    /// sentence for the user, and a page that could not be opened ends the sign-in.
    /// </summary>
    public static Task<bool> StartAsync(IPluginUIContext context, string server) => Task.Run(async () =>
    {
        var started = await context.RequestAsync(AcpContract.StartMcpSignIn, new AcpMcpSignInParams(server));
        if (started.Url.Length == 0) return false;
        try
        {
            // The address comes from the server's own documents and goes to the system: nothing but a web page is ever opened.
            if (!Uri.TryCreate(started.Url, UriKind.Absolute, out var page) || !(page.Scheme == Uri.UriSchemeHttps || page.Scheme == Uri.UriSchemeHttp && page.IsLoopback))
                throw new InvalidOperationException("The sign-in page has no usable address.");
            OpenBrowser(page);
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or PlatformNotSupportedException)
        {
            await context.RequestAsync(AcpContract.CancelMcpSignIn, new AcpMcpSignInParams(server));
            throw new InvalidOperationException("tereditor could not open your browser. " + error.Message);
        }
        return true;
    });
}