using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Freehand;

/// <summary>
/// Freehand (https://github.com/microsoft/FreeHand), a child of the ACP plugin (src/Tereditor.Plugins.Acp/Children.SPEC.md) with its own launcher:
/// it runs Freehand in a terminal and as an ACP chat, in a Freehand home tereditor owns, with tereditor's tools and instructions (SPEC.md).
/// </summary>
public static class FreehandManifest
{
    public const string Id = "freehand";
    public const string Icon = "asset:freehand.svg";

    public static readonly PluginManifest Manifest = new(Id, "Freehand", Icon, "0.1.0", PluginApi.Generation, FreehandContract.WireVersion)
    {
        Category = PluginCategories.Agents,
        Description = "Runs the Freehand agent in a terminal or an ACP chat, with tereditor's tools and instructions.",
        Support = PluginSupportLevels.Early,
        ManagedDownload = true,
        // Freehand takes the OpenAI Responses, Anthropic Messages and OpenAI Chat APIs (--provider, --api-base, --api-key-env); its own sign-in stays.
        AgentRouting = new([
            new(ModelApiKinds.OpenAiResponses, AgentInjection.ConfigOverride, [ModelAuthKind.ApiKey]),
            new(ModelApiKinds.AnthropicMessages, AgentInjection.ConfigOverride, [ModelAuthKind.ApiKey]),
            new(ModelApiKinds.OpenAiChat, AgentInjection.ConfigOverride, [ModelAuthKind.ApiKey])]),
        // It adds a launcher and runs commands without asking, so the user turns it on.
        EnabledByDefault = false,
        Headless = HeadlessSupport.No,
        // Freehand is a process on the host's operating system, and its chat is ACP's, which a browser tab does not run.
        UnavailableOn = [HostKind.PureWeb],
        DependsOn = [new(AcpManifest.Id, AcpContract.WireVersion)],
        Host = "Tereditor.Plugins.Freehand.Host.dll",
        Ui = "Tereditor.Plugins.Freehand.UI.dll",
        Assets = "assets"
    };
}