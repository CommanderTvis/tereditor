using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;

using Microsoft.Win32.SafeHandles;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;

namespace Tereditor.UI.Terminal;

// Where a relay reaches the host's terminal sessions, and the same sessions for busy checks and closing.
public sealed record RemoteTerminalConnection(Uri Endpoint, string Token, ITerminalService Terminals);

// Runs as the child process of a relayed Metal terminal (MetalTerminals, checks and benchmarks only), attaching it to a host PTY session.
public static class TerminalRelay
{
    public const string Argument = "--terminal-relay";
    // Names a private one-use file with the endpoint and token; the token never appears in argv or in a shell's environment.
    public const string ConnectionVariable = "TEREDITOR_TERMINAL_RELAY";
    // Prefixes the status file of a shell that exited; any other status is a start failure.
    internal const string ExitStatus = "exit:";
    // Marks that a resume command was typed, never what it says; a failure to write it only loses the hint.
    internal const string PrefillReadySuffix = ".resume-ready";
    // The status of a relay whose session another window or client took over.
    internal const string DetachedStatus = "detached";
    // The status of a relay whose yielding attach found the session held by another client.
    internal const string YieldedStatus = "yielded";

    internal sealed record Connection(string Endpoint, string Token, string SessionId, string ClientId, string WorkspaceRoot, string StatusPath, string TabKey = "", bool Yield = false, string? Program = null, string? DirectoryFrom = null);

    internal static string Directory { get; } = Path.Combine(Path.GetTempPath(), "tereditor-relay-" + Environment.UserName);

    [UnsupportedOSPlatform("windows")]
    internal static string PrivateDirectory()
    {
        System.IO.Directory.CreateDirectory(Directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.SetUnixFileMode(Directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return Directory;
    }

    [UnsupportedOSPlatform("windows")]
    internal static string Write(string name, Connection connection)
    {
        var path = Path.Combine(PrivateDirectory(), name + ".json");
        using var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
        JsonSerializer.Serialize(stream, connection, AppJson.Default.Connection);
        return path;
    }

    public static int Run()
    {
        var path = Environment.GetEnvironmentVariable(ConnectionVariable);
        using var output = new FileStream(new SafeFileHandle(1, false), FileAccess.Write, 1);
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            Report(output, "The remote terminal connection is missing.");
            return 1;
        }
        Connection connection;
        try { connection = JsonSerializer.Deserialize(File.ReadAllBytes(path), AppJson.Default.Connection) ?? throw new InvalidDataException(); }
        finally { File.Delete(path); }
#pragma warning disable RS0030 // Process entry point: there is no dispatcher and no caller that could await.
        return RunAsync(connection, output).GetAwaiter().GetResult();
#pragma warning restore RS0030
    }

    private static async Task<int> RunAsync(Connection connection, FileStream output)
    {
        using var terminals = new RemoteTerminalAdapter(new Uri(connection.Endpoint), connection.Token);
        if (!TerminalDevice.TryGetSize(1, out var columns, out var rows)) (columns, rows) = (80, 24);
        ITerminalSession session;
        try
        {
            session = await terminals.AttachAsync(new(connection.SessionId, connection.WorkspaceRoot, connection.ClientId, columns, rows) { TabKey = connection.TabKey, Yield = connection.Yield, Program = connection.Program, DirectoryFrom = connection.DirectoryFrom });
        }
        catch (Exception error)
        {
            var message = error.Message;
            await File.WriteAllTextAsync(connection.StatusPath, message);
            Report(output, "Couldn’t start the shell: " + message);
            return 1;
        }
        var yielded = connection.Yield && session.Detached.IsCompleted;
        await using (session)
        {
            using var raw = TerminalDevice.EnterRawMode(0);
            using var resize = PosixSignalRegistration.Create((PosixSignal)28, signal =>
            {
                if (TerminalDevice.TryGetSize(1, out var width, out var height)) _ = session.ResizeAsync(width, height).AsTask();
            });
            var input = new Thread(() => Pump(session)) { IsBackground = true, Name = "tereditor relay input" };
            input.Start();
            try
            {
                output.Write(session.Replay.Span);
                output.Flush();
                // A revived agent's command is typed once the shell has printed something, so it never lands before the prompt.
                var prefill = session.Prefill;
                await foreach (var chunk in session.ReadAsync())
                {
                    output.Write(chunk.Span);
                    output.Flush();
                    if (prefill is not null && chunk.Length > 0 && !session.Watching)
                    {
                        await session.WriteAsync(Encoding.UTF8.GetBytes(prefill.Text + (prefill.Submit ? "\r" : "")));
                        if (TerminalResumeHint.IsOffer(prefill) && !session.Watching)
                            await MarkPrefillReady(connection.StatusPath);
                        prefill = null;
                    }
                }
                if (session.Detached.IsCompleted)
                {
                    await File.WriteAllTextAsync(connection.StatusPath, yielded ? YieldedStatus : DetachedStatus);
                    return 0;
                }
                var code = await session.Exit;
                await File.WriteAllTextAsync(connection.StatusPath, ExitStatus + code);
                return code;
            }
            catch (Exception error)
            {
                raw?.Dispose();
                var message = RemoteErrors.IsTransport(error) ? "The terminal connection was lost: " + error.Message : error.Message;
                await File.WriteAllTextAsync(connection.StatusPath, message);
                Report(output, message);
                return 1;
            }
            finally { ClearPrefillReady(connection.StatusPath); }
        }
    }

    private static async Task MarkPrefillReady(string status)
    {
        try { await File.WriteAllTextAsync(status + PrefillReadySuffix, "ready"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void ClearPrefillReady(string status)
    {
        try { File.Delete(status + PrefillReadySuffix); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void Pump(ITerminalSession session)
    {
        using var input = new FileStream(new SafeFileHandle(0, false), FileAccess.Read, 1);
        var buffer = new byte[16 * 1024];
        try
        {
            int count;
#pragma warning disable RS0030 // The relay's own input thread: blocking it holds back standard input until the host takes it.
            while ((count = input.Read(buffer)) > 0) session.WriteAsync(buffer.AsMemory(0, count).ToArray()).AsTask().GetAwaiter().GetResult();
#pragma warning restore RS0030
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
    }

    private static void Report(FileStream output, string message)
    {
        output.Write(Encoding.UTF8.GetBytes("\r\n" + message + "\r\n"));
        output.Flush();
    }
}