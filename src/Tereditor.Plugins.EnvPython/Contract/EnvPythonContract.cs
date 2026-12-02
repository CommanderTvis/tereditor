using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.EnvPython;

public sealed record EnvPythonSettings;

public static class EnvPythonContract
{
    public const string Id = "env-python";

    /// <summary>The id of this plugin's workspace environment step, which the Env policy orders.</summary>
    public const string StepId = "python";

    public static readonly PluginContract Contract = PluginContract.Create<EnvPythonSettings>(Id, 1, [], [], EnvPythonJson.Default);
    public static readonly PluginManifest Manifest = new(Id, "Python Environment", "terminal-box-line", "0.1.0", PluginApi.Generation, 1)
    {
        Category = PluginCategories.Python,
        // Runs Python tooling on the host's operating system, which a browser tab does not have.
        UnavailableOn = [HostKind.PureWeb],
        Description = "Activates the workspace's .venv in terminals and agents.",
        EnabledByDefault = true,
        Headless = HeadlessSupport.No,
        DependsOn = [new("env", 1)],
        Host = "Tereditor.Plugins.EnvPython.Host.dll"
    };
}

[JsonSerializable(typeof(EnvPythonSettings))]
internal sealed partial class EnvPythonJson : JsonSerializerContext;