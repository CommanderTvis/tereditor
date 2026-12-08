using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Antigravity.Host;

/// <summary>
/// The Antigravity child's host half: registers its profile with ACP when it activates and withdraws it when it stops, so switching it off
/// takes its instructions and pane sections away at once. ACP is its dependency, so it activates after ACP and stops before it.
/// </summary>
public sealed class AntigravityHost : PluginHostModule
{
    public override PluginContract Contract => AntigravityManifest.Contract;

    public override async ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context)
    {
        var acp = context.Dependency(AcpContract.Contract);
        await acp.RequestAsync(AcpContract.ChildRegister, AntigravityProfile.Profile);
        return async () =>
        {
            try { await acp.RequestAsync(AcpContract.ChildWithdraw, new AcpChildWithdraw(AntigravityManifest.Id)); }
            catch (PluginCallException) { }
        };
    }
}