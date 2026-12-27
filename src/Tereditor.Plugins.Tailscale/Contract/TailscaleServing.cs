using System.Net;

namespace Tereditor.Plugins.Tailscale;

/// <summary>A reason the host cannot serve a paired device, worded to be sent to that device.</summary>
public sealed class TailscaleServingException(string message) : IOException(message);

/// <summary>
/// The builtin plugin's bridge to its owner's listener; it never owns the host itself. The app or the standalone host injects it, so neither
/// the plugin host nor Core references Remote or UI code. It is not part of the public plugin API.
/// </summary>
public sealed class TailscaleServing
{
    public Func<string, CancellationToken, ValueTask<string>>? EnsureListening { get; set; }
    private Func<string, string?>? approvedNode;
    private Func<IPAddress, CancellationToken, Task<string?>>? nodeAt;

    /// <summary>
    /// The Tailscale node a device secret was approved for, or null when the secret is not, or no longer, approved. Unset while the plugin is off, so read it
    /// again for every call. The secret alone proves nothing: the connection must come from that node (<see cref="NodeAt"/>).
    /// </summary>
    public Func<string, string?>? ApprovedNode { get => Volatile.Read(ref approvedNode); set => Volatile.Write(ref approvedNode, value); }

    /// <summary>The node Tailscale itself says owns a connection's source address, or null for any other address. Throws an <see cref="IOException"/> when Tailscale does not answer.</summary>
    public Func<IPAddress, CancellationToken, Task<string?>>? NodeAt { get => Volatile.Read(ref nodeAt); set => Volatile.Write(ref nodeAt, value); }
    public Func<ValueTask>? StopListening { get; set; }
}