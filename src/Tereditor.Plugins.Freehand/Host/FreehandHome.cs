using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.Plugins.Acp;

namespace Tereditor.Plugins.Freehand.Host;

/// <summary>
/// tereditor's Freehand folder (<see cref="FreehandLaunch.Folder"/>): the Freehand home every launch uses, the program that starts Freehand there, the
/// session hook that adds tereditor's instructions, and the instruction file a terminal reads. The user's own <c>~/.freehand</c> is never read or
/// written: a session takes tereditor's server and instructions only from files in its home, and writing them there would change Freehand outside
/// tereditor. The cost is a second sign-in, and the user's own skills, hooks and <c>AGENTS.md</c> do not load. In the home's <c>config.json</c> only three keys are tereditor's: <c>mcp_servers.tereditor</c>, its entry in
/// <c>hooks.on_session_start</c> and the key variable in <c>shell_environment_policy.exclude</c>; every other key is Freehand's and stays as it is.
/// </summary>
internal sealed class FreehandHome(string state)
{
    /// <summary>The line that starts tereditor's part of a session's <c>prompt.md</c>; everything after it is replaced on each start.</summary>
    public const string Marker = "<!-- tereditor instructions -->";
    public const string ServerName = "tereditor";

    public string Home => FreehandLaunch.HomePath(state);
    public string Program => FreehandLaunch.ProgramPath(state);
    public string Hook => FreehandLaunch.HookPath(state);
    public string Instructions => FreehandLaunch.InstructionsPath(state);
    public string Config => Path.Combine(Home, "config.json");

    /// <summary>
    /// Writes the folder: the program runs <paramref name="program"/> (null: prints <paramref name="missing"/> and exits 1), the home's config gets
    /// tereditor's server (run by <paramref name="bridge"/>, or none) and hook, and the terminal's instruction file holds <paramref name="instructions"/>.
    /// Returns a plain sentence when the config could not be changed (it is not JSON); the rest is still written.
    /// </summary>
    public async Task<string?> WriteAsync(string? program, string missing, (string Command, IReadOnlyList<string> Args)? bridge, string instructions, CancellationToken token = default)
    {
        CreatePrivate(Home);
        Directory.CreateDirectory(Path.GetDirectoryName(Program)!);
        WriteIfChanged(Hook, HookScript(), executable: true);
        WriteIfChanged(Program, ProgramScript(Home, Instructions, program, missing), executable: true);
        WriteIfChanged(Instructions, instructions, executable: false);
        return await MergeConfigAsync(bridge, token);
    }

    /// <summary>The program every launch runs. It never holds a key: a Model source names the helper, and the key goes from the helper to Freehand's environment only.</summary>
    internal static string ProgramScript(string home, string instructions, string? program, string missing)
    {
        var q = FreehandLaunch.ShellQuote;
        var text = new StringBuilder();
        text.Append("#!/bin/sh\n");
        text.Append("# Written by tereditor: runs Freehand in tereditor's Freehand home. tereditor rewrites this file.\n");
        text.Append($"{FreehandLaunch.HomeVariable}={q(home)}\nexport {FreehandLaunch.HomeVariable}\n");
        text.Append($"if [ -z \"${{{FreehandLaunch.InstructionsVariable}:-}}\" ]; then {FreehandLaunch.InstructionsFileVariable}={q(instructions)}; export {FreehandLaunch.InstructionsFileVariable}; fi\n");
        text.Append($"if [ -n \"${{{FreehandLaunch.BlockedVariable}:-}}\" ]; then printf 'Freehand cannot start: %s\\n' \"${FreehandLaunch.BlockedVariable}\" >&2; exit 1; fi\n");
        var unreadable = q("Freehand cannot start: the Model source key could not be read. Save it again in Settings › Plugins › Model providers.");
        text.Append($"if [ -n \"${{{FreehandLaunch.KeyHelperVariable}:-}}\" ]; then\n");
        // Only a variable of tereditor's own form is filled: FREEHAND_PROVIDER_KEY_ and capitals, digits or underscores.
        text.Append($"  case \"${{{FreehandLaunch.KeyNameVariable}:-}}\" in {FreehandLaunch.KeyPrefix}*[!A-Z0-9_]*|\"\") echo {unreadable} >&2; exit 1 ;; {FreehandLaunch.KeyPrefix}?*) ;; *) echo {unreadable} >&2; exit 1 ;; esac\n");
        text.Append($"  key=$(\"${FreehandLaunch.KeyHelperVariable}\" \"${{{FreehandLaunch.KeyProviderVariable}:-}}\") || {{ echo {unreadable} >&2; exit 1; }}\n");
        text.Append($"  export \"${FreehandLaunch.KeyNameVariable}=$key\"\n");
        text.Append("  unset key\n");
        text.Append("fi\n");
        text.Append($"unset {FreehandLaunch.KeyHelperVariable} {FreehandLaunch.KeyProviderVariable} {FreehandLaunch.KeyNameVariable}\n");
        text.Append(program is { Length: > 0 } run ? $"exec {q(run)} \"$@\"\n" : $"echo {q(missing)} >&2\nexit 1\n");
        return text.ToString();
    }

