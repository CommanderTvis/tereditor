using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Antigravity;

/// <summary>Google Antigravity, a child of the ACP plugin (src/Tereditor.Plugins.Acp/Children.SPEC.md): it reads the agent's own files for ACP's pane and runs the <c>agy</c> CLI in terminal tabs.</summary>
public static class AntigravityManifest
{
    public const string Id = "antigravity";

    public const string Name = "Google Antigravity";
    /// <summary>The name in buttons, tabs and notices.</summary>
    public const string ShortName = "Antigravity";
    /// <summary>A generic glyph: tereditor does not ship Antigravity's own mark. A terminal wears the registry's icon when ACP has it on this computer.</summary>
    public const string Icon = "code-s-slash-line";

    public static readonly PluginManifest Manifest = new(Id, Name, Icon, "0.1.0", PluginApi.Generation, AntigravityContract.WireVersion)
    {
        Category = PluginCategories.Agents,
        Description = "Runs Antigravity as a chat or in a terminal.",
        Support = PluginSupportLevels.Early,
        // It shows nothing until ACP is on and an Antigravity agent is set up or agy is installed.
        EnabledByDefault = true,
        Headless = HeadlessSupport.No,
        // It reads files on the host's machine, runs agy there and serves ACP, which a browser tab does not run.
        UnavailableOn = [HostKind.PureWeb],
        DependsOn = [new(AcpManifest.Id, AcpContract.WireVersion)],
        Host = "Tereditor.Plugins.Antigravity.Host.dll",
        Ui = "Tereditor.Plugins.Antigravity.UI.dll"
    };
}
