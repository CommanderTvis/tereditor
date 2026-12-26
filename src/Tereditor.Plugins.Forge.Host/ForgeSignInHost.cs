using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Forge.Host;

/// <summary>Registers the sign-in methods of a forge's host half. The forge gives the work; every change of its logins is told to all clients, so the Forge pane and the rows read them again.</summary>
public static class ForgeSignInHost
{
    /// <param name="context">The plugin's host context.</param>
    /// <param name="logins">Reads the accounts.</param>
    /// <param name="signIn">One sign-in, as <see cref="ForgeSignInFlows"/> runs it.</param>
    /// <param name="signOut">Removes one account.</param>
    /// <param name="changed">Reads the logins again inside the host half and drops what it remembered, before the clients are told.</param>
    /// <param name="fix">Which button helps against a problem.</param>
    /// <param name="offers">Which servers of the remotes could be signed in to.</param>
    public static PluginDisposer Register(IPluginHostContext context, Func<CancellationToken, Task<ForgeLogins>> logins,
        Func<ForgeStartSignIn, Action<string, string>, CancellationToken, Task<string>> signIn, Func<string, Task<ForgeChangeResult>> signOut, Func<Task> changed,
        Func<ForgeFixQuery, CancellationToken, Task<ForgeFix>> fix, Func<ForgeRemotesParams, CancellationToken, Task<ForgeSignInOffers>> offers)
    {
        async Task ChangedAsync()
        {
            await changed();
            // Also when the list of logins is the same: one that was refused may work now.
            context.Publish(ForgeMethods.RemotesChanged, new ForgeRemotesChanged());
        }
        var flows = new ForgeSignInFlows(signIn, ChangedAsync, message => context.Log.Warn(message));
        context.Method(ForgeSignInMethods.Logins, async (_, _, ct) => await logins(ct));
        context.Method(ForgeSignInMethods.Start, (p, _, _) => ValueTask.FromResult(flows.Start(p)));
        context.Method(ForgeSignInMethods.Flow, (p, _, _) => ValueTask.FromResult(flows.Read(p)));
        context.Method(ForgeSignInMethods.SignOut, async (p, _, _) =>
        {
            // Also after a failure: the tool may have done half of it.
            try { return await signOut(p.LoginId); }
            finally { await ChangedAsync(); }
        });
        context.Method(ForgeSignInMethods.Fix, async (p, _, ct) => await fix(p, ct));
        context.Method(ForgeSignInMethods.Offers, async (p, _, ct) => await offers(p, ct));
        return () => { flows.Dispose(); return ValueTask.CompletedTask; };
    }
}
