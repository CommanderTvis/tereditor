using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Freehand;

/// <summary>What a launch of Freehand is made of, shared by the UI half (the terminal line), the host half (the ACP agent) and the checks.</summary>
public sealed record FreehandLaunchOptions
{
    /// <summary>The model (<c>--model</c>); empty keeps Freehand's own choice.</summary>
    public string Model { get; init; } = "";
    /// <summary>Continue the newest session of the folder (<c>-c</c>).</summary>
    public bool Continue { get; init; }
    /// <summary>A session to resume by id (<c>--resume</c>).</summary>
    public string ResumeSessionId { get; init; } = "";
    /// <summary>The Model source's contributions (Model providers), applied to the <c>freehand</c> word.</summary>
    public IReadOnlyList<AgentLaunchContribution> Contributions { get; init; } = [];
}

/// <summary>
/// Facts about Freehand 0.1.5 (PyPI <c>freehand-ai</c>, read from its source; the npm package <c>freehand</c> is unrelated) and the launch rules built on them. Every launch runs tereditor's own
/// <c>freehand</c> program (<see cref="ProgramPath"/>), a small script the host writes: it sets <c>FREEHAND_HOME</c> to tereditor's Freehand home and
/// runs the Freehand in use. Global flags come before the command (<c>freehand [flags] acp</c>), as Freehand's argument parser has them.
/// </summary>
public static class FreehandLaunch
{
    /// <summary>The pinned release and its wheel on PyPI, checked by uv against this SHA-256 (the hash in the URL fragment).</summary>
    public const string PinnedVersion = "0.1.5";
    public const string Package = "freehand-ai";
    public const string WheelUrl = "https://files.pythonhosted.org/packages/af/ef/b74253794f3bf2f53669781fa1a58f9163f712dc0c68f12b74ae65b4e984/freehand_ai-0.1.5-py3-none-any.whl";
    public const string WheelSha256 = "11a1023f73d8fad74734b9d394146d7d37f535961f4dca448632d537637ca06a";
    /// <summary>The Python the pinned copy runs on (Freehand needs 3.10 or later); uv finds it or downloads it.</summary>
    public const string Python = "3.12";
    /// <summary>Freehand pins no dependency versions, so uv resolves them as of the pinned release's upload day (2026-12-09).</summary>
    public const string ExcludeNewer = "2026-12-10T00:00:00Z";
    public const string Executable = "freehand";
    public const string InstallUrl = "https://github.com/microsoft/FreeHand";

    /// <summary>Freehand reads this for its home (config, sign-in, sessions, skills); default <c>~/.freehand</c>.</summary>
    public const string HomeVariable = "FREEHAND_HOME";
    /// <summary>
    /// ACP sets this to the chat's MCP address (<c>AcpChildProfile.McpVariable</c>); a terminal has it already. The home's <c>tereditor</c> server
    /// reads it. ACP must not pass a server of that name as well: Freehand refuses the whole <c>session/new</c> (-32602) for a name the home has.
    /// </summary>
    public const string McpVariable = "TEREDITOR_MCP_URL";
    /// <summary>ACP sets this to the workspace's instruction text (<c>AcpChildProfile.InstructionsVariable</c>); the session hook appends it to the session's system prompt.</summary>
    public const string InstructionsVariable = "TEREDITOR_FREEHAND_INSTRUCTIONS";
    /// <summary>The program sets this to tereditor's instruction file, which the hook reads when <see cref="InstructionsVariable"/> is not set (a terminal).</summary>
    public const string InstructionsFileVariable = "TEREDITOR_FREEHAND_INSTRUCTIONS_FILE";
    /// <summary>A Model source names the key helper, the provider and the variable to fill here; the program runs the helper and puts the key in that variable, which <c>--api-key-env</c> names.</summary>
    public const string KeyHelperVariable = "FREEHAND_KEY_HELPER";
    public const string KeyProviderVariable = "FREEHAND_KEY_PROVIDER";
    public const string KeyNameVariable = "FREEHAND_KEY_VARIABLE";
    /// <summary>Every key variable starts with this (<c>FREEHAND_PROVIDER_KEY_&lt;PROVIDER&gt;</c>); the home keeps <see cref="KeyPattern"/> out of the agent's
    /// commands. Freehand reads a key only from a variable or its own <c>auth.json</c>, and tereditor writes no key into a file. There is no sandbox, so a
    /// command could still read the key from the Freehand process.</summary>
    public const string KeyPrefix = "FREEHAND_PROVIDER_KEY_";
    public const string KeyPattern = "FREEHAND_PROVIDER_KEY*";
    /// <summary>Set on the ACP agent when the Model source is blocked: the program prints it and exits, so a chat never runs on another account.</summary>
    public const string BlockedVariable = "FREEHAND_TEREDITOR_BLOCKED";
    /// <summary>The ACP agent entry tereditor keeps for Freehand; the child profile matches it by this id before its first start.</summary>
    public const string AgentId = "freehand";
    /// <summary>What Freehand answers in <c>agentInfo.name</c>, so a custom ACP agent that runs <c>freehand acp</c> matches too.</summary>
    public const string AgentName = "freehand";

