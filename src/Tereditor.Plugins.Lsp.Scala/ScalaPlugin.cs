using System.Text.Json.Nodes;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

using static Tereditor.Plugins.Api.Host.LanguageSettingField;

namespace Tereditor.Plugins.Lsp.Scala;

/// <summary>The Scala (Metals) language server, as a builtin plugin that is enabled by default.</summary>
public sealed class ScalaPlugin() : LanguageServerPlugin(Id)
{
    public const string Id = "lsp-scala";

    public static readonly PluginManifest Manifest = new(Id, "Scala (Metals)", "asset:Icon.png", "0.1.0", PluginApi.Generation, 1)
    {
        Category = PluginCategories.Jvm,
        // Runs a language server as a process of the host's operating system, which a browser tab does not have.
        UnavailableOn = [HostKind.PureWeb],
        Description = "Provides the Scala (Metals) language server to code intelligence.",
        EnabledByDefault = true,
        Headless = HeadlessSupport.No,
        DependsOn = [new("code-intelligence", 1)],
        Assets = "assets",
        Host = "Tereditor.Plugins.Lsp.Scala.dll"
    };

    public override LanguageServerSpec Spec { get; } = new()
    {
        Id = "scala",
        Name = "Scala (Metals)",
        Icon = LanguageServerIcon.Embedded(typeof(ScalaPlugin).Assembly, "Icon.png"),
        Version = "1.6.9",
        Executable = "metals",
        Extensions = [".scala", ".sc", ".sbt"],
        Implementation = "Metals · Scalameta",
        Source = "Maven repositories · org.scalameta:metals (Coursier)",
        Website = "https://scalameta.org/metals/",
        Repository = "https://github.com/scalameta/metals",
        // Only partly pinned: Coursier checks Maven Central's checksums, but no jar hash is stored here.
        Pinning = LanguageServerPinning.Partial,
        Dependencies = [new("cs", "Coursier", "Install Coursier (cs) from https://get-coursier.io.", InstallOnly: true), new("java", "a JDK 11, 17 or 21", "Get one (sdkman on macOS) and set JAVA_HOME, or turn on Runtimes for tooling to download a Temurin JDK 21 that only runs this server.", HomeVariable: "JAVA_HOME", MinimumMajor: 11)],
        PinningDescription = "Managed, partially pinned: exact Metals version; Coursier resolves dependencies at install without a stored hash.",
        Settings = [Setting("Build import", "metals.autoImportBuilds", choices: ["off", "initial", "all"]), Setting("Excluded symbol packages", "metals.excludedPackages", "lines")],
        IsProjectManifest = file =>
        {
            var name = Path.GetFileName(file);
            var extension = Path.GetExtension(name);
            return name is "build.sbt" or "build.sc" or "build.mill" or "pom.xml" || Path.GetFileName(Path.GetDirectoryName(file)) == ".bsp" && extension == ".json";
        },
        ProjectScope = _ => "Metals imports the build through BSP; build imports are enabled by default. Build-tool selection and dependency failures remain server-reported.",
        InstallAsync = (installation, token) => installation.RunAsync(installation.RequireTool("cs"),
            ["bootstrap", "org.scalameta:metals_2.13:" + MetalsVersion, "--main", "scala.meta.metals.Main", "-o", Path.Combine(installation.Root, "metals"), "--force"], installation.Root, null, token),
        // COURSIER_CACHE holds dependency downloads, not a semantic index.
        ConfigureLaunch = (installation, launch) => launch.Environment["COURSIER_CACHE"] = installation.ServerCache,
        ProjectKind = _ => "Scala build",
        DefaultSettings = settings =>
        {
            if (settings["metals"] is not JsonObject metals) settings["metals"] = metals = new JsonObject();
            metals.TryAdd("autoImportBuilds", "all");
        }
    };

    private const string MetalsVersion = "1.6.9";
}