namespace Tereditor.Checks;

/// <summary>
/// A process the host's agent detection finds by name and whose environment it can read. A fixture agent written as a shell
/// script is named after its interpreter (<c>sh</c>) on macOS, not after its script as on Linux, and macOS shows no
/// environment of its system programs (<c>sh</c>, <c>sleep</c>), which the host reads to tell a launch from the app. A script
/// that ends by running this link instead is a process of this checks binary, named the same and as readable on both.
/// </summary>
internal static class FixtureProcess
{
    /// <summary>The flag with which this binary plays a fixture agent that waits for five minutes; Program.cs and CiCoverageChecks name it as a literal.</summary>
    internal const string HoldArgument = "--fake-agent-hold";

    /// <summary>The last line of a fixture script: replaces the script's shell with a process named <paramref name="name"/> that waits.</summary>
    internal static string Hold(string directory, string name)
    {
        if (OperatingSystem.IsWindows()) return "exec sleep 300\n"; // The fixture scripts do not run there.
        var self = Environment.ProcessPath!;
        var folder = Path.Combine(directory, ".processes");
        Directory.CreateDirectory(folder);
        var link = Path.Combine(folder, name);
        if (!File.Exists(link)) File.CreateSymbolicLink(link, self);
        var invocation = Path.GetFileNameWithoutExtension(self) == "dotnet" ? $"'{link}' '{typeof(FixtureProcess).Assembly.Location}'" : $"'{link}'";
        return $"exec {invocation} {HoldArgument}\n";
    }
}