    /// <summary>tereditor's Freehand folder under its state directory: the home, the program, the hook, the instruction file and the pinned copy.</summary>
    public static string Folder(string state) => Path.Combine(state, "freehand");
    public static string HomePath(string state) => Path.Combine(Folder(state), "home");
    public static string ProgramPath(string state) => Path.Combine(Folder(state), "bin", Executable);
    public static string HookPath(string state) => Path.Combine(Folder(state), "bin", "session-start");
    public static string InstructionsPath(string state) => Path.Combine(Folder(state), "instructions.md");
    public static string ManagedPath(string state) => Path.Combine(Folder(state), "managed");

    /// <summary>Why Freehand cannot run on this host, or null: Freehand needs POSIX bash and refuses to start on Windows (its <c>cli.main</c>).</summary>
    public static string? Unsupported(bool windows) => windows ? "Freehand does not run on Windows. It runs on macOS and Linux (and inside WSL)." : null;

    /// <summary>The terminal line: <c>[variables] &lt;program&gt; [model source flags] [--model m] [-c | --resume id]</c>.</summary>
    public static string Line(string program, FreehandLaunchOptions options)
    {
        var executable = ShellQuote(program);
        var parts = new List<string> { options.Contributions.Count > 0 ? AgentLaunchComposition.Apply(executable, Executable, options.Contributions) : executable };
        if (options.Model.Length > 0) parts.AddRange(["--model", ShellQuote(options.Model)]);
        if (options.ResumeSessionId.Length > 0) parts.AddRange(["--resume", ShellQuote(options.ResumeSessionId)]);
        else if (options.Continue) parts.Add("-c");
        return string.Join(' ', parts);
    }

    /// <summary>The ACP agent's arguments: the model source's flags, the model, then <c>acp</c>. A blocked source adds nothing; <see cref="AcpEnvironment"/> stops the start.
    /// A session keeps the provider it started with: opened again under another source it was seen to keep the old address and send no key.</summary>
    public static IReadOnlyList<string> AcpArguments(IReadOnlyList<AgentLaunchContribution> contributions, string model)
    {
        var words = new List<string>();
        if (AgentLaunchComposition.Blocked(contributions) is null) words.AddRange(contributions.SelectMany(contribution => contribution.Arguments));
        if (model.Length > 0) words.AddRange(["--model", model]);
        words.Add("acp");
        return words;
    }

    /// <summary>The ACP agent's variables from the model source: its own (the key helper's path and the provider id, never a key), or the blocked reason.</summary>
    public static IReadOnlyDictionary<string, string> AcpEnvironment(IReadOnlyList<AgentLaunchContribution> contributions, bool hasModel = false)
    {
        if (AgentLaunchComposition.Blocked(contributions) is { } reason) return new Dictionary<string, string> { [BlockedVariable] = reason };
        // Freehand's terminal refuses OpenAI Chat without a model; its ACP server would start one on another model, so the chat stops instead.
        var words = contributions.SelectMany(contribution => contribution.Arguments).ToArray();
        if (words.Contains("openai-chat") && !words.Contains("--model") && !hasModel)
            return new Dictionary<string, string> { [BlockedVariable] = "The model source needs a model for Freehand. Type one in Settings › Freehand › Model." };
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in contributions.SelectMany(contribution => contribution.Environment)) env.TryAdd(name, value);
        return env;
    }

    /// <summary>The variables tereditor owns on the ACP agent entry; the rest of the entry's environment is the user's and stays.</summary>
    public static IReadOnlyList<string> OwnedVariables { get; } = [KeyHelperVariable, KeyProviderVariable, KeyNameVariable, BlockedVariable];

    /// <summary>Quotes a word for a POSIX shell (single quotes).</summary>
    public static string ShellQuote(string value) =>
        value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || "_./-+=:@,".Contains(c)) ? value : "'" + value.Replace("'", "'\\''") + "'";
}