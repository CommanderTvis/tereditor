using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Tailscale;

public sealed record TailscaleSettings;
public sealed record TailscaleStatusParams;
public sealed record TailscaleDecision(string Id, bool Allow);
public sealed record TailscaleRevoke(string Id);
public sealed record TailscaleDevice(string Id, string Name, string User, string Code, string? Note = null);
public sealed record TailscaleStatus(string Detail, string? HostName, IReadOnlyList<TailscaleDevice> Pending, IReadOnlyList<TailscaleDevice> Approved);
/// <summary>All that discovery tells a device that is not paired.</summary>
public sealed record TailscaleHostInfo(string Name);
/// <summary>The host's answer to a pairing request; <see cref="Problem"/> tells an approved device why the host cannot serve it.</summary>
public sealed record TailscalePairReply(string State, string? Address = null, string? Problem = null);
/// <summary>Where a paired device connects. Token is the device's own secret: pairing never hands out the host's session token.</summary>
public sealed record TailscaleConnection(string Address, string Token);
public sealed record TailscaleRemembered(string Host, string Token);
public sealed record TailscalePeer(string Name, string Address);

public static class TailscaleContract
{
    public const string Id = "tailscale";
    public const int DiscoveryPort = 54124;
    public static readonly PluginMethod<TailscaleStatusParams, TailscaleStatus> Status = new("status");
    public static readonly PluginMethod<TailscaleDecision, TailscaleStatus> Decide = new("decide");
    public static readonly PluginMethod<TailscaleRevoke, TailscaleStatus> Revoke = new("revoke");
    /// <summary>Re-detects Tailscale when pairing is unavailable; the result arrives on <see cref="Changed"/>.</summary>
    public static readonly PluginMethod<TailscaleStatusParams, TailscaleStatus> Refresh = new("refresh");
    public static bool IsUnavailable(TailscaleStatus status) => status.Detail.StartsWith("Pairing unavailable", StringComparison.Ordinal);
    public static readonly PluginChannel<TailscaleStatus> Changed = PluginChannel<TailscaleStatus>.State("status", Status);
    public static readonly PluginContract Contract = PluginContract.Create<TailscaleSettings>(Id, 1, [Status, Decide, Revoke, Refresh], [Changed], TailscaleJson.Default);
    public static readonly PluginManifest Manifest = new(Id, "Tailscale", "asset:tailscale.svg", "0.1.0", PluginApi.Generation, 1)
    {
        Category = PluginCategories.Integrations,
        // Runs the tailscale command line on the host's operating system, which a browser tab does not have.
        UnavailableOn = [HostKind.PureWeb],
        Description = "Pairs clients on your tailnet.",
        EnabledByDefault = false,
        Headless = HeadlessSupport.No,
        Assets = "assets",
        Host = "Tereditor.Plugins.Tailscale.Host.dll",
        Ui = "Tereditor.Plugins.Tailscale.UI.dll"
    };
}

[JsonSerializable(typeof(TailscaleSettings))]
[JsonSerializable(typeof(TailscaleStatusParams))]
[JsonSerializable(typeof(TailscaleDecision))]
[JsonSerializable(typeof(TailscaleRevoke))]
[JsonSerializable(typeof(TailscaleStatus))]
[JsonSerializable(typeof(TailscaleHostInfo))]
[JsonSerializable(typeof(TailscalePairReply))]
[JsonSerializable(typeof(TailscaleRemembered))]
internal sealed partial class TailscaleJson : JsonSerializerContext;