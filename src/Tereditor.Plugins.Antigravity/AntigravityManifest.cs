using System.Text.Json.Serialization;

using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Antigravity;

public sealed record AntigravitySettings;

/// <summary>Google Antigravity, a child of the ACP plugin (src/Tereditor.Plugins.Acp/Children.SPEC.md): it reads the agent's own files for ACP's pane.</summary>
public static class AntigravityManifest
{
    public const string Id = "antigravity";

    public static readonly PluginContract Contract = PluginContract.Create<AntigravitySettings>(Id, 1, [], [], AntigravityJson.Default);

    public static readonly PluginManifest Manifest = new(Id, "Google Antigravity", "code-s-slash-line", "0.1.0", PluginApi.Generation, 1)
    {
        Category = PluginCategories.Agents,
        Description = "Shows Google Antigravity's rules, skills, hooks, MCP servers, settings and sign-in in the ACP agent pane.",
        Support = PluginSupportLevels.Early,
        // It does nothing until ACP is on and an Antigravity agent is set up.
        EnabledByDefault = true,
        Headless = HeadlessSupport.No,
        // It reads files on the host's machine and serves ACP, which a browser tab does not run.
        UnavailableOn = [HostKind.PureWeb],
        DependsOn = [new(AcpManifest.Id, AcpContract.WireVersion)],
        Host = "Tereditor.Plugins.Antigravity.Host.dll"
    };
}

[JsonSerializable(typeof(AntigravitySettings))]
internal sealed partial class AntigravityJson : JsonSerializerContext;