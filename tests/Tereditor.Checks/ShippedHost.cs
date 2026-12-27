using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Tereditor.Checks;

/// <summary>A shipped host process, started windowless on a free loopback port: <c>tereditor-host</c>, or the app with <c>--host-only</c>.</summary>
internal sealed class ShippedHost : IAsyncDisposable
{
    internal const string Token = "packaged-host-token";
    private readonly Process process;
    private readonly StringBuilder output = new();

    private ShippedHost(Process process, Uri address) => (this.process, Address) = (process, address);

    public Uri Address { get; }
    /// <summary>How many milliseconds it took to be ready.</summary>
    public long Started { get; private set; }
    public string Output { get { lock (output) return output.ToString(); } }

    /// <param name="environment">Changes the environment it starts with, which is otherwise this process's.</param>
    public static async Task<ShippedHost> StartAsync(string executable, IReadOnlyList<string> arguments, string workspace, string state, Action<IDictionary<string, string?>>? environment = null)
    {
        int port;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        var start = new ProcessStartInfo(executable, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = workspace };
        environment?.Invoke(start.Environment);
        start.Environment["TEREDITOR_ROOT"] = workspace;
        start.Environment["TEREDITOR_STATE_DIR"] = state;
        start.Environment["TEREDITOR_BIND"] = "127.0.0.1";
        start.Environment["TEREDITOR_PORT"] = port.ToString(CultureInfo.InvariantCulture);
        start.Environment["TEREDITOR_TOKEN"] = Token;
        var clock = Stopwatch.StartNew();
        var host = new ShippedHost(Process.Start(start)!, new Uri($"http://127.0.0.1:{port}"));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Line(string? line)
        {
            if (line is null) return;
            lock (host.output) host.output.AppendLine(line);
            if (line.StartsWith("TEREDITOR_HOST_READY ", StringComparison.Ordinal)) ready.TrySetResult();
        }
        host.process.OutputDataReceived += (_, data) => Line(data.Data);
        host.process.ErrorDataReceived += (_, data) => Line(data.Data);
        host.process.BeginOutputReadLine();
        host.process.BeginErrorReadLine();
        if (await Task.WhenAny(ready.Task, host.process.WaitForExitAsync(), Task.Delay(TimeSpan.FromSeconds(60))) != ready.Task)
        {
            await host.DisposeAsync();
            throw new InvalidOperationException($"The shipped host {executable} did not start.\n{host.Output}");
        }
        host.Started = clock.ElapsedMilliseconds;
        return host;
    }

    public async ValueTask DisposeAsync()
    {
        if (!process.HasExited) process.Kill(true);
        await process.WaitForExitAsync();
        process.Dispose();
    }
}