using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Tereditor.Plugins.Agent.Host;

/// <summary>
/// The address the browser returns to at the end of a sign-in: a random port on 127.0.0.1 and nothing else, open for one answer.
/// A connection that asks for anything but the exact callback path (a browser opens spare connections and asks for an icon) gets a 404 and
/// does not end the wait. The pages are fixed text: nothing from the request is shown.
/// </summary>
internal sealed class McpCallbackListener : IDisposable
{
    private const string Path = "/callback";
    private const int MaxHead = 16 * 1024, MaxConnections = 16;
    private static readonly TimeSpan ConnectionLimit = TimeSpan.FromSeconds(10);

    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly string authority;
    private int answered;

    public McpCallbackListener()
    {
        // Windows lets another program share a port unless told otherwise.
        if (OperatingSystem.IsWindows()) listener.ExclusiveAddressUse = true;
        listener.Start();
        authority = "127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>The exact redirect address, port included, to register and to send.</summary>
    public string RedirectUri => "http://" + authority + Path;

    /// <summary>
    /// Waits for the one answer and closes the port. <paramref name="read"/> checks the answer's parameters (null when they are malformed or
    /// repeated); what it returns or throws is the result, and decides which page the browser shows.
    /// </summary>
    public async Task<T> WaitAsync<T>(Func<IReadOnlyDictionary<string, string>?, T> read, CancellationToken cancellationToken)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var accepting = AcceptAsync(read, done, stop.Token);
        try { return await done.Task.WaitAsync(cancellationToken); }
        finally
        {
            await stop.CancelAsync();
            listener.Stop();
            await accepting;
        }
    }

    public void Dispose() => listener.Dispose();

    private async Task AcceptAsync<T>(Func<IReadOnlyDictionary<string, string>?, T> read, TaskCompletionSource<T> done, CancellationToken cancellationToken)
    {
        var open = new List<Task>();
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(cancellationToken);
                open.RemoveAll(task => task.IsCompleted);
                // Too many idle connections: the new one waits until one ends, which its time limit makes sure of.
                if (open.Count >= MaxConnections) await Task.WhenAny(open);
                open.Add(ServeAsync(client, read, done, cancellationToken));
            }
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException or InvalidOperationException) { }
        await Task.WhenAll(open);
    }

    private async Task ServeAsync<T>(TcpClient client, Func<IReadOnlyDictionary<string, string>?, T> read, TaskCompletionSource<T> done, CancellationToken cancellationToken)
    {
        using var _ = client;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ConnectionLimit);
        try
        {
            var stream = client.GetStream();
            if (await HeadAsync(stream, limit.Token) is not { } head) return;
            var lines = head.Split("\r\n");
            var words = lines[0].Split(' ');
            var target = words.Length == 3 ? words[1] : "";
            var mark = target.IndexOf('?');
            var hosts = lines.Skip(1).Where(line => line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).Select(line => line[5..].Trim()).ToArray();
            if (words[0] != "GET" || (mark < 0 ? target : target[..mark]) != Path || hosts is not [var host] || host != authority || Interlocked.Exchange(ref answered, 1) != 0)
            {
                await PageAsync(stream, "404 Not Found", "There is nothing here.", limit.Token);
                return;
            }
            T result;
            try { result = read(mark < 0 ? null : Query(target[(mark + 1)..])); }
            catch (Exception error)
            {
                await TryPageAsync(stream, "400 Bad Request", "The sign-in did not work. Go back to tereditor to see why.", limit.Token);
                done.TrySetException(error);
                return;
            }
            await TryPageAsync(stream, "200 OK", "tereditor has the answer. You can close this tab and go back to tereditor.", limit.Token);
            done.TrySetResult(result);
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    private static async Task<string?> HeadAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxHead];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken);
            if (read == 0) return null;
            length += read;
            var end = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
            if (end >= 0) return Encoding.Latin1.GetString(buffer, 0, end);
        }
        return null;
    }

    /// <summary>The parameters of a query, or null when one is repeated or cannot be read.</summary>
    internal static IReadOnlyDictionary<string, string>? Query(string query)
    {
        var found = new Dictionary<string, string>();
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var at = pair.IndexOf('=');
            static string Decode(string text) => Uri.UnescapeDataString(text.Replace('+', ' '));
            if (!found.TryAdd(Decode(at < 0 ? pair : pair[..at]), at < 0 ? "" : Decode(pair[(at + 1)..]))) return null;
        }
        return found;
    }

    // The answer counts even when the browser went away before it read the page.
    private static async Task TryPageAsync(NetworkStream stream, string status, string text, CancellationToken cancellationToken)
    {
        try { await PageAsync(stream, status, text, cancellationToken); }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    private static async Task PageAsync(NetworkStream stream, string status, string text, CancellationToken cancellationToken)
    {
        var page = "<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><title>tereditor</title><p>" + text + "</p></html>";
        await stream.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {Encoding.UTF8.GetByteCount(page)}\r\n"
            + "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nContent-Security-Policy: default-src 'none'\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n" + page), cancellationToken);
    }
}