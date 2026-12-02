using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.EnvMise;

public sealed record EnvMiseSettings;

public static class EnvMiseContract
{
    public const string Id = "env-mise";

    /// <summary>The id of this plugin's workspace environment step, which the Env policy orders.</summary>
    public const string StepId = "mise";

    public static readonly PluginContract Contract = PluginContract.Create<EnvMiseSettings>(Id, 1, [], [], EnvMiseJson.Default);
    public static readonly PluginManifest Manifest = new(Id, "mise Environment", "terminal-box-line", "0.1.0", PluginApi.Generation, 1)
    {
        Category = PluginCategories.Environment,
        // Runs mise on the host's operating system, which a browser tab does not have.
        UnavailableOn = [HostKind.PureWeb],
        Description = "Gives terminals and agents your mise tools and variables.",
        EnabledByDefault = true,
        Headless = HeadlessSupport.No,
        DependsOn = [new("env", 1)],
        Host = "Tereditor.Plugins.EnvMise.Host.dll"
    };
}

[JsonSerializable(typeof(EnvMiseSettings))]
internal sealed partial class EnvMiseJson : JsonSerializerContext;