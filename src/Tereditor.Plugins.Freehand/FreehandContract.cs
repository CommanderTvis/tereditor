using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Freehand;

/// <summary>Where Freehand comes from: the <c>freehand</c> command on PATH (or the one typed), or the pinned copy tereditor downloads with uv.</summary>
public static class FreehandSources
{
    public const string System = "system";
    public const string Managed = "managed";
}

public sealed record FreehandSettings
{
    /// <summary><see cref="FreehandSources.System"/> (default) or <see cref="FreehandSources.Managed"/>.</summary>
    [JsonPropertyName("source")]
    public string Source { get; init; } = FreehandSources.System;
    /// <summary>The program the system source runs.</summary>
    [JsonPropertyName("command")]
    public string Command { get; init; } = "freehand";
    /// <summary>A model for new sessions (<c>--model</c>); empty keeps Freehand's own choice.</summary>
    [JsonPropertyName("model")]
    public string Model { get; init; } = "";
}

public sealed record FreehandNoParams;

/// <summary>What the host found: whether Freehand can start, the program a launch runs and the pinned download's state.</summary>
/// <param name="Usable">Whether a launch can run Freehand now.</param>
/// <param name="Detail">Why it cannot, in one plain sentence; empty when it can.</param>
public sealed record FreehandStatus(bool Usable, string Detail)
{
    /// <summary>The source in use (<see cref="FreehandSources"/>).</summary>
    public string Source { get; init; } = FreehandSources.System;
    /// <summary>The program every launch runs: tereditor's <c>freehand</c> program in its Freehand folder (<see cref="FreehandLaunch.ProgramPath"/>); empty before the host wrote it.</summary>
    public string LaunchCommand { get; init; } = "";
    /// <summary>What <c>freehand --version</c> printed for the program in use; empty when it did not run.</summary>
    public string Version { get; init; } = "";
    public string PinnedVersion { get; init; } = FreehandLaunch.PinnedVersion;
    /// <summary>The version of the downloaded copy; empty when none is downloaded.</summary>
    public string ManagedVersion { get; init; } = "";
    public bool Installing { get; init; }
    public string Progress { get; init; } = "";
    public string Error { get; init; } = "";
}

public static class FreehandContract
{
    public const int WireVersion = 1;

    /// <summary>Finds Freehand, writes tereditor's Freehand folder (home, hook, program) and updates its ACP agent. Never downloads.</summary>
    public static readonly PluginMethod<FreehandNoParams, FreehandStatus> Status = new("status");
    /// <summary>Downloads the pinned Freehand with uv. Only a click on Download sends it.</summary>
    public static readonly PluginMethod<FreehandNoParams, FreehandStatus> Install = new("install");
    public static readonly PluginMethod<FreehandNoParams, FreehandStatus> CancelInstall = new("cancelInstall");
    public static readonly PluginMethod<FreehandNoParams, FreehandStatus> Remove = new("remove");

    public static readonly PluginContract Contract = PluginContract.Create<FreehandSettings>(FreehandManifest.Id, WireVersion,
        [Status, Install, CancelInstall, Remove], [], FreehandJson.Default);
}

[JsonSerializable(typeof(FreehandSettings))]
[JsonSerializable(typeof(FreehandNoParams))]
[JsonSerializable(typeof(FreehandStatus))]
internal sealed partial class FreehandJson : JsonSerializerContext;