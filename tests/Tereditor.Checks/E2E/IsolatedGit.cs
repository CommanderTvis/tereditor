using System.Diagnostics;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks.E2E;

/// <summary>
/// Gives fixture repositories, and the git processes the app starts, a private Git
/// configuration with an identity and no commit signing, restoring the environment on dispose.
/// </summary>
internal sealed class IsolatedGit : IDisposable
{
    private static string[] Variables()
    {
        var count = int.TryParse(Environment.GetEnvironmentVariable("GIT_CONFIG_COUNT"), out var configured) ? configured : 0;
        return [
            "GIT_CONFIG_GLOBAL", "GIT_CONFIG_NOSYSTEM", "GIT_CONFIG_PARAMETERS", "GIT_CONFIG_COUNT",
            .. Enumerable.Range(0, Math.Max(0, count)).SelectMany(index => new[] { $"GIT_CONFIG_KEY_{index}", $"GIT_CONFIG_VALUE_{index}" })
        ];
    }

    private readonly string[] names = Variables();
    private readonly string?[] previous;

    internal IsolatedGit(string directory)
    {
        previous = names.Select(Environment.GetEnvironmentVariable).ToArray();
        Isolate(directory);
    }

    /// <summary>
    /// Isolates every git process this checks run starts, the app's and the fixtures' alike, so no fixture commit ever
    /// reads the developer's global or system configuration: no signing prompt, no identity, no hooks or aliases from
    /// it. Scoped instances restore to this, never to the real configuration.
    /// </summary>
    internal static void ForProcess() => Isolate(Path.Combine(CheckRoot.Root, "git"));

    /// <summary>A fixture commit sees signing off and the private identity, never the developer's configuration.</summary>
    internal static void CheckIsolation()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var global = Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL") ?? "";
        Require(global.Length > 0 && !global.StartsWith(home + Path.DirectorySeparatorChar + ".", StringComparison.Ordinal) &&
            Environment.GetEnvironmentVariable("GIT_CONFIG_NOSYSTEM") == "1" &&
            Environment.GetEnvironmentVariable("GIT_CONFIG_PARAMETERS") is null && Environment.GetEnvironmentVariable("GIT_CONFIG_COUNT") is null,
            "Checks must not read the developer's git configuration.");
        var repository = Repository(Path.Combine(Path.GetDirectoryName(global)!, "isolation-" + Guid.NewGuid().ToString("N")[..8]));
        Require(Run(repository, "config", "--get", "commit.gpgsign").Trim() == "false" &&
            Run(repository, "log", "-1", "--format=%an %G?").Trim() == "tereditor Checks N",
            "A fixture commit is unsigned and made by the checks identity.");
        DeleteFixture(repository);
    }

    internal static void DeleteFixture(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false
            };
            foreach (var file in Directory.EnumerateFiles(directory, "*", options))
            {
                var attributes = File.GetAttributes(file);
                if ((attributes & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            }
        }
        Directory.Delete(directory, true);
    }

    private static void Isolate(string directory)
    {
        foreach (var name in Variables().Skip(2)) Environment.SetEnvironmentVariable(name, null);
        Directory.CreateDirectory(directory);
        var config = Path.Combine(directory, "gitconfig");
        File.WriteAllText(config, "[user]\n\tname = tereditor Checks\n\temail = checks@tereditor.invalid\n[commit]\n\tgpgsign = false\n[tag]\n\tgpgsign = false\n[init]\n\tdefaultBranch = main\n");
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", config);
        Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
    }

    public void Dispose()
    {
        for (var index = 0; index < names.Length; index++) Environment.SetEnvironmentVariable(names[index], previous[index]);
    }

    internal static string Repository(string path, params (string Name, string Text)[] files)
    {
        Directory.CreateDirectory(path);
        Run(path, "init", "-b", "main");
        File.WriteAllText(Path.Combine(path, "README.md"), "# " + Path.GetFileName(path) + "\n");
        foreach (var (name, text) in files) File.WriteAllText(Path.Combine(path, name), text);
        Run(path, "add", "-A");
        Run(path, "commit", "-m", "seed");
        return path;
    }

    internal static string Run(string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        Require(process.ExitCode == 0, error.GetAwaiter().GetResult());
        return output.GetAwaiter().GetResult();
    }
}