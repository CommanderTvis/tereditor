using Tereditor.Plugins.Agent.Host;

namespace Tereditor.Plugins.Pi.Host;

/// <summary>
/// `pi install` and `pi remove` for the Pi pane's Capabilities tab. They run the Pi a chat would run (the same command words, environment and
/// working directory) through the agents' shared runner (<see cref="AgentChanges"/>): no shell, stdin closed, a time bound and cancel, which kill
/// the whole process tree. Nothing is read from Pi's output but the last lines for a message. A change never writes <c>trust.json</c> (trust stays
/// the user's decision in Pi) and never sends <c>/reload</c> to an open chat.
/// </summary>
internal static class PiPackages
{
    /// <summary>How long a change may run; an install downloads the package.</summary>
    public static TimeSpan Limit { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>A source is one argument: no blanks, no control characters, and not a flag (<see cref="PiPackageSources.Valid"/>).</summary>
    public static bool ValidSource(string source) => PiPackageSources.Valid(source);

    /// <summary>The arguments after the Pi words: `install &lt;source&gt;`, with `-l` for the project's settings.</summary>
    public static IReadOnlyList<string> Arguments(string verb, string source, bool local) =>
        local ? [verb, source, "-l"] : [verb, source];

    /// <summary>Runs Pi with <paramref name="arguments"/>; throws <see cref="OperationCanceledException"/> when canceled.</summary>
    public static async Task<PiPackageResult> RunAsync(PiSpawn spawn, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        if (spawn.Blocked is { } reason) return new(false, reason);
        // Same words as a chat's child: a wrapper's remaining words and a Bun entry point come before Pi's own arguments.
        var words = spawn.Wrapper.Skip(1).Concat(spawn.Prefix).Concat(arguments).ToList();
        var (ok, output) = await AgentChanges.CommandAsync(new(spawn.Executable, words, spawn.Cwd)
        {
            Tool = "Pi",
            Environment = spawn.Environment,
            Limit = Limit,
            Started = spawn.Started
        }, cancellationToken);
        return new(ok, output);
    }
}