    /// <summary>
    /// Freehand's <c>on_session_start</c> hook runs before the session's <c>prompt.md</c> is loaded (Freehand 0.1.5, <c>control.py</c> and <c>ui.py</c>:
    /// <c>hooks.attach</c>, then <c>agent.start()</c>). It reads the session id from the event on stdin, and replaces tereditor's part of that
    /// session's <c>prompt.md</c> with the text of <see cref="FreehandLaunch.InstructionsVariable"/>, else of the file in
    /// <see cref="FreehandLaunch.InstructionsFileVariable"/>. With neither, or a session it cannot find, it changes nothing. The terminal and the ACP
    /// server both run it; <c>freehand -p</c> runs no hooks.
    /// </summary>
    internal static string HookScript() =>
        "#!/bin/sh\n" +
        "# Written by tereditor: adds tereditor's instructions to a Freehand session's system prompt. tereditor rewrites this file.\n" +
        "input=$(cat)\n" +
        "sid=$(printf '%s' \"$input\" | sed -n 's/.*\"session\": *\"\\([A-Za-z0-9][A-Za-z0-9._-]*\\)\".*/\\1/p')\n" +
        $"[ -n \"$sid\" ] && [ -n \"${{{FreehandLaunch.HomeVariable}:-}}\" ] || exit 0\n" +
        $"prompt=\"${FreehandLaunch.HomeVariable}/sessions/$sid/prompt.md\"\n" +
        "[ -f \"$prompt\" ] || exit 0\n" +
        $"text=${{{FreehandLaunch.InstructionsVariable}:-}}\n" +
        $"if [ -z \"$text\" ] && [ -n \"${{{FreehandLaunch.InstructionsFileVariable}:-}}\" ] && [ -f \"${FreehandLaunch.InstructionsFileVariable}\" ]; then text=$(cat \"${FreehandLaunch.InstructionsFileVariable}\"); fi\n" +
        "[ -n \"$text\" ] || exit 0\n" +
        $"marker='{Marker}'\n" +
        "tmp=\"$prompt.tereditor.$$\"\n" +
        "if sed \"/^$marker\\$/,\\$d\" \"$prompt\" > \"$tmp\" && { printf '\\n%s\\n' \"$marker\"; printf '%s\\n' \"$text\"; } >> \"$tmp\"; then mv \"$tmp\" \"$prompt\"; else rm -f \"$tmp\"; fi\n";

    /// <summary>
    /// Sets tereditor's three keys in the home's <c>config.json</c> under Freehand's own lock file (<c>config.lock</c>, which Freehand locks around
    /// every write) and writes it only when it changed, through a file beside it. A file that is not a JSON object is left alone.
    /// </summary>
    internal async Task<string?> MergeConfigAsync((string Command, IReadOnlyList<string> Args)? bridge, CancellationToken token = default)
    {
        using var held = await LockAsync(token);
        JsonObject root;
        try
        {
            root = File.Exists(Config) ? JsonNode.Parse(File.ReadAllText(Config)) as JsonObject ?? throw new JsonException("not an object") : [];
        }
        catch (JsonException)
        {
            return $"Freehand's settings file is not valid JSON, so tereditor's tools and instructions were not added: {Config}";
        }
        var before = root.ToJsonString();
        var servers = root["mcp_servers"] as JsonObject;
        if (servers is null) root["mcp_servers"] = servers = [];
        if (bridge is { } run)
            servers[ServerName] = new JsonObject
            {
                ["command"] = run.Command,
                ["args"] = new JsonArray([.. run.Args.Select(arg => (JsonNode)JsonValue.Create(arg)!)]),
                ["env"] = new JsonObject { [AcpMcpBridge.UrlVariable] = "${" + FreehandLaunch.McpVariable + "}" }
            };
        else servers.Remove(ServerName);
        var hooks = root["hooks"] as JsonObject;
        if (hooks is null) root["hooks"] = hooks = [];
        var hookCommand = FreehandLaunch.ShellQuote(Hook);
        var starts = hooks["on_session_start"] switch
        {
            JsonArray list => list,
            JsonNode single => new JsonArray(single.DeepClone()),
            null => []
        };
        foreach (var item in starts.Where(item => IsOurHook(item, hookCommand)).ToArray()) starts.Remove(item);
        starts.Add((JsonNode)new JsonObject { ["command"] = hookCommand, ["timeout_s"] = 10 });
        hooks["on_session_start"] = starts;
        var policy = root["shell_environment_policy"] as JsonObject;
        if (policy is null) root["shell_environment_policy"] = policy = [];
        var exclude = policy["exclude"] as JsonArray;
        if (exclude is null) policy["exclude"] = exclude = [];
        if (!exclude.Any(item => item is JsonValue value && value.TryGetValue<string>(out var name) && name == FreehandLaunch.KeyPattern)) exclude.Add((JsonNode)JsonValue.Create(FreehandLaunch.KeyPattern)!);
        if (root.ToJsonString() == before && File.Exists(Config)) return null;
        var temporary = Config + ".tereditor.tmp";
        File.WriteAllText(temporary, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        File.Move(temporary, Config, overwrite: true);
        return null;
    }

    private static bool IsOurHook(JsonNode? item, string command) => item switch
    {
        JsonValue value when value.TryGetValue<string>(out var text) => text.Trim() == command,
        JsonObject entry => (entry["command"] as JsonValue)?.TryGetValue<string>(out var text) == true && text.Trim() == command,
        _ => false
    };

    // Freehand locks config.lock with flock around each read-modify-write; .NET's exclusive FileStream takes the same advisory lock on Unix.
    private async Task<IDisposable?> LockAsync(CancellationToken token)
    {
        var path = Path.Combine(Home, "config.lock");
        for (var attempt = 0; attempt < 50; attempt++)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 49) { await Task.Delay(20, token); }
        }
        return null;
    }

    private static void CreatePrivate(string directory)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void WriteIfChanged(string path, string text, bool executable)
    {
        if (File.Exists(path) && File.ReadAllText(path) == text) return;
        var temporary = path + ".tereditor.tmp";
        File.WriteAllText(temporary, text);
        if (executable && !OperatingSystem.IsWindows())
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        File.Move(temporary, path, overwrite: true);
    }
}