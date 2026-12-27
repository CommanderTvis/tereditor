using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

using Tereditor.Host.Protocol;
using Tereditor.Plugins.Tailscale;

namespace Tereditor.Host.Remote;

/// <summary>
/// Authenticated WebSocket dispatch directly into the existing host adapters. The token is a shared host secret, not a user:
/// every authenticated client has the same authority. Never put it in a message, a log line or a request URL.
/// A paired device's secret is bound to its Tailscale node, and works only on a connection whose TCP source address is that node's. Forwarded headers are
/// never read. A connection that tailscaled passes on itself (<c>tailscale serve</c>, or userspace networking) arrives from loopback, which is no node's
/// address and says nothing about who is behind it, so a device secret is refused there. The host token does not depend on the source.
/// </summary>
public static class WebSocketRpc
{
    /// <summary>How long a stopping listener lets single replies already in flight reach their clients; well under the listener's shutdown timeout.</summary>
    public static readonly TimeSpan DrainBound = TimeSpan.FromSeconds(2);

    /// <summary>How often an open connection checks that its credential still stands.</summary>
    private static readonly TimeSpan RevocationPeriod = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The Tailscale node at the other end of one connection. Tailscale is asked once, for the first call with an approved device secret: the address of an
    /// open TCP connection cannot move to another node. A refusal or a failure is asked again.
    /// </summary>
    private sealed class SourceNode(TailscaleServing? tailscale, IPAddress? address, CancellationToken connection)
    {
        private readonly SemaphoreSlim asking = new(1, 1);
        private volatile string? node;

        internal bool StillOwns(string credential) => node is { } known && tailscale?.ApprovedNode?.Invoke(credential) == known;

        internal async Task<bool> OwnsAsync(string credential, CancellationToken token)
        {
            // An unknown secret never reaches the tailscale program.
            if (address is null || tailscale?.ApprovedNode?.Invoke(credential) is null) return false;
            if (node is null)
            {
                using var either = CancellationTokenSource.CreateLinkedTokenSource(token, connection);
                await asking.WaitAsync(either.Token);
                try
                {
                    if (node is null && tailscale.NodeAt is { } nodeAt) node = await nodeAt(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address, either.Token);
                }
                catch (IOException) { throw new RpcException(new(StatusCode.Unavailable, "The host could not ask Tailscale which device is connecting. Try again.")); }
                finally { asking.Release(); }
            }
            return StillOwns(credential);
        }
    }

    public static void Map(WebApplication app, string token, TailscaleServing? tailscale = null, Action<CallContext>? observe = null, LocalBrowserConnections? browsers = null,
        TimeSpan? drain = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        app.UseWebSockets();
        app.Map("/rpc", branch => branch.Run(async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest || !context.WebSockets.WebSocketRequestedProtocols.Contains(RpcWire.Subprotocol))
            { context.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
            using var socket = await context.WebSockets.AcceptWebSocketAsync(RpcWire.Subprotocol);
            var expected = SHA256.HashData(Encoding.UTF8.GetBytes("Bearer " + token));
            var source = new SourceNode(tailscale, context.Connection.RemoteIpAddress, context.RequestAborted);
            int watched = 0, shared = 0;
            await using var peer = new RpcPeer(socket, async (stream, open) =>
            {
                observe?.Invoke(stream.Context(open.Method));
                var authorization = open.Headers.GetValueOrDefault("authorization", "");
                // Digests have one length, so the constant-time comparison leaks neither the token's length nor a prefix.
                var master = CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(Encoding.UTF8.GetBytes(authorization)));
                var credential = authorization.StartsWith("Bearer ", StringComparison.Ordinal) ? authorization[7..] : "";
                var paired = !master && await source.OwnsAsync(credential, stream.Token);
                bool Approved() => paired ? source.StillOwns(credential) : browsers?.Authenticate(credential, context) == true;
                if (!master && !paired && browsers?.Authenticate(credential, context) != true)
                    throw new RpcException(new(StatusCode.Unauthenticated, "The host rejected the session token."));
                if (!paired) Volatile.Write(ref shared, 1);
                else if (Interlocked.Exchange(ref watched, 1) == 0) _ = CloseWhenRevokedAsync(credential);
                // Tagged per call so the host, not the client, decides what this connection may turn off.
                RpcConnection.ThroughTailscale = paired || RpcConnection.IsTailnetAddress(context.Connection.RemoteIpAddress);
                using var watching = CancellationTokenSource.CreateLinkedTokenSource(stream.Token);
                var revocation = master ? Task.CompletedTask : Watch();
                try { await RpcDispatch.Run(app.Services, stream, open); }
                finally { watching.Cancel(); await revocation; }
                async Task Watch()
                {
                    try
                    {
                        while (true)
                        {
                            await Task.Delay(RevocationPeriod, watching.Token);
                            if (Approved()) continue;
                            stream.Fail(new RpcException(new(StatusCode.Unauthenticated, "The host credential was revoked.")));
                            return;
                        }
                    }
                    catch (OperationCanceledException) when (watching.IsCancellationRequested) { }
                }
            });
            // Revoking a device ends its connection, also one without open calls. It closes a moment after the approval went: until then every call
            // is refused as unauthenticated, so the device learns the reason and does not take the close for a lost connection.
            async Task CloseWhenRevokedAsync(string credential)
            {
                try
                {
                    do await Task.Delay(RevocationPeriod, context.RequestAborted);
                    while (source.StillOwns(credential));
                    await Task.Delay(RevocationPeriod, context.RequestAborted);
                    // Calls with another token on the same connection stay.
                    if (Volatile.Read(ref shared) == 0) socket.Abort();
                }
                catch (OperationCanceledException) { }
            }
            using var aborted = context.RequestAborted.Register(socket.Abort);
            // A reply the stop itself caused (turning Tailscale off) is already in flight: unary calls finish first,
            // streams send nothing more, and the drain is bounded so no client can hold the stop open.
            using var stopping = app.Lifetime.ApplicationStopping.Register(() => _ = Stop());
            await peer.Completion;
            async Task Stop()
            {
                try { await peer.Drain(RpcDispatch.Unary.Contains, drain ?? DrainBound); }
                finally { socket.Abort(); }
            }
        }));
    }
}