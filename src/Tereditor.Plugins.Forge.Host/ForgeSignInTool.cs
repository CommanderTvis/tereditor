using System.ComponentModel;
using System.Diagnostics;
using System.Text;

using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Forge.Host;

/// <summary>
/// Runs a forge's tool for a browser sign-in, where the tool prints the page or the code first and then waits: every line is handed on as it
/// comes. No terminal and no input, so the tool never prompts. The end follows the tool's exit, not its pipes, and a cancel stops only the tool:
/// a browser it opened may hold the pipes and must stay open.
/// </summary>
public static class ForgeSignInTool
{
    private const int Kept = 16 * 1024;

    /// <exception cref="Win32Exception">The tool is not installed.</exception>
    public static async Task<RepoHostToolResult> RunAsync(string tool, IReadOnlyList<string> args, IReadOnlyDictionary<string, string?> environment, Action<string> line, CancellationToken cancellationToken)
    {
        var program = await ExecutableSearch.FindAsync(tool, cancellationToken) ?? throw new Win32Exception(2, tool + " was not found.");
        var start = new ProcessStartInfo(program)
        {
            WorkingDirectory = Path.GetTempPath(),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        foreach (var (name, value) in environment)
        {
            if (value is null) start.Environment.Remove(name);
            else start.Environment[name] = value;
        }
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new Win32Exception(2, tool + " could not start.");
        process.StandardInput.Close();
        var output = new StringBuilder(); var error = new StringBuilder();
        var reading = Task.WhenAll(ReadAsync(process.StandardOutput, output, line), ReadAsync(process.StandardError, error, line));
        try { await process.WaitForExitAsync(cancellationToken); }
        catch (OperationCanceledException)
        {
            try { process.Kill(); }
            catch (Exception failure) when (failure is InvalidOperationException or Win32Exception) { }
            throw;
        }
        try { await reading.WaitAsync(TimeSpan.FromMilliseconds(500), CancellationToken.None); }
        catch (TimeoutException) { }
        return new(process.ExitCode, Snapshot(output), Snapshot(error));
    }

    private static string Snapshot(StringBuilder text) { lock (text) return text.ToString(); }

    private static async Task ReadAsync(StreamReader reader, StringBuilder text, Action<string> line)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } read)
            {
                lock (text) if (text.Length + read.Length < Kept) text.Append(read).Append('\n');
                line(read);
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { }
    }
}
