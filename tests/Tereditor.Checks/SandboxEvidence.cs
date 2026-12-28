using System.Diagnostics;

namespace Tereditor.Checks;

/// <summary>What the system itself recorded about a sandbox, for the message of a check that failed.</summary>
internal static class SandboxEvidence
{
    /// <summary>The latest refusals of the macOS kernel, each with its operation and path; empty on other systems. It never throws: it only adds to a failure.</summary>
    internal static async Task<string> Denials()
    {
        if (!OperatingSystem.IsMacOS()) return "";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            var start = new ProcessStartInfo("/usr/bin/log", ["show", "--last", "3m", "--style", "compact", "--predicate", "sender == \"Sandbox\" AND eventMessage CONTAINS \"deny\""])
            { RedirectStandardOutput = true, RedirectStandardError = true };
            using var process = Process.Start(start)!;
            try
            {
                var errors = process.StandardError.ReadToEndAsync(limit.Token);
                var lines = (await process.StandardOutput.ReadToEndAsync(limit.Token)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                // The kernel cuts a process's name after a few letters. A program that the plugin started has a name of its own.
                var own = lines.Where(line => line.Contains("Tereditor", StringComparison.Ordinal)).TakeLast(60).ToArray();
                return $"\nThe kernel's refusals ({lines.Length} in all, these of the runner):\n" + string.Join('\n', own.Length > 0 ? own : lines.TakeLast(30)) + (await errors).Trim();
            }
            finally { if (!process.HasExited) process.Kill(); }
        }
        catch (Exception error) { return "\nThe kernel's refusals could not be read: " + error.Message; }
    }
}