using Avalonia.Controls;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Plugins;

namespace Tereditor.UI.Panels;

/// <summary>Signing in from the Forge pane (W28): the lines that name a problem or a server without a login carry the button that helps. The pane asks with its other question and hears of a changed login the same way.</summary>
internal sealed partial class ForgePane
{
    // Part of one forge's answer: the servers it could sign in to. Failing at that costs nothing but the buttons.
    private static async Task<IReadOnlyList<string>> ServersAsync(PluginRow<RepoHostUIRegistration> row, string current, CancellationToken token)
    {
        if (row.Value.Forge?.SignIn is not { } signIn) return [];
        try { return await signIn.Offers(current, token).AsTask().WaitAsync(token); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!token.IsCancellationRequested) Console.Error.WriteLine($"Forge pane: {row.PluginId} could not list servers: {error.Message}");
            return [];
        }
    }

    private RepoHostForgeSignIn? SignInOf(string plugin) => Providers().FirstOrDefault(row => row.PluginId == plugin)?.Value.Forge?.SignIn;

    // A forge that failed has its own line, which comes first.
    private (string Plugin, string Address)[] SignedOut() =>
        [.. answers.Where(entry => entry.Value.Problem is null).OrderBy(entry => entry.Key, StringComparer.Ordinal).SelectMany(entry => entry.Value.Servers.Select(address => (entry.Key, address)))];

    /// <summary>The forge's own button against the problem it gave, beside Retry; null when it has none.</summary>
    private Control? Help(string plugin)
    {
        if (answers.GetValueOrDefault(plugin)?.Problem is not { Length: > 0 } problem || SignInOf(plugin) is not { } signIn) return null;
        try { return signIn.Help(foundFor, problem); }
        catch (Exception error) when (error is not OutOfMemoryException) { Console.Error.WriteLine("Forge pane callback failed: " + error.Message); return null; }
    }

    private Grid SignInNote((string Plugin, string Address) server)
    {
        var host = Uri.TryCreate(server.Address, UriKind.Absolute, out var uri) ? uri.Authority : server.Address;
        var button = Ui.Button("Sign in", () => SignInOf(server.Plugin)?.Open(server.Address));
        button.Name = "ForgeSignInOffer"; button.Tag = server.Address;
        ToolTip.SetTip(button, server.Address);
        return Note("ForgeSignedOut_" + server.Plugin, Trouble(server.Plugin, "You are not signed in to " + host + "."), button);
    }
}