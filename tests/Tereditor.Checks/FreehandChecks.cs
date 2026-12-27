using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Acp.Host;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Freehand;
using Tereditor.Plugins.Freehand.Host;
using Tereditor.Plugins.Providers;

namespace Tereditor.Checks;

/// <summary>
/// The Freehand plugin: the launch line and the ACP agent's arguments, the Model source's flags with no key in
/// them, tereditor's Freehand home (the config keys it owns and every other key kept), the program and the session hook run by a real shell over a
/// fixture <c>freehand</c>, and ACP with the Freehand host in the real plugin runtime: the agent entry it keeps, a chat that gets tereditor's address
/// and instructions in its launch variables and no <c>tereditor</c> entry in <c>mcpServers</c>, and the pane's answer with no e-mail address or key.
/// </summary>
internal static class FreehandChecks
{
    private const string Sentinel = "sk-freehand-sentinel-4711";
    private const string Email = "freehand-user-sentinel@example.com";

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("freehand: " + message);
    }

    internal static async Task Run(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        Directory.CreateDirectory(root);
        Manifest();
        Launch();
        ModelSource();
        await Home(Path.Combine(root, "home"));
        if (!OperatingSystem.IsWindows())
        {
            await Download(Path.Combine(root, "download"));
            await Program(Path.Combine(root, "program"));
            await Hook(Path.Combine(root, "hook"));
            await Runtime(Path.Combine(root, "runtime"));
        }
        Console.WriteLine("PASS freehand: launch, Model source, home, program, hook and the ACP child in the plugin runtime");
    }

    public class UvContext : DispatchProxy
    {
        internal readonly List<string> Calls = [];
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Calls.Add(method!.Name);
            IReadOnlyList<RuntimeStatus> none = [new(RuntimeKind.Uv, "uv", null, "", "", "", 0, false, "") { Downloadable = true }];
            return method.Name == "ResolveRuntimeAsync" ? ValueTask.FromResult(RuntimeResolution.Unavailable(RuntimeKind.Uv, "fixture")) : ValueTask.FromResult(none);
        }
    }

    private static void Manifest()
    {
        var manifest = FreehandManifest.Manifest;
        Require(manifest.Support == PluginSupportLevels.Early && !manifest.EnabledByDefault && manifest.UnavailableOn.Contains(HostKind.PureWeb), "Early support, off by default, not in a browser tab.");
        Require(manifest.DependsOn.Single().Id == AcpManifest.Id, "Freehand depends on ACP, whose chat and pane it uses.");
        Require(manifest.AgentRouting!.Accepts.Select(api => api.Kind).Order().SequenceEqual(new[] { ModelApiKinds.AnthropicMessages, ModelApiKinds.OpenAiChat, ModelApiKinds.OpenAiResponses }.Order()),
            "Freehand takes the OpenAI Responses, Anthropic Messages and OpenAI Chat APIs.");
        Require(FreehandHost.Profile.AgentIds.SequenceEqual([FreehandLaunch.AgentId]) && FreehandHost.Profile.AgentNames.Count == 0
            && FreehandHost.Profile.McpVariable == "THINKRAIL_MCP_URL" && FreehandHost.Profile.InstructionsVariable.Length > 0, "The child profile matches only the agent it keeps (a custom freehand agent has no tereditor server in its home) and names its two launch variables.");
        Require(FreehandLaunch.Unsupported(windows: true) is { Length: > 0 } reason && reason.Contains("Windows", StringComparison.Ordinal) && FreehandLaunch.Unsupported(windows: false) is null, "Windows is unavailable with the reason.");
    }

    private static void Launch()
    {
        Require(FreehandLaunch.Line("/s/freehand/bin/freehand", new()) == "/s/freehand/bin/freehand", "A plain start is the program alone.");
        Require(FreehandLaunch.Line("/s p/freehand", new() { Model = "gpt x", Continue = true }) == "'/s p/freehand' --model 'gpt x' -c", "The model and -c follow, quoted: " + FreehandLaunch.Line("/s p/freehand", new() { Model = "gpt x", Continue = true }));
        Require(FreehandLaunch.Line("/b/freehand", new() { ResumeSessionId = "20261214-1-abc", Continue = true }) == "/b/freehand --resume 20261214-1-abc", "A resume names the session and drops -c.");
        Require(FreehandLaunch.AcpArguments([], "").SequenceEqual(["acp"]) && FreehandLaunch.AcpArguments([], "m1").SequenceEqual(["--model", "m1", "acp"]), "The ACP agent runs acp after the global flags.");
        var blocked = new AgentLaunchContribution { BlockedReason = "Not ready." };
        Require(FreehandLaunch.AcpArguments([blocked], "").SequenceEqual(["acp"]) && FreehandLaunch.AcpEnvironment([blocked])[FreehandLaunch.BlockedVariable] == "Not ready.", "A blocked source adds no flags and stops the chat's start.");
        Require(FreehandLaunch.Line("/b/freehand", new() { Contributions = [blocked] }).StartsWith("sh -c", StringComparison.Ordinal), "A blocked source prints the reason in a terminal.");
    }

    private static void ModelSource()
    {
        static ProviderDefinition Bundled(string id) => BundledProviders.All.Single(provider => provider.Id == id);
        const string Helper = "/state/providers/bin/provider-key";
        var report = new ModelProvidersReport([new(Bundled("openai"), true), new(Bundled("anthropic"), true), new(Bundled("mistral"), true)], [new(ProviderLaunch.Freehand, "openai")]) { Helper = Helper };
        Require(ProviderLaunch.For(ProviderLaunch.Freehand, null) is null && ProviderLaunch.For(ProviderLaunch.Freehand, report with { Sources = [] }) is null, "With no source the Freehand launch is its own.");
        var openai = ProviderLaunch.For(ProviderLaunch.Freehand, report)!;
        Require(openai.Arguments.SequenceEqual(["--provider", "openai-responses", "--api-base", "https://api.openai.com/v1", "--api-key-env", "FREEHAND_PROVIDER_KEY_OPENAI"]), "OpenAI goes through the Responses API with its own key variable: " + string.Join(' ', openai.Arguments));
        Require(openai.Environment[ProviderLaunch.FreehandKeyHelper] == Helper && openai.Environment[ProviderLaunch.FreehandKeyProvider] == "openai" && openai.Environment[ProviderLaunch.FreehandKeyName] == "FREEHAND_PROVIDER_KEY_OPENAI" && openai.Provider is { Length: > 0 }, "The helper and the provider id ride in variables, and the source has a name.");
        Require(ProviderLaunch.FreehandKeyHelper == FreehandLaunch.KeyHelperVariable && ProviderLaunch.FreehandKeyProvider == FreehandLaunch.KeyProviderVariable && ProviderLaunch.FreehandKeyName == FreehandLaunch.KeyNameVariable && ProviderLaunch.FreehandKeyPrefix == FreehandLaunch.KeyPrefix, "Both plugins name the same variables.");
        Require(anthropicKey(report) != "FREEHAND_PROVIDER_KEY_OPENAI", "Each provider has its own key variable, so a resumed session never gets another provider's key.");
        var anthropic = ProviderLaunch.For(ProviderLaunch.Freehand, report with { Sources = [new(ProviderLaunch.Freehand, "anthropic")] })!;
        Require(anthropic.Arguments.Take(4).SequenceEqual(["--provider", "anthropic", "--api-base", "https://api.anthropic.com"]), "Anthropic goes through the Messages API.");
        var router = ProviderLaunch.For(ProviderLaunch.Freehand, report with { Sources = [new(ProviderLaunch.Freehand, "mistral") { Model = "vendor/model-1" }] })!;
        Require(router.Arguments.Contains("openai-chat") && router.Arguments.SkipWhile(word => word != "--model").Skip(1).FirstOrDefault() == "vendor/model-1", "OpenAI Chat carries the source's model: " + string.Join(' ', router.Arguments));
        var noHelper = report with { Helper = null };
        Require(ProviderLaunch.For(ProviderLaunch.Freehand, noHelper)?.BlockedReason is { Length: > 0 }, "A missing key helper blocks the start.");
        foreach (var contribution in new[] { openai, anthropic, router })
            Require(!string.Join(' ', contribution.Arguments.Concat(contribution.Environment.Values)).Contains(Sentinel, StringComparison.Ordinal), "No key is in a contribution.");
        var chat = new AgentLaunchContribution { Arguments = ["--provider", "openai-chat", "--api-base", "http://localhost:1/v1"] };
        Require(FreehandLaunch.AcpEnvironment([chat]).ContainsKey(FreehandLaunch.BlockedVariable) && !FreehandLaunch.AcpEnvironment([chat], hasModel: true).ContainsKey(FreehandLaunch.BlockedVariable),
            "An OpenAI Chat source with no model stops the chat; a model on the Freehand page lets it start.");
        var line = FreehandLaunch.Line("/s/freehand/bin/freehand", new() { Contributions = [openai] });
        Require(line.Contains("FREEHAND_KEY_HELPER=", StringComparison.Ordinal) && line.Contains("/s/freehand/bin/freehand --provider openai-responses", StringComparison.Ordinal), "The terminal line applies the source to the freehand word: " + line);
    }

    private static string anthropicKey(ModelProvidersReport report) =>
        ProviderLaunch.For(ProviderLaunch.Freehand, report with { Sources = [new(ProviderLaunch.Freehand, "anthropic")] })!.Environment[ProviderLaunch.FreehandKeyName];

    private static async Task Home(string directory)
    {
        var home = new FreehandHome(directory);
        Directory.CreateDirectory(home.Home);
        File.WriteAllText(home.Config, """{"model": "mine", "projects": {"/p": "trusted"}, "hooks": {"post_turn": ["notify.sh"], "on_session_start": "mine.sh"}, "mcp_servers": {"docs": {"url": "https://docs.example/mcp"}}, "shell_environment_policy": {"inherit": "core"}}""");
        Require(await home.WriteAsync("/usr/bin/freehand", "", ("/app/tereditor", ["--acp-mcp-bridge"]), "TEXT") is null, "The home is written.");
        var config = JsonNode.Parse(File.ReadAllText(home.Config))!.AsObject();
        Require(config["model"]!.GetValue<string>() == "mine" && config["projects"]!["/p"]!.GetValue<string>() == "trusted" && config["mcp_servers"]!["docs"] is not null && config["hooks"]!["post_turn"] is not null, "Freehand's own keys stay.");
        var server = config["mcp_servers"]!["tereditor"]!;
        Require(server["command"]!.GetValue<string>() == "/app/tereditor" && server["env"]![AcpMcpBridge.UrlVariable]!.GetValue<string>() == "${THINKRAIL_MCP_URL}", "tereditor's server runs the bridge with the launch's address.");
        var starts = config["hooks"]!["on_session_start"]!.AsArray();
        Require(starts.Count == 2 && starts[0]!.GetValue<string>() == "mine.sh" && starts[1]!["command"]!.GetValue<string>() == FreehandLaunch.ShellQuote(home.Hook), "The user's start hook stays and tereditor's follows it.");
        Require(config["shell_environment_policy"]!["inherit"]!.GetValue<string>() == "core" && config["shell_environment_policy"]!["exclude"]!.AsArray().Single()!.GetValue<string>() == FreehandLaunch.KeyPattern, "The key variable is kept out of the agent's commands.");
        var written = File.GetLastWriteTimeUtc(home.Config);
        var text = File.ReadAllText(home.Config);
        await home.WriteAsync("/usr/bin/freehand", "", ("/app/tereditor", ["--acp-mcp-bridge"]), "TEXT");
        Require(File.ReadAllText(home.Config) == text && File.GetLastWriteTimeUtc(home.Config) == written, "A second write changes nothing.");
        Require(JsonNode.Parse(File.ReadAllText(home.Config))!["hooks"]!["on_session_start"]!.AsArray().Count == 2, "The hook is never added twice.");
        File.WriteAllText(home.Config, "{ not json");
        Require(await home.WriteAsync(null, "missing", null, "TEXT") is { } problem && problem.Contains("not valid JSON", StringComparison.Ordinal) && File.ReadAllText(home.Config) == "{ not json", "A config that is not JSON is left alone, and the reason is given.");
        Require(File.ReadAllText(home.Instructions) == "TEXT" && File.ReadAllText(home.Program).Contains("missing", StringComparison.Ordinal), "The instruction file and the program are written.");
        Require(!File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".freehand", "config.json.tereditor.tmp")), "The user's own Freehand home is never touched.");
    }

    private static async Task<string> Shell(string script, IReadOnlyDictionary<string, string>? env = null, string? input = null)
    {
        var start = new ProcessStartInfo("/bin/sh", ["-c", script]) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        foreach (var (name, value) in env ?? new Dictionary<string, string>()) start.Environment[name] = value;
        using var process = Process.Start(start)!;
        await process.StandardInput.WriteAsync(input ?? "");
        process.StandardInput.Close();
        var output = await process.StandardOutput.ReadToEndAsync() + await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return $"exit={process.ExitCode}\n" + output;
    }

    /// <summary>A fixture <c>freehand</c>: <c>--version</c>, <c>status</c> with an e-mail address and a key name, and otherwise a record of what it got.</summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static string Fixture(string directory)
    {
        var fake = Path.Combine(directory, "fake-freehand");
        File.WriteAllText(fake, $$"""
            #!/bin/sh
            case "$1" in
              --version) echo "freehand 0.1.5" ;;
              status) echo "Signed in with ChatGPT as {{Email}}"; echo "Using ChatGPT plan"; echo "API key OPENAI_API_KEY: environment"; echo "API key bad name: saved"; echo "Provider of new sessions: anthropic"; echo "Credentials: $FREEHAND_HOME/auth.json" ;;
              *) echo "args=$*"; echo "home=$FREEHAND_HOME"; echo "file=${TEREDITOR_FREEHAND_INSTRUCTIONS_FILE:-}"; echo "key=${FREEHAND_PROVIDER_KEY_OPENAI:-}"; echo "helper=${FREEHAND_KEY_HELPER:-}${FREEHAND_KEY_VARIABLE:-}" ;;
            esac
            """.Replace("\r", "", StringComparison.Ordinal) + "\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return fake;
    }

    /// <summary>The download runs <c>uv tool install</c> with the pinned wheel, even when Runtimes hands uv over with its "tool run" arguments.</summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static async Task Download(string directory)
    {
        Directory.CreateDirectory(directory);
        var uv = Path.Combine(directory, "fake-uv");
        var spec = $"{FreehandLaunch.Package} @ {FreehandLaunch.WheelUrl}#sha256={FreehandLaunch.WheelSha256}";
        File.WriteAllText(uv, $$"""
            #!/bin/sh
            if [ "$1 $2" != "tool install" ]; then echo "error: Package \`$3\` does not provide any executables." >&2; exit 2; fi
            for last; do :; done
            if [ "$last" != "{{spec}}" ] || [ "$UV_NO_CONFIG" != 1 ]; then echo "error: unexpected install: $*" >&2; exit 2; fi
            mkdir -p "$UV_TOOL_BIN_DIR"
            printf '#!/bin/sh\necho "freehand 0.1.5"\n' > "$UV_TOOL_BIN_DIR/freehand"; chmod +x "$UV_TOOL_BIN_DIR/freehand"
            """.Replace("\r", "", StringComparison.Ordinal) + "\n");
        File.SetUnixFileMode(uv, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var resolution = new RuntimeResolution(RuntimeKind.Uv, true, uv, ["tool", "run"], new Dictionary<string, string>(), null, "", false);
        var managed = new FreehandManaged(Path.Combine(directory, "managed"), (_, _) => Task.FromResult(resolution));
        managed.Start();
        var clock = Stopwatch.StartNew();
        while (managed.State().Installing)
        {
            Require(clock.Elapsed < TimeSpan.FromSeconds(30), "The download finishes.");
            await Task.Delay(20);
        }
        Require(managed.State().Error.Length == 0 && managed.InstalledVersion() == FreehandLaunch.PinnedVersion, "The download runs uv tool install with the pinned wheel and not uv's tool run arguments: " + managed.State().Error);

        // The click on Download also allows uv: it is downloaded directly, never through a request that asks again.
        var context = DispatchProxy.Create<IPluginHostContext, UvContext>();
        var calls = ((UvContext)(object)context).Calls;
        await FreehandManaged.ResolveUvAsync(context, directory, default);
        Require(calls.SequenceEqual(["RuntimeStatusAsync", "DownloadRuntimeAsync", "ResolveRuntimeAsync"]), "Freehand's Download asks a second time for uv: " + string.Join(", ", calls));

        var failing = Path.Combine(directory, "failing-uv");
        File.WriteAllText(failing, "#!/bin/sh\necho 'error: no network' >&2\nexit 1\n");
        File.SetUnixFileMode(failing, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var broken = new FreehandManaged(Path.Combine(directory, "broken"), (_, _) => Task.FromResult(resolution with { Command = failing }));
        broken.Start();
        clock.Restart();
        while (broken.State().Installing)
        {
            Require(clock.Elapsed < TimeSpan.FromSeconds(30), "The failing download ends.");
            await Task.Delay(20);
        }
        var error = broken.State().Error;
        Require(error.Contains("error: no network", StringComparison.Ordinal) && error.Contains("press Download again", StringComparison.OrdinalIgnoreCase), "A failed download says what failed and what to do: " + error);
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static async Task Program(string directory)
    {
        Directory.CreateDirectory(directory);
        var fake = Fixture(directory);
        var helper = Path.Combine(directory, "provider-key");
        File.WriteAllText(helper, $"#!/bin/sh\n[ \"$1\" = openai ] && echo {Sentinel}\n");
        File.SetUnixFileMode(helper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var home = new FreehandHome(directory);
        await home.WriteAsync(fake, "", null, "TEXT");
        var plain = await Shell(FreehandLaunch.Line(home.Program, new() { Model = "m1" }));
        Require(plain.Contains("args=--model m1", StringComparison.Ordinal) && plain.Contains("home=" + home.Home, StringComparison.Ordinal) && plain.Contains("file=" + home.Instructions, StringComparison.Ordinal) && plain.Contains("key=\n", StringComparison.Ordinal), "The program runs Freehand in tereditor's home with the instruction file: " + plain);
        var source = new AgentLaunchContribution { Arguments = ["--provider", "openai-responses"], Environment = new Dictionary<string, string> { [FreehandLaunch.KeyHelperVariable] = helper, [FreehandLaunch.KeyProviderVariable] = "openai", [FreehandLaunch.KeyNameVariable] = "FREEHAND_PROVIDER_KEY_OPENAI" } };
        var line = FreehandLaunch.Line(home.Program, new() { Contributions = [source] });
        Require(!line.Contains(Sentinel, StringComparison.Ordinal), "The line holds no key.");
        var keyed = await Shell(line);
        Require(keyed.Contains("key=" + Sentinel, StringComparison.Ordinal) && keyed.Contains("helper=\n", StringComparison.Ordinal) && keyed.Contains("args=--provider openai-responses", StringComparison.Ordinal), "The program puts the helper's key in Freehand's variable and drops the helper's: " + keyed);
        Require(!File.ReadAllText(home.Program).Contains(Sentinel, StringComparison.Ordinal), "The program file holds no key.");
        var odd = await Shell(FreehandLaunch.Line(home.Program, new() { Contributions = [source with { Environment = new Dictionary<string, string>(source.Environment) { [FreehandLaunch.KeyNameVariable] = "PATH" } }] }));
        Require(odd.StartsWith("exit=1", StringComparison.Ordinal) && !odd.Contains("args=", StringComparison.Ordinal), "The program fills only a key variable of tereditor's form: " + odd);
        var failing = await Shell(FreehandLaunch.Line(home.Program, new() { Contributions = [source with { Environment = new Dictionary<string, string> { [FreehandLaunch.KeyHelperVariable] = "/bin/false" } }] }));
        Require(failing.StartsWith("exit=1", StringComparison.Ordinal) && failing.Contains("key could not be read", StringComparison.Ordinal) && !failing.Contains("args=", StringComparison.Ordinal), "A helper that fails stops the start: " + failing);
        var stopped = await Shell($"{FreehandLaunch.BlockedVariable}='Not ready.' {FreehandLaunch.ShellQuote(home.Program)}");
        Require(stopped.StartsWith("exit=1", StringComparison.Ordinal) && stopped.Contains("Not ready.", StringComparison.Ordinal) && !stopped.Contains("args=", StringComparison.Ordinal), "A blocked source stops the ACP agent's start: " + stopped);
        await home.WriteAsync(null, "Freehand is not downloaded yet.", null, "TEXT");
        var missing = await Shell(FreehandLaunch.ShellQuote(home.Program));
        Require(missing.StartsWith("exit=1", StringComparison.Ordinal) && missing.Contains("Freehand is not downloaded yet.", StringComparison.Ordinal), "With no Freehand the program says why: " + missing);
    }

    private static async Task Hook(string directory)
    {
        var home = new FreehandHome(directory);
        await home.WriteAsync("/bin/true", "", null, "From the file.");
        const string Id = "20261214-105924-cc658c";
        var prompt = Path.Combine(home.Home, "sessions", Id, "prompt.md");
        Directory.CreateDirectory(Path.GetDirectoryName(prompt)!);
        File.WriteAllText(prompt, "You are a coding agent.\n");
        var input = $$"""{"event": "on_session_start", "session": "{{Id}}", "cwd": "/w"}""";
        var hook = FreehandLaunch.ShellQuote(home.Hook);
        Dictionary<string, string> Env(string? text) => text is null
            ? new() { ["FREEHAND_HOME"] = home.Home, [FreehandLaunch.InstructionsFileVariable] = home.Instructions }
            : new() { ["FREEHAND_HOME"] = home.Home, [FreehandLaunch.InstructionsVariable] = text, [FreehandLaunch.InstructionsFileVariable] = home.Instructions };
        await Shell(hook, Env("# You are running inside tereditor\nUse the tools."), input);
        var once = File.ReadAllText(prompt);
        Require(once.StartsWith("You are a coding agent.\n", StringComparison.Ordinal) && once.Contains(FreehandHome.Marker + "\n# You are running inside tereditor\nUse the tools.\n", StringComparison.Ordinal), "The hook appends the chat's text: " + once);
        await Shell(hook, Env("Second text."), input);
        var twice = File.ReadAllText(prompt);
        Require(twice.Split(FreehandHome.Marker).Length == 2 && twice.EndsWith(FreehandHome.Marker + "\nSecond text.\n", StringComparison.Ordinal) && !twice.Contains("Use the tools.", StringComparison.Ordinal), "A second start replaces tereditor's part: " + twice);
        await Shell(hook, Env(null), input);
        Require(File.ReadAllText(prompt).EndsWith(FreehandHome.Marker + "\nFrom the file.\n", StringComparison.Ordinal), "Without the variable the hook reads the instruction file.");
        var before = File.ReadAllText(prompt);
        await Shell(hook, Env("x"), """{"event": "on_session_start", "session": "../../etc", "cwd": "/w"}""");
        await Shell(hook, new Dictionary<string, string> { ["FREEHAND_HOME"] = home.Home }, input);
        Require(File.ReadAllText(prompt) == before, "A session id that is not a plain name, or no text, changes nothing.");
    }

    private static string Settings(string command, string model) => new JsonObject { ["source"] = "system", ["command"] = command, ["model"] = model }.ToJsonString();

    private sealed class Transport(AcpFakeAgent agent) : IAcpTransport
    {
        public Stream FromAgent => agent.ClientInput;
        public Stream ToAgent => agent.ClientOutput;
        public string ErrorTail => "";
        public ValueTask DisposeAsync() => agent.DisposeAsync();
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static async Task Runtime(string directory)
    {
        Directory.CreateDirectory(directory);
        var workspace = Path.Combine(directory, "work");
        Directory.CreateDirectory(Path.Combine(workspace, ".git"));
        File.WriteAllText(Path.Combine(workspace, "AGENTS.md"), "Project rule.\n");
        var fake = Fixture(directory);
        var stateDirectory = Path.Combine(directory, "state");
        var state = new HostStateStore(stateDirectory);
        var started = new ConcurrentQueue<(AcpAgentEntry Entry, AcpFakeAgent Agent)>();
        var log = new ConcurrentQueue<string>();
        var acp = new AcpHost
        {
            DataDirectory = Path.Combine(directory, "data"),
            EnvironmentVariable = _ => null,
            Connect = (entry, _) =>
            {
                var agent = new AcpFakeAgent { AgentName = "freehand", McpHttp = true };
                started.Enqueue((entry, agent));
                return Task.FromResult<IAcpTransport>(new Transport(agent));
            }
        };
        await using var runtime = new PluginRuntime(new PluginHostSeams
        {
            StateDirectory = stateDirectory,
            State = state,
            Terminals = new AcpSignInChecks.Terminals(),
            PublicBaseUrl = () => "http://127.0.0.1:1",
            Builtins = [(AcpManifest.Manifest, acp), (FreehandManifest.Manifest, new FreehandHost { State = stateDirectory, Windows = false })],
            Log = (scope, level, message) => log.Enqueue($"[{level}] {scope}: {message}"),
            Worktrees = (_, _) => Task.FromResult<IReadOnlyList<WorktreeInfo>>([])
        });
        await state.ChangeAsync([HostStateChange.PluginEnabled(AcpManifest.Id, true), HostStateChange.PluginEnabled(FreehandManifest.Id, true),
            HostStateChange.PluginSettings(FreehandManifest.Id, Settings(fake, ""))]);
        await runtime.Start();
        async Task<T> Call<P, T>(string plugin, PluginMethod<P, T> method, P parameters) => PluginJson.Convert<T>(await runtime.CallAsync(new(plugin, method.Name, parameters, "desk")));
        var clock = Stopwatch.StartNew();
        while ((await runtime.ListAsync()).Single(entry => entry.Id == FreehandManifest.Id).Status != PluginStatus.Active)
        {
            Require(clock.Elapsed < TimeSpan.FromSeconds(10), "The Freehand plugin starts after ACP:\n" + string.Join('\n', log));
            await Task.Delay(20);
        }
        var status = await Call(FreehandManifest.Id, FreehandContract.Status, new FreehandNoParams());
        Require(status.Usable && status.Version == "0.1.5" && status.LaunchCommand == FreehandLaunch.ProgramPath(stateDirectory), "The status finds the fixture and names tereditor's program: " + status + "\n" + string.Join('\n', log));
        var entry = (await Call(AcpManifest.Id, AcpContract.Agents, new AcpNoParams())).Agents.Single(agent => agent.Id == FreehandLaunch.AgentId);
        Require(entry.Command == status.LaunchCommand && entry.Args.SequenceEqual(["acp"]) && entry.Origin == "custom", "ACP has a Freehand agent that runs tereditor's program with acp.");
        // What the user sets on the agent stays when the host updates it.
        entry.Enabled = false;
        entry.Env = new Dictionary<string, string> { ["MINE"] = "1" };
        await Call(AcpManifest.Id, AcpContract.AddAgent, entry);
        await state.ChangeAsync([HostStateChange.PluginSettings(FreehandManifest.Id, Settings(fake, "m2"))]);
        await Call(FreehandManifest.Id, FreehandContract.Status, new FreehandNoParams());
        var updated = (await Call(AcpManifest.Id, AcpContract.Agents, new AcpNoParams())).Agents.Single(agent => agent.Id == FreehandLaunch.AgentId);
        Require(updated.Args.SequenceEqual(["--model", "m2", "acp"]) && !updated.Enabled && updated.Env.GetValueOrDefault("MINE") == "1", "The model reaches the agent's arguments and the user's choices stay.");
        updated.Enabled = true;
        await Call(AcpManifest.Id, AcpContract.AddAgent, updated);

        await Call(AcpManifest.Id, AcpContract.Choose, new AcpChooseParams(workspace, "fh1", FreehandLaunch.AgentId));
        await Call(AcpManifest.Id, ChatContract.Open, new ChatOpenParams(workspace, "fh1"));
        clock.Restart();
        while (true)
        {
            var pushes = await Call(AcpManifest.Id, ChatContract.Snapshot, new ChatKey(workspace, "fh1"));
            var header = pushes.OfType<ChatHeaderPush>().Last().Header;
            if (header.Status == ChatStatus.Idle && header.SessionId is not null) break;
            Require(clock.Elapsed < TimeSpan.FromSeconds(20), $"The Freehand chat opens: {header.Status} {header.Error}\n" + string.Join('\n', log));
            await Task.Delay(20);
        }
        var (launched, fakeAgent) = started.Last();
        Require(launched.Env.GetValueOrDefault(FreehandLaunch.McpVariable) is { } url && url.StartsWith("http://127.0.0.1:1/", StringComparison.Ordinal) && url.Contains("/mcp/", StringComparison.Ordinal), "The chat's MCP address is in the agent's launch variable.");
        Require(launched.Env.GetValueOrDefault(FreehandLaunch.InstructionsVariable) is { } text && text.Contains("You are running inside tereditor", StringComparison.Ordinal), "The instructions are in the agent's launch variable.");
        Require(launched.Env.GetValueOrDefault("MINE") == "1", "The user's variables reach the agent too.");
        JsonNode? opened;
        lock (fakeAgent.Last) opened = fakeAgent.Last.GetValueOrDefault("session/new");
        Require(opened?["mcpServers"] is JsonArray servers && servers.All(server => server?["name"]?.GetValue<string>() != "tereditor"), "tereditor's own entry is left out of mcpServers, which Freehand would refuse beside its own server of that name.");
        clock.Restart();
        while ((await Call(AcpManifest.Id, AcpContract.Agents, new AcpNoParams())).Agents.Single(agent => agent.Id == FreehandLaunch.AgentId).TereditorSupport != "both")
        {
            Require(clock.Elapsed < TimeSpan.FromSeconds(10), "The agent's support reads both: tools and instructions.");
            await Task.Delay(20);
        }

        var info = await Call(AcpManifest.Id, AcpContract.Child, new AcpChildParams(workspace, FreehandLaunch.AgentId));
        var answer = info.Answer ?? throw new InvalidOperationException("freehand: the child answers: " + info.Error);
        Require(info.Label == "Freehand" && answer.Files.Select(file => file.Label).SequenceEqual(["tereditor's instructions", "AGENTS.md"]), "The Context tab lists tereditor's instructions and the project's AGENTS.md: " + string.Join(", ", answer.Files.Select(file => file.Label)));
        Require(answer.Files[1].Note.Contains("trust", StringComparison.Ordinal), "An untrusted project's file says Freehand reads it only once trusted.");
        Require(answer.Items.Any(item => item is { Kind: "mcp", Name: "tereditor" }) && answer.Items.Any(item => item.Kind == "hook" && item.Detail.Single().Contains("tereditor's", StringComparison.Ordinal)), "The Capabilities tab shows tereditor's server and hook.");
        Require(answer.Values.Any(value => value is { Tab: "account", Label: "ChatGPT", Value: "Signed in" }) && answer.Values.Any(value => value is { Tab: "account", Label: "OPENAI_API_KEY", Value: "Set in the environment" })
            && answer.Values.Any(value => value is { Tab: "account", Label: "Model provider", Value: "anthropic (Freehand's own)" }), "The Account tab reads freehand status: " + string.Join("; ", answer.Values.Select(value => value.Label + "=" + value.Value)));
        Require(answer.Values.Any(value => value.Value == "Run without asking") && answer.Notes.Any(note => note.Text.Contains("without asking", StringComparison.Ordinal)), "The pane says Freehand runs commands without asking.");
        var serialized = string.Join("\n", answer.Files.SelectMany(file => new[] { file.Label, file.Path, file.Note }).Concat(answer.Items.SelectMany(item => item.Detail.Append(item.Name)))
            .Concat(answer.Values.SelectMany(value => new[] { value.Label, value.Value, value.Note, value.Path })).Concat(answer.Notes.Select(note => note.Text)));
        Require(!serialized.Contains(Email, StringComparison.Ordinal) && !serialized.Contains("bad name", StringComparison.Ordinal) && !string.Join('\n', log).Contains(Email, StringComparison.Ordinal), "No e-mail address or odd line from freehand status reaches the pane or the log.");
        Require(!Directory.Exists(Path.Combine(workspace, ".freehand")) && Directory.EnumerateFileSystemEntries(workspace).Count() == 2, "Nothing is written into the project.");

        static bool Alive(int id)
        {
            try { using var process = Process.GetProcessById(id); return !process.HasExited; }
            catch (ArgumentException) { return false; }
        }
        async Task<bool> Listed() => (await Call(AcpManifest.Id, AcpContract.Agents, new AcpNoParams())).Agents.Any(agent => agent.Id == FreehandLaunch.AgentId);
        Task<AcpAgentList> Remove() => Call(AcpManifest.Id, AcpContract.RemoveAgent, new AcpChooseParams("", "", FreehandLaunch.AgentId));
        var refused = "";
        try { await Remove(); }
        catch (Exception error) { refused = error.Message; }
        Require(refused.Contains(AcpEntryText.RemoveRefusal("Freehand"), StringComparison.Ordinal) && await Listed(), "The agent the plugin set up cannot be removed while the plugin is on: " + refused);
        // A slow Freehand is being asked for its version when the plugin is turned off. That work ends with the plugin: later it would write the agent again.
        var slow = Path.Combine(directory, "slow-freehand");
        var asked = Path.Combine(directory, "slow-freehand.pid");
        File.WriteAllText(slow, $"#!/bin/sh\necho $$ > '{asked}.new' && mv '{asked}.new' '{asked}'\nexec sleep 60\n");
        File.SetUnixFileMode(slow, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await state.ChangeAsync([HostStateChange.PluginSettings(FreehandManifest.Id, Settings(slow, "m2"))]);
        clock.Restart();
        while (!File.Exists(asked))
        {
            Require(clock.Elapsed < TimeSpan.FromSeconds(10), "New settings ask the program for its version:\n" + string.Join('\n', log));
            await Task.Delay(20);
        }
        var askedId = int.Parse(File.ReadAllText(asked), System.Globalization.CultureInfo.InvariantCulture);
        await state.ChangeAsync([HostStateChange.PluginEnabled(FreehandManifest.Id, false)]);
        await runtime.Schedule();
        // Freehand's own limit for this program is 10 seconds, so ending sooner is the plugin's stop.
        clock.Restart();
        while (Alive(askedId))
        {
            Require(clock.Elapsed < TimeSpan.FromSeconds(5), "Turning Freehand off ends the work its settings started.");
            await Task.Delay(20);
        }
        Require((await Call(AcpManifest.Id, AcpContract.Child, new AcpChildParams(workspace, FreehandLaunch.AgentId))).Label.Length == 0, "Turning Freehand off withdraws its profile.");
        Require(await Listed(), "The agent stays in the list when Freehand is turned off.");
        await Remove();
        // Settings that would make a running Freehand plugin write its agent again.
        await state.ChangeAsync([HostStateChange.PluginSettings(FreehandManifest.Id, Settings(fake, "m3"))]);
        await runtime.Schedule();
        Require(!await Listed(), "A removed agent does not come back while Freehand is off.");
        await state.ChangeAsync([HostStateChange.PluginEnabled(FreehandManifest.Id, true)]);
        await runtime.Schedule();
        clock.Restart();
        while ((await runtime.ListAsync()).Single(entry => entry.Id == FreehandManifest.Id).Status != PluginStatus.Active)
        {
            Require(clock.Elapsed < TimeSpan.FromSeconds(10), "The Freehand plugin starts again:\n" + string.Join('\n', log));
            await Task.Delay(20);
        }
        // The app asks for the status when the plugin starts, which writes the agent.
        await Call(FreehandManifest.Id, FreehandContract.Status, new FreehandNoParams());
        clock.Restart();
        while (!await Listed())
        {
            Require(clock.Elapsed < TimeSpan.FromSeconds(10), "Turning Freehand on again sets its agent up again:\n" + string.Join('\n', log));
            await Task.Delay(20);
        }
    }
}