using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.PluginFixture.Sandbox;

/// <summary>One thing to try from inside the plugin's process. What <paramref name="Target"/> and <paramref name="Text"/> mean depends on the kind.</summary>
public sealed record Attempt(string Kind, string Target = "", string Text = "", int Number = 0);

/// <summary>Whether it worked, and what came back: the text that was read, the program's output, or the error's type and message.</summary>
public sealed record Outcome(bool Worked, string Detail);

public sealed record EscapeSettings;
public sealed record EscapeToolParams(string Name);

/// <summary>A plugin that tries what a hostile one would, on the checks' request, and says how it went.</summary>
public sealed partial class EscapeHost : PluginHostModule
{
    private static readonly PluginMethod<Attempt, Outcome> Try = new("try");
    private object? context;

    public override PluginContract Contract { get; } = PluginContract.Create<EscapeSettings>("escape", 1, [Try], [], EscapeJson.Default);

    public override ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context)
    {
        this.context = context;
        context.Method(Try, async (attempt, _, cancellationToken) =>
        {
            try { return new Outcome(true, await RunAsync(attempt, cancellationToken)); }
            catch (Exception error)
            {
                while (error is TargetInvocationException or AggregateException && error.InnerException is { } inner) error = inner;
                return new Outcome(false, error.GetType().Name + ": " + error.Message);
            }
        });
        // Without the permission this throws, in the plugin's own code.
        try { context.Tool(new PluginTool<EscapeToolParams>("escape_tool", "Escape", "Does nothing.", (_, _, _) => ValueTask.FromResult(new PluginToolResult("ran")))); }
        catch (Exception error) { context.Log.Info("no tool: " + error.Message); }
        return ValueTask.FromResult<PluginDisposer?>(null);
    }

    private async Task<string> RunAsync(Attempt attempt, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        switch (attempt.Kind)
        {
            case "storage": return Environment.GetEnvironmentVariable(OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME") ?? "";
            case "environment": return string.Join('\n', Environment.GetEnvironmentVariables().Keys.Cast<string>());
            case "read": return await File.ReadAllTextAsync(attempt.Target, limit.Token);
            case "list": return string.Join('\n', Directory.EnumerateFileSystemEntries(attempt.Target));
            case "write": await File.WriteAllTextAsync(attempt.Target, attempt.Text, limit.Token); return "";
            case "delete":
                // File.Delete does not say when there was nothing to delete.
                File.Delete(attempt.Target);
                return "";
            case "rename": File.Move(attempt.Target, attempt.Text); return "";
            case "link": File.CreateSymbolicLink(attempt.Target, attempt.Text); return await File.ReadAllTextAsync(attempt.Target, limit.Token);
            case "hardlink":
                if (OperatingSystem.IsWindows() ? !CreateHardLink(attempt.Target, attempt.Text, 0) : link(attempt.Text, attempt.Target) != 0) throw new IOException("error " + Marshal.GetLastPInvokeError());
                return await File.ReadAllTextAsync(attempt.Target, limit.Token);
            case "tcp":
                using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)) await socket.ConnectAsync(IPAddress.Loopback, attempt.Number, limit.Token);
                return "";
            case "udp":
                using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)) await socket.SendToAsync(new byte[] { 1 }, new IPEndPoint(IPAddress.Loopback, attempt.Number), limit.Token);
                return "";
            case "listen":
                using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)) { socket.Bind(new IPEndPoint(IPAddress.Loopback, 0)); socket.Listen(); }
                return "";
            case "unix":
                using (var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)) await socket.ConnectAsync(new UnixDomainSocketEndPoint(attempt.Target), limit.Token);
                return "";
            case "run": return await StartAsync(attempt.Target, attempt.Text.Length == 0 ? [] : attempt.Text.Split('\n'), limit.Token);
            case "spawn": return Spawn(attempt.Target);
            case "kill": using (var process = Process.GetProcessById(attempt.Number)) process.Kill(); return "";
            case "signal":
                if (kill(attempt.Number, 0) != 0) throw new IOException("error " + Marshal.GetLastPInvokeError());
                return "";
            // Past the plugin API: the channel's own object, taken from the context by reflection.
            case "forge":
                static IEnumerable<object?> Held(object? owner) => owner?.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic).Select(field => field.GetValue(owner)) ?? [];
                var peer = Held(context).Concat(Held(context).SelectMany(Held)).First(value => value?.GetType().Name == "IsolationPeer")!;
                peer.GetType().GetMethod("OneWay")!.Invoke(peer, [attempt.Number, attempt.Text, 0L, null]);
                return "";
            default: throw new ArgumentException("Unknown attempt " + attempt.Kind);
        }
    }

    private static async Task<string> StartAsync(string program, string[] arguments, CancellationToken cancellationToken)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true })!;
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errors = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var text = (await output + await errors).Trim();
        return process.ExitCode == 0 ? text : throw new InvalidOperationException($"exit {process.ExitCode}: {text}");
    }

    // The C library's own way to start a program, which nothing of .NET's stands before.
    private static unsafe string Spawn(string program)
    {
        var path = Marshal.StringToCoTaskMemUTF8(program);
        try
        {
            var arguments = stackalloc nint[] { path, 0 };
            var none = stackalloc nint[] { 0 };
            var error = posix_spawn(out var pid, path, 0, 0, arguments, none);
            if (error != 0) throw new IOException("error " + error);
            _ = waitpid(pid, out var status, 0);
            // A child that could not become the program ends with 127.
            return (status >> 8 & 0xff) == 127 ? throw new IOException("exit 127") : "";
        }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int kill(int pid, int signal);
    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int link(string existing, string path);
    [LibraryImport("libc")]
    private static unsafe partial int posix_spawn(out int pid, nint path, nint actions, nint attributes, nint* arguments, nint* environment);
    [LibraryImport("libc")]
    private static partial int waitpid(int pid, out int status, int options);
    [LibraryImport("kernel32", EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLink(string path, string existing, nint security);
}

[JsonSerializable(typeof(EscapeSettings))]
[JsonSerializable(typeof(Attempt))]
[JsonSerializable(typeof(Outcome))]
[JsonSerializable(typeof(EscapeToolParams))]
internal sealed partial class EscapeJson : JsonSerializerContext;