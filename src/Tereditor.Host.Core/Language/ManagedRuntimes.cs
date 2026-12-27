using System.Collections.Concurrent;
using System.Text.Json;

using Tereditor.Host.Abstractions;

using Tomlyn;

namespace Tereditor.Host.Core.Language;

/// <summary>Where the tools a language server needs (the .NET SDK today) come from: the host, the pinned runtimes in the cache, or both.</summary>
internal enum ToolchainSource
{
    /// <summary>Override, then <c>DOTNET_ROOT</c>-style variables, then PATH. The desktop default.</summary>
    Path,
    /// <summary>Only the pinned runtimes in the cache (a tool without a pinned runtime still follows <see cref="Path"/>). The headless default.</summary>
    Managed,
    /// <summary>The pinned runtimes first, then the <see cref="Path"/> order.</summary>
    ManagedThenPath
}

/// <summary>The <c>[toolchains] source</c> setting and the cache locations the managed runtimes use.</summary>
internal static class Toolchains
{
    internal const string SourceVariable = "TEREDITOR_TOOLCHAINS";
    internal const string CacheVariable = "TEREDITOR_MANAGED_CACHE";
    internal const string OfflineVariable = "TEREDITOR_OFFLINE";

    internal static ToolchainSource? Parse(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "path" => ToolchainSource.Path,
        "managed" => ToolchainSource.Managed,
        "managed-then-path" => ToolchainSource.ManagedThenPath,
        _ => null
    };

    /// <summary>The source in force: <c>TEREDITOR_TOOLCHAINS</c> first, then the host setting, then <see cref="ToolchainSource.Path"/> (desktop behaviour).</summary>
    internal static ToolchainSource Effective(string? setting) =>
        Parse(Environment.GetEnvironmentVariable(SourceVariable)) ?? Parse(setting) ?? ToolchainSource.Path;

    /// <summary>Reads <c>[toolchains] source = "..."</c> from a host TOML text; a problem is returned instead of thrown and leaves the setting unset.</summary>
    internal static string ReadSetting(string text, out string? problem)
    {
        problem = null;
        try
        {
            var value = (ProjectToml.Parse(text)["toolchains"] as System.Text.Json.Nodes.JsonObject)?["source"]?.GetValue<string>() ?? "";
            if (value.Length > 0 && Parse(value) is null) problem = $"toolchains.source '{value}' is not path, managed or managed-then-path; it is ignored.";
            return problem is null ? value : "";
        }
        catch (Exception error) when (error is TomlException or InvalidOperationException or FormatException)
        {
            problem = $"toolchains could not be read: {error.Message}";
            return "";
        }
    }

    internal static bool Offline => Environment.GetEnvironmentVariable(OfflineVariable) is "1" or "true" or "TRUE" or "True";
}

/// <summary>One pinned runtime archive. <see cref="Sha256"/> is what the host verifies; <see cref="Sha512"/> is the publisher's value, checked once when the pin was made (scripts/pin-dotnet-sdk.cs).</summary>
internal sealed record ManagedRuntimePin(string Id, string Version, string Platform, string Url, string Sha256, string Sha512, string Format, string Source, string[]? Hosts = null);

/// <summary>
/// A runtime kind: what it is called, which tools it provides and where they live inside the extracted archive (<c>*</c>: in the archive's one top-level folder).
/// <see cref="Provisioned"/> kinds are also downloaded on first use when the toolchain is the host's PATH and the tool is not on it.
/// </summary>
internal sealed record ManagedRuntimeKind(string Id, string Name, string[] Tools, string BinDirectory, string RootVariable, bool Provisioned = false);

/// <summary>The runtimes language servers need, pinned by exact version and SHA-256 per platform and installed on demand into the cache, as <see cref="ManagedArtifacts"/> does for servers.</summary>
internal static class ManagedRuntimes
{
    internal static readonly string[] OfficialHosts = ["builds.dotnet.microsoft.com"];

    /// <summary>Bun's and uv's releases are GitHub release assets: the tag URL redirects to this host.</summary>
    internal static readonly string[] BunHosts = ["github.com", "release-assets.githubusercontent.com"];

    /// <summary>The folder inside an installed runtime that holds its tools. <c>jdk</c>: the archive's one top-level folder, whose home is <c>Contents/Home</c> on macOS.</summary>
    internal static string BinDirectoryOf(string root, ManagedRuntimeKind kind)
    {
        if (kind.BinDirectory is not ("*" or "jdk")) return Path.GetFullPath(Path.Combine(root, kind.BinDirectory));
        var top = Directory.Exists(root) ? Directory.EnumerateDirectories(root).OrderBy(path => path, StringComparer.Ordinal).FirstOrDefault() ?? root : root;
        return kind.BinDirectory == "jdk" ? Path.Combine(top, Directory.Exists(Path.Combine(top, "Contents", "Home", "bin")) ? Path.Combine("Contents", "Home", "bin") : "bin") : top;
    }

    /// <summary>
    /// The major version of the JDK a <c>java</c> program belongs to, read from the <c>release</c> file beside its <c>bin</c> folder (no process is started); 0 when it cannot be told,
    /// for example the macOS <c>/usr/bin/java</c> stub.
    /// </summary>
    internal static int JdkMajor(string java)
    {
        try
        {
            var resolved = new FileInfo(java).ResolveLinkTarget(true)?.FullName ?? java;
            var release = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(resolved)) ?? "", "release");
            if (!File.Exists(release) || new FileInfo(release).Length > 64 * 1024) return 0;
            var line = File.ReadLines(release).FirstOrDefault(item => item.StartsWith("JAVA_VERSION=", StringComparison.Ordinal));
            var version = line?["JAVA_VERSION=".Length..].Trim('"') ?? "";
            var parts = version.Split('.', '_', '-', '+');
            if (parts.Length > 1 && parts[0] == "1" && int.TryParse(parts[1], out var legacy)) return legacy;
            return int.TryParse(parts[0], out var major) ? major : 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>The value of the runtime's root variable: the install folder, or for a JDK its home (the folder above <c>bin</c>), which is what <c>JAVA_HOME</c> names.</summary>
    internal static string HomeOf(string root, ManagedRuntimeKind kind) => kind.BinDirectory == "jdk" ? Path.GetDirectoryName(BinDirectoryOf(root, kind))! : root;

    /// <summary>
    /// Adding Node or Python is one entry here and its pins below. The Linux pins of Bun and uv are glibc builds, so a musl Linux needs the user's
    /// own copy. The JDK only runs Java-based servers and is never offered as a project's JDK.
    /// </summary>
    internal static readonly ManagedRuntimeKind[] Kinds =
    [
        new("dotnet-sdk", ".NET SDK", ["dotnet"], "", "DOTNET_ROOT"),
        new("bun", "Bun", ["bun"], "*", "BUN_ROOT", Provisioned: true),
        new("uv", "uv", ["uv", "uvx"], "*", "UV_ROOT", Provisioned: true),
        new("jdk", "Temurin JDK 21", ["java"], "jdk", "JAVA_HOME", Provisioned: true)
    ];

    /// <summary>The pins in force; checks replace them with a fake archive.</summary>
    internal static IReadOnlyList<ManagedRuntimePin> Pins => replacement ?? Builtin;

    private static IReadOnlyList<ManagedRuntimePin>? replacement;

    /// <summary>Replaces the pins for a check; null restores the shipped ones.</summary>
    internal static void UsePins(IReadOnlyList<ManagedRuntimePin>? pins) => replacement = pins;

    internal static ManagedRuntimeKind? KindOf(string tool) => Kinds.FirstOrDefault(kind => kind.Tools.Contains(tool));

    /// <summary>The cache root: <c>TEREDITOR_MANAGED_CACHE</c> when set to an absolute path (the container points it at /cache), else the host's own directory.</summary>
    internal static string CacheRoot(string directory) =>
        Environment.GetEnvironmentVariable(Toolchains.CacheVariable) is { Length: > 0 } cache && Path.IsPathFullyQualified(cache) ? cache : directory;

    internal static string RuntimesRoot(string directory) => Path.Combine(CacheRoot(directory), "runtimes");

    internal static string InstallDirectory(string directory, ManagedRuntimePin pin) => Path.Combine(RuntimesRoot(directory), pin.Id, pin.Version + "-" + pin.Sha256[..8]);

    internal static bool IsInstalled(string directory, ManagedRuntimePin pin) => File.Exists(Path.Combine(InstallDirectory(directory, pin), ".tereditor-artifact.json"));

    internal static IReadOnlyList<ManagedRuntimePin> For(string id, string platform) =>
        [.. Pins.Where(pin => pin.Id == id && pin.Platform == platform).OrderByDescending(pin => Numbers(pin.Version), VersionOrder.Instance)];

    private sealed class VersionOrder : IComparer<int[]>
    {
        internal static readonly VersionOrder Instance = new();
        public int Compare(int[]? left, int[]? right) => left!.Zip(right!, (a, b) => a.CompareTo(b)).FirstOrDefault(order => order != 0);
    }

    private static int[] Numbers(string version) => [.. version.Split('-')[0].Split('.').Select(part => int.TryParse(part, out var number) ? number : 0).Concat(Enumerable.Repeat(0, 3)).Take(3)];

    /// <summary>The SDK version a workspace asks for in its <c>global.json</c> and how far it may roll forward; null when it asks for none.</summary>
    internal static (string Version, string RollForward)? Requested(string workspace)
    {
        try
        {
            var file = Path.Combine(workspace, "global.json");
            if (!File.Exists(file) || new FileInfo(file).Length > 64 * 1024) return null;
            using var document = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (!document.RootElement.TryGetProperty("sdk", out var sdk) || sdk.ValueKind != JsonValueKind.Object || !sdk.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.String) return null;
            var roll = sdk.TryGetProperty("rollForward", out var policy) && policy.ValueKind == JsonValueKind.String ? policy.GetString()! : "latestPatch";
            return (version.GetString()!, roll);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>The pin a workspace should use: the newest when it asks for no version, else the newest the roll-forward policy allows. Null when none fits.</summary>
    internal static ManagedRuntimePin? Choose(string id, string platform, string workspace)
    {
        var pins = For(id, platform);
        if (id != "dotnet-sdk" || Requested(workspace) is not { } request) return pins.FirstOrDefault();
        var wanted = Numbers(request.Version);
        var policy = request.RollForward.ToLowerInvariant();
        bool Fits(int[] have) => policy switch
        {
            "disable" => have.SequenceEqual(wanted),
            "major" or "latestmajor" => VersionOrder.Instance.Compare(have, wanted) >= 0,
            "minor" or "latestminor" => have[0] == wanted[0] && VersionOrder.Instance.Compare(have, wanted) >= 0,
            "feature" or "latestfeature" => have[0] == wanted[0] && have[1] == wanted[1] && VersionOrder.Instance.Compare(have, wanted) >= 0,
            _ => have[0] == wanted[0] && have[1] == wanted[1] && have[2] / 100 == wanted[2] / 100 && have[2] >= wanted[2]
        };
        return pins.FirstOrDefault(pin => Numbers(pin.Version).SequenceEqual(wanted)) ?? pins.FirstOrDefault(pin => Fits(Numbers(pin.Version)));
    }

    /// <summary>Why no pin was chosen, naming what is pinned, for the <c>Needs ...</c> text.</summary>
    internal static string NotPinned(ManagedRuntimeKind kind, string platform, string workspace)
    {
        var pinned = For(kind.Id, platform);
        var list = pinned.Count == 0 ? $"no {kind.Name} is pinned for {platform}" : "pinned: " + string.Join(", ", pinned.Select(pin => pin.Version));
        return kind.Id == "dotnet-sdk" && Requested(workspace) is { } request
            ? $"The project asks for {kind.Name} {request.Version} (rollForward {request.RollForward}), which is not pinned ({list}). Change global.json, or use toolchains.source = managed-then-path or path."
            : $"No {kind.Name} is pinned for {platform} ({list}).";
    }

    /// <summary>The installed tool for a workspace when it is present and passes <see cref="Verify"/>, or null.</summary>
    internal static string? FindInstalled(string directory, string tool, string platform, string workspace) =>
        Check(directory, tool, platform, workspace, out var problem) is { } file && problem.Length == 0 ? file : null;

    private const string VerifiedFile = ".tereditor-verified.json";

    private static string ProgramOf(string directory, ManagedRuntimeKind kind, ManagedRuntimePin pin, string tool) =>
        Path.Combine(BinDirectoryOf(InstallDirectory(directory, pin), kind), tool + (OperatingSystem.IsWindows() ? ".exe" : ""));

    /// <summary>
    /// The downloaded program of a tool and, when it is there but cannot be trusted, why not (<paramref name="problem"/>, plain words). Null when nothing is downloaded.
    /// With a problem the program must not be used.
    /// </summary>
    internal static string? Check(string directory, string tool, string platform, string workspace, out string problem)
    {
        problem = "";
        if (KindOf(tool) is not { } kind || Choose(kind.Id, platform, workspace) is not { } pin || !IsInstalled(directory, pin)) return null;
        var file = ProgramOf(directory, kind, pin, tool);
        problem = Verify(InstallDirectory(directory, pin), pin, file, kind.Name);
        return file;
    }

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> VerifyGates = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether the downloaded program is still the one that came out of the archive whose SHA-256 is pinned in the source. The installer records the program's own SHA-256 with its size
    /// and modified time in <c>.tereditor-verified.json</c> after the archive matched the pin. Here the record must name the same pin; when the size and time still match the program is
    /// trusted without reading it, and when either changed the program is hashed again and must equal the recorded hash. Returns "" when it is fine, else a plain sentence.
    /// </summary>
    internal static string Verify(string root, ManagedRuntimePin pin, string program, string name)
    {
        const string Damaged = " Remove the download in Settings > Runtimes for tooling and download it again.";
        var record = Path.Combine(root, VerifiedFile);
        try
        {
            if (!File.Exists(program)) return $"The downloaded {name} is damaged: its program is missing.{Damaged}";
            if (!File.Exists(record)) return $"The downloaded {name} has no verification record, so it is not used.{Damaged}";
            var values = JsonSerializer.Deserialize(File.ReadAllText(record), HostJson.Default.DictionaryStringString);
            if (values is null || values.GetValueOrDefault("pin") != pin.Sha256 || (values.GetValueOrDefault("sha256") ?? "").Length != 64)
                return $"The downloaded {name} does not match the checksum built into tereditor, so it is not used.{Damaged}";
            var info = new FileInfo(program);
            if (info.LinkTarget is not null) return $"The downloaded {name} is damaged: its program is a link.{Damaged}";
            if (values.GetValueOrDefault("size") == info.Length.ToString() && values.GetValueOrDefault("modified") == info.LastWriteTimeUtc.Ticks.ToString()) return "";
            var gate = VerifyGates.GetOrAdd(root, _ => new(1));
            gate.Wait();
            try
            {
                if (ManagedArtifacts.Hash(program) != values["sha256"]) return $"The downloaded {name} failed its checksum check, so it is not used.{Damaged}";
                Record(root, pin, program);
                return "";
            }
            finally { gate.Release(); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return $"The downloaded {name} could not be checked ({error.Message}), so it is not used.{Damaged}"; }
    }

    /// <summary>Writes the verified record for a program that was just extracted from, or just checked against, the pinned archive.</summary>
    private static void Record(string root, ManagedRuntimePin pin, string program)
    {
        var info = new FileInfo(program);
        var values = new Dictionary<string, string> { ["pin"] = pin.Sha256, ["sha256"] = ManagedArtifacts.Hash(program), ["size"] = info.Length.ToString(), ["modified"] = info.LastWriteTimeUtc.Ticks.ToString() };
        File.WriteAllText(Path.Combine(root, VerifiedFile), JsonSerializer.Serialize(values, HostJson.Default.DictionaryStringString));
    }

    /// <summary>
    /// The environment of one server run when the toolchain is managed: PATH of the managed bin directories plus a fixed system part
    /// (not the host PATH unless <paramref name="inheritPath"/>), the runtime roots and per-cache homes so nothing is written outside the cache.
    /// Null when no managed runtime is installed for the workspace.
    /// </summary>
    internal static Dictionary<string, string>? RunEnvironment(string directory, string platform, string workspace, bool inheritPath = false)
    {
        var bins = new List<string>();
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kind in Kinds)
            if (Choose(kind.Id, platform, workspace) is { } pin && IsInstalled(directory, pin) && Verify(InstallDirectory(directory, pin), pin, ProgramOf(directory, kind, pin, kind.Tools[0]), kind.Name).Length == 0)
            {
                var root = InstallDirectory(directory, pin);
                bins.Add(BinDirectoryOf(root, kind));
                variables[kind.RootVariable] = HomeOf(root, kind);
            }
        if (bins.Count == 0) return null;
        var cache = CacheRoot(directory);
        var system = OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.System) : "/usr/bin:/bin";
        variables["PATH"] = string.Join(Path.PathSeparator, bins) + Path.PathSeparator + (inheritPath ? Environment.GetEnvironmentVariable("PATH") ?? system : system);
        variables["DOTNET_CLI_HOME"] = Path.Combine(cache, "dotnet-home");
        variables["NUGET_PACKAGES"] = Path.Combine(cache, "nuget");
        variables["BUN_INSTALL"] = Path.Combine(cache, "bun-home");
        variables["DOTNET_NOLOGO"] = "1";
        variables["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        return variables;
    }

    /// <summary>
    /// The <c>BUN_OPTIONS</c> value that points every Bun at an empty config and turns off .env. Bun splits this value like a shell would, and inside quotes a
    /// backslash escapes the next character, which ate every separator of a Windows path. The path is written with forward slashes, which Windows accepts.
    /// </summary>
    internal static string BunOptions(string config) => "\"--config=" + config.Replace('\\', '/').Replace("\"", "\\\"") + "\" --no-env-file";

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);

    /// <summary>Makes sure a pin is installed. Offline, a missing artifact fails at once and clearly; online it is downloaded, verified against the pinned SHA-256 and installed atomically.</summary>
    internal static async Task<string> EnsureAsync(string directory, ManagedRuntimePin pin, HttpClient http, Action<string>? progress, bool offline, CancellationToken token, Action<long, long>? bytes = null)
    {
        var kind = Kinds.First(item => item.Id == pin.Id);
        var root = InstallDirectory(directory, pin);
        if (IsInstalled(directory, pin)) { progress?.Invoke($"{kind.Name} {pin.Version} is already installed."); return root; }
        if (offline)
            throw new IOException($"Offline: the pinned {kind.Name} {pin.Version} for {pin.Platform} is not in the cache at {root}. Run warm with network access first, or unset {Toolchains.OfflineVariable}.");
        var gate = Gates.GetOrAdd(root, _ => new(1));
        await gate.WaitAsync(token);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(root)!);
            await using var lease = await LanguageServers.InstallationLock(root + ".lock", token);
            progress?.Invoke($"Downloading {kind.Name} {pin.Version} ({pin.Platform}) from {new Uri(pin.Url).Host}.");
            var artifact = new ManagedArtifact(pin.Id, pin.Version, pin.Platform, pin.Url, pin.Sha256, pin.Format, pin.Source, pin.Hosts ?? OfficialHosts);
            var installLog = CodeIntelligenceLog.Begin("host.runtime-install", ("runtime", kind.Name), ("version", pin.Version), ("root", root));
            try
            {
                await ArtifactInstaller.InstallAsync(artifact, root, http, token, bytes);
                Record(root, pin, ProgramOf(directory, kind, pin, kind.Tools[0]));
                installLog.Succeed();
            }
            catch (Exception error) { installLog.Fail(error); throw; }
            progress?.Invoke($"Installed {kind.Name} {pin.Version} at {root}, SHA-256 verified.");
        }
        finally { gate.Release(); }
        return root;
    }

    /// <summary>Pre-warms the cache: installs every pinned runtime of the platform (or only <paramref name="version"/>). Used by the container build and the headless warm command.</summary>
    internal static async Task WarmAsync(string directory, string platform, HttpClient http, Action<string>? progress, bool offline, CancellationToken token, string? version = null)
    {
        var pins = Pins.Where(pin => pin.Platform == platform && (version is null || pin.Version == version)).ToArray();
        if (pins.Length == 0) throw new IOException($"No runtime is pinned for {platform}" + (version is null ? "." : $" at version {version}."));
        foreach (var pin in pins) await EnsureAsync(directory, pin, http, progress, offline, token);
    }

    private const string BunSource = "SHA-256 from SHASUMS256.txt of the bun-v1.4.4 GitHub release (oven-sh/bun, glibc builds on Linux), verified against the download";

    private const string UvSource = "SHA-256 from the .sha256 file of the uv 0.13.9 GitHub release (astral-sh/uv), matched against the SHA-256 of the download";

    private const string JdkSource = "SHA-256 as published by the Adoptium API (api.adoptium.net/v3/assets/latest/21/hotspot, Temurin 21.0.13+9), matched against the SHA-256 of the download";

    // Without a global.json the newest .NET SDK pin is used, so a server built for an older runtime must roll forward to it.
    private static readonly ManagedRuntimePin[] Builtin =
    [
    new("dotnet-sdk", "10.0.404", "linux-x86_64", "https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.404/dotnet-sdk-10.0.404-linux-x64.tar.gz",
        "c0610757a818fde4b960d27a0ac421f273068a05dc5ec7abafc01dbf84e9cb4d", "577d0eb17fec33d029104c5c63a1ab0accc3e28776274abef2218dbac5af18d2109b5406d26b31d76f5c245215e3ba0926a94c20246c672c41847c9e1eb1dc50", "tar.gz",
        "SHA-512 from https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json (release 2026-11-10), verified against the download; SHA-256 computed from that download"),
    new("dotnet-sdk", "10.0.404", "linux-aarch64", "https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.404/dotnet-sdk-10.0.404-linux-arm64.tar.gz",
        "dcc820a4277ab6bb3f648c609d86f2a7912ba9a3d166545e7b95dff419c12f0f", "3533a3869da219cac45c567aadac3d8e96cdf1c6a04fe1c1d5fdeefea5d45af8424488f0144730d11b4a751f7ad546fb11e4c2b2725cd8401efee726711f8f11", "tar.gz",
        "SHA-512 from https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json (release 2026-11-10), verified against the download; SHA-256 computed from that download"),
    new("dotnet-sdk", "10.0.404", "macos-aarch64", "https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.404/dotnet-sdk-10.0.404-osx-arm64.tar.gz",
        "acf7ebe726a030fa3d2bd03b06196971bd9ef123c579b9345d380bc0ef0d4e44", "1c9a13f625d0c08f08ef5a53597bababe3d2473527e98db2199210940c69dd5fc599a39a4d7c30ebf297ca2334a81b2f64b9bf05ff99585de9af4a5d85215e96", "tar.gz",
        "SHA-512 from https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json (release 2026-11-10), verified against the download; SHA-256 computed from that download"),
    new("dotnet-sdk", "10.0.404", "macos-x86_64", "https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.404/dotnet-sdk-10.0.404-osx-x64.tar.gz",
        "43975ff4e35960556072da9300f4a77bc8dfa2dbe688b8812af32861a47069d5", "88ca5dac50562b619f852b1b9845f85243f00434be52d2149db18ab4dc05f527f3fca8e1dac82e87b9eeb46a98de1ba4a6d612714caf2222f37b95aeebb611b6", "tar.gz",
        "SHA-512 from https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json (release 2026-11-10), verified against the download; SHA-256 computed from that download"),
    new("dotnet-sdk", "10.0.404", "windows-x86_64", "https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.404/dotnet-sdk-10.0.404-win-x64.zip",
        "f94f02eb8451605a893164bbd9c14e7f00ac8914c370c322822e6ac91b106bcc", "330ddd2665b43cd2e428216a0d8ea1ac7bb19b5434fdc530e62010dc3b52823a620bf95489d628e1ed6f5122401793ee4887cca4a019122361a1231497f632ee", "zip",
        "SHA-512 from https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json (release 2026-11-10), verified against the download; SHA-256 computed from that download"),
    new("dotnet-sdk", "11.0.100", "linux-x86_64", "https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.100/dotnet-sdk-11.0.100-linux-x64.tar.gz",
        "6fdb8822f47ccdba28f507dcd5d92e632d5b99cd27908d6838f0cc575be33baf", "1bec9cca2ec689b1e80245b84f2b53c9441d1aa6daccf2ceb27490768bffa95954fa585bd275def31069d874d543d9ba9e6591fe9ade2dbd9f34ec5c0fd0050c", "tar.gz",
        "SHA-512 from https://builds.dotnet.microsoft.com/dotnet/release-metadata/11.0/releases.json (release 2026-11-10), verified against the download; SHA-256 computed from that download"),
    new("dotnet-sdk", "11.0.100", "linux-aarch64", "https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.100/dotnet-sdk-11.0.100-linux-arm64.tar.gz",
        "699951697c76af6ba714fbbe9b45372d1f189d00f303a67ba2e90d53acf630b2", "cfa248bb1377606e868602fb5b4d66fa16b7546156593937d1982f7f2142e6ded76d71c4a26efdab99f87c46ab40c3c672ab1b57ef7fa25449efe5b140a55af4", "tar.gz",
        "SHA-512 from https://builds.dotnet.microsoft.com/dotnet/release-metadata/11.0/releases.json (release 2026-11-10), verified against the download; SHA-256 computed from that download"),
    new("dotnet-sdk", "11.0.100", "macos-aarch64", "https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.100/dotnet-sdk-11.0.100-osx-arm64.tar.gz",
        "a2e6635ffec544e9a7a98bde44d75bfbc71b2c19b33c3c088774ef2498edf380", "6c8978e0a8f24a04b69a539fe29edf0c68e3247e46e24afb4920ee479e2ce1256b17fdf0626f8835b9c743784c08b40ecb25abdd8dd49fc99d040daf1ddb4de2", "tar.gz",
        "SHA-512 from https://builds.dotnet.microsoft.com/dotnet/release-metadata/11.0/releases.json (release 2026-11-10), verified against the download; SHA-256 computed from that download"),
    new("dotnet-sdk", "11.0.100", "macos-x86_64", "https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.100/dotnet-sdk-11.0.100-osx-x64.tar.gz",
        "7e2adb537cf3259e75261c6a2f45e4aeb461e4974573ae8ffb7b1b70f0e652f1", "8e9c8835c4d1ed8e3045f1a00e5831b028fb090161d1acbeb6e8b26882cb783ff18ab04f478134bf51b538f2becbbf999737c18f17c568ef37fb94a91a03d6a5", "tar.gz",
        "SHA-512 from https://builds.dotnet.microsoft.com/dotnet/release-metadata/11.0/releases.json (release 2026-11-10), verified against the download; SHA-256 computed from that download"),
    new("dotnet-sdk", "11.0.100", "windows-x86_64", "https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.100/dotnet-sdk-11.0.100-win-x64.zip",
        "ae800f1fa1a6428e0d7c740bb745d9414f15334118c51e246dab9850b738fadd", "5cdd9122c84873f090038548ebe8a4786e5c50a6b1b9792ca2c6dab82fd74a0d7f1d6cdf59e7dcd25e4903dd44f37af5d7ed73ecd3bca4d0cce948b5572452c3", "zip",
        "SHA-512 from https://builds.dotnet.microsoft.com/dotnet/release-metadata/11.0/releases.json (release 2026-11-10), verified against the download; SHA-256 computed from that download"),
    new("bun", "1.4.4", "macos-aarch64", "https://github.com/oven-sh/bun/releases/download/bun-v1.4.4/bun-darwin-aarch64.zip",
        "c240d7f0ccb90c263a849fcdb09b7ee62630d921348ed6aafda86b9d577bc510", "", "zip", BunSource, BunHosts),
    new("bun", "1.4.4", "macos-x86_64", "https://github.com/oven-sh/bun/releases/download/bun-v1.4.4/bun-darwin-x64.zip",
        "50a3491f73abc2fe81673171a85762d3bc2cc1680ccecadd983de99adf77977e", "", "zip", BunSource, BunHosts),
    new("bun", "1.4.4", "linux-aarch64", "https://github.com/oven-sh/bun/releases/download/bun-v1.4.4/bun-linux-aarch64.zip",
        "baa6bb36f51d6e58561e02bbea825038a9df454f673d6d776e8bbf86f8c7850e", "", "zip", BunSource, BunHosts),
    new("bun", "1.4.4", "linux-x86_64", "https://github.com/oven-sh/bun/releases/download/bun-v1.4.4/bun-linux-x64.zip",
        "bf8ccbfb2b0b80159e0f9a6d15c55317add8077534dbc6130a3edb52fccb395c", "", "zip", BunSource, BunHosts),
    new("bun", "1.4.4", "windows-aarch64", "https://github.com/oven-sh/bun/releases/download/bun-v1.4.4/bun-windows-aarch64.zip",
        "2d57a0eec0cb44d95c918c3f9734f60455a1306ae5085d76fc68f44e3ee30d09", "", "zip", BunSource, BunHosts),
    new("bun", "1.4.4", "windows-x86_64", "https://github.com/oven-sh/bun/releases/download/bun-v1.4.4/bun-windows-x64.zip",
        "cd2c0fccc78f3ede1f50ca827a15f063eda13d4d150a3d0674f4f6e323d864a5", "", "zip", BunSource, BunHosts),
    new("uv", "0.13.9", "macos-aarch64", "https://github.com/astral-sh/uv/releases/download/0.13.9/uv-aarch64-apple-darwin.tar.gz",
        "5aeca67f2283f75235de40d0bd9c0a5bbc5fce23b6d48b3bf9fa1b2db08382ca", "", "tar.gz", UvSource, BunHosts),
    new("uv", "0.13.9", "macos-x86_64", "https://github.com/astral-sh/uv/releases/download/0.13.9/uv-x86_64-apple-darwin.tar.gz",
        "617a3211261b0fc739562f0071aa34e9739797c510208ede8e2977c30903d041", "", "tar.gz", UvSource, BunHosts),
    new("uv", "0.13.9", "linux-x86_64", "https://github.com/astral-sh/uv/releases/download/0.13.9/uv-x86_64-unknown-linux-gnu.tar.gz",
        "a7fbaff2b9a271d85c1bdb540941090fd1ce011797b4abeb48e4dcd39c2471d5", "", "tar.gz", UvSource, BunHosts),
    new("uv", "0.13.9", "linux-aarch64", "https://github.com/astral-sh/uv/releases/download/0.13.9/uv-aarch64-unknown-linux-gnu.tar.gz",
        "0797542018e541a9288855df555c8077eed06f7a47d206362030480e8ecc9f3d", "", "tar.gz", UvSource, BunHosts),
    new("uv", "0.13.9", "windows-x86_64", "https://github.com/astral-sh/uv/releases/download/0.13.9/uv-x86_64-pc-windows-msvc.zip",
        "edd61f7f5728a56cc62455386661860bdfc7bab65872f39b0c25bdcc1d8e1beb", "", "zip", UvSource, BunHosts),
    new("uv", "0.13.9", "windows-aarch64", "https://github.com/astral-sh/uv/releases/download/0.13.9/uv-aarch64-pc-windows-msvc.zip",
        "72eed595983a4d7d22d79f21065b0f4479cc7e5c7a89104bb410c8f47559a878", "", "zip", UvSource, BunHosts),
    new("jdk", "21.0.13", "macos-aarch64", "https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.13%2B9/OpenJDK21U-jdk_aarch64_mac_hotspot_21.0.13_9.tar.gz",
        "bf036b35b071bfb2f54f2c0af8ee8d88afa95ee6eb3dce02c0f94cfc2524d04a", "", "tar.gz", JdkSource, BunHosts),
    new("jdk", "21.0.13", "macos-x86_64", "https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.13%2B9/OpenJDK21U-jdk_x64_mac_hotspot_21.0.13_9.tar.gz",
        "9aa1d1c17ae5467a022679e7e0af5c00797d94ac462ed1a46f4db07a8a34a6dd", "", "tar.gz", JdkSource, BunHosts),
    new("jdk", "21.0.13", "linux-x86_64", "https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.13%2B9/OpenJDK21U-jdk_x64_linux_hotspot_21.0.13_9.tar.gz",
        "d7f5d5cf865a2902b70ff549b97586a7d3f234e016f041ab447ea740c7d66d1c", "", "tar.gz", JdkSource, BunHosts),
    new("jdk", "21.0.13", "linux-aarch64", "https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.13%2B9/OpenJDK21U-jdk_aarch64_linux_hotspot_21.0.13_9.tar.gz",
        "e3522e707fc7dbe2a72c30746b1e7068301a0213ecd213d4491f35a14eb55578", "", "tar.gz", JdkSource, BunHosts),
    new("jdk", "21.0.13", "windows-x86_64", "https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.13%2B9/OpenJDK21U-jdk_x64_windows_hotspot_21.0.13_9.zip",
        "a4dbaa05fca4bd89d84584e58c459bd732efebb1722af80ab13c6516832004f9", "", "zip", JdkSource, BunHosts),
    ];
}