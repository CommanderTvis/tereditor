using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.AirGateway;
using Tereditor.Plugins.AirGateway.Host;
using Tereditor.Plugins.AirGateway.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.ClaudeCode.Host;
using Tereditor.Plugins.Codex;
using Tereditor.Plugins.Codex.Host;
using Tereditor.Plugins.Omp;
using Tereditor.Plugins.Providers;
using Tereditor.Plugins.Providers.Host;
using Tereditor.UI;
using Tereditor.UI.Panels;
using Tereditor.UI.State;

namespace Tereditor.Checks;

// The Air Gateway builtin plugin against a fake `central`, ported from the fork's e2e/fixtures/bin/central: the
// fork's version/status/login/access/proxy surface, with `add`/`remove` for the claude-code and codex agents in
// place of its pi extension. The real CLI is never run, and every path lives under a throwaway HOME.
internal static partial class AirGatewayChecks
{
    [JsonSerializable(typeof(AirSettings))]
    private sealed partial class AirGatewayJson : JsonSerializerContext;

    private const string Sentinel = "E2E_CENTRAL_CHILD_SENTINEL";
    private const string Original = "{\"theme\":\"dark\"}\n";

    // Control tokens live in $HOME/.central-stub/state, so axes compose as in the fork's fixture: the version a probe
    // reports, whether credentials exist and how an action fails are separate facts about a host.
    private const string FakeCentral = """
        #!/bin/sh
        set -u
        stub="$HOME/.central-stub"
        mkdir -p "$stub"
        state=""
        [ -f "$stub/state" ] && state=$(cat "$stub/state")
        has() { case " $state " in *" $1 "*) return 0 ;; *) return 1 ;; esac; }
        drop() { next=""; for t in $state; do [ "$t" != "$1" ] && next="$next $t"; done; state=${next# }; printf '%s\n' "$state" > "$stub/state"; }
        add() { state="$state $1"; printf '%s\n' "$state" > "$stub/state"; }
        printf '%s\n' "$*" >> "$stub/log"
                case "${1:-}" in
        --version)
          if has probe-error; then echo E2E_CENTRAL_CHILD_SENTINEL_probe >&2; exit 7
          elif has malformed; then echo 'synthetic malformed version'
          elif has outdated; then echo 'central 1.3.9 (synthetic)'
          else echo 'central 1.13.0 (commit: synthetic)'; fi ;;
        status)
          if has needs-login; then printf '\033[1mAuth      \033[m \033[31mnot connected\033[m\n'; else printf '\033[1mAuth      \033[m E2E Synthetic Access\n'; fi
          if has proxy-stopped; then printf '\033[1mProxy     \033[m stopped\n'; else printf '\033[1mProxy     \033[m running on port 19516\n'; fi
          echo E2E_CENTRAL_CHILD_SENTINEL_status ;;
        limit)
          has limit-error && exit 18
          if has limit-malformed; then echo '{"tariffQuota":{"available":"lots","maximum":"20.00"}}'
          elif has limit-topup; then printf '{"email":"E2E_CENTRAL_CHILD_SENTINEL_email","tariffQuota":{"current":"3.73","maximum":"20.00","available":"16.27"},"topUpQuota":{"available":"5.50"},"refillNext":1800000000000}\n'
          else printf '{"email":"E2E_CENTRAL_CHILD_SENTINEL_email","licenseName":"E2E_CENTRAL_CHILD_SENTINEL_plan","usedDollars":3.73,"maxDollars":20,"tariffQuota":{"current":"3.73","maximum":"20.00","available":"16.27"},"topUpQuota":{"available":"0"},"refillNext":1800000000000}\n'; fi ;;
        access)
          has access-error && exit 17
          if [ -n "${2:-}" ]; then
            has slow-access && sleep 0.4
            echo "$2" > "$stub/access"; exit 0
          fi
          current=$(cat "$stub/access" 2>/dev/null || echo workspace:org-1:ws-1)
          for id in workspace:org-1:ws-1 license:lic-9; do
            name="Team workspace"; [ "$id" = license:lic-9 ] && name="Personal license"
            if [ "$id" = "$current" ]; then printf '* %s  %s\n' "$id" "$name"; else printf '  %s  %s\n' "$id" "$name"; fi
          done
          printf '  not-a-source  E2E_CENTRAL_CHILD_SENTINEL_access\n' ;;
        proxy)
          case "${2:-}" in
          start) has proxy-start-error && exit 14; drop proxy-stopped ;;
          restart) has proxy-restart-error && exit 15; drop proxy-stopped ;;
          stop) add proxy-stopped ;;
          esac ;;
        login)
          if [ "${2:-}" = export ]; then
            if has needs-login || [ ! -f "$stub/export" ]; then exit 9; fi
            cat "$stub/export"; exit 0
          fi
          has login-error && exit 12; if has slow-login; then sleep 3; fi; drop needs-login ;;
        logout) add needs-login ;;
        add)
          if [ "${2:-}" = pi ]; then mkdir -p "$HOME/.pi/agent/extensions"; has add-error && exit 21; echo "// synthetic" > "$HOME/.pi/agent/extensions/jetbrains-central.ts"; fi ;;
        remove)
          [ "${2:-}" = pi ] && rm -f "$HOME/.pi/agent/extensions/jetbrains-central.ts" ;;
        update) has update-error && exit 13; drop outdated ;;
        run)
          shift
          { echo "run $#"; for a in "$@"; do printf 'arg:%s\n' "$a"; done; echo "env:CENTRAL_STUB_PROBE=${CENTRAL_STUB_PROBE-}"; } >> "$stub/run.log" ;;
        *) exit 8 ;;
        esac
        """;

    private sealed class Fixture : IDisposable
    {
        internal Fixture(string directory)
        {
            Home = Path.Combine(directory, "home");
            var bin = Path.Combine(directory, "bin");
            Directory.CreateDirectory(Home); Directory.CreateDirectory(bin);
            Central = Path.Combine(bin, "central");
            File.WriteAllText(Central, FakeCentral.Replace("\n        ", "\n").TrimStart());
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Central, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.CreateDirectory(Path.GetDirectoryName(ClaudeFile)!);
            File.WriteAllText(ClaudeFile, Original);
            Directory.CreateDirectory(Path.GetDirectoryName(CodexFile)!);
            File.WriteAllText(CodexFile, "model = \"gpt\"\n");
            Directory.CreateDirectory(Path.Combine(Home, "claude-custom")); File.WriteAllText(Path.Combine(Home, "claude-custom", "settings.json"), "{}\n");
            Directory.CreateDirectory(Path.Combine(Home, "codex-custom")); File.WriteAllText(Path.Combine(Home, "codex-custom", "config.toml"), "x = 1\n");
            Environment = new(Home, bin, Path.Combine(Home, "claude-custom"), Path.Combine(Home, "codex-custom"));
        }

        internal string Home { get; }
        internal string Central { get; }
        internal AirEnvironment Environment { get; }
        internal string ClaudeFile => Path.Combine(Home, ".claude", "settings.json");
        internal string CodexFile => Path.Combine(Home, ".codex", "config.toml");
        internal string StubFile(string name) => Path.Combine(Home, ".central-stub", name);
        internal string[] Log => File.Exists(StubFile("log")) ? File.ReadAllLines(StubFile("log")) : [];
        internal void Tokens(string tokens) { Directory.CreateDirectory(Path.GetDirectoryName(StubFile("state"))!); File.WriteAllText(StubFile("state"), tokens + "\n"); }
        public void Dispose() { }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static IReadOnlySet<string> Chosen(params string[] agents) => agents.ToHashSet(StringComparer.Ordinal);

    private static readonly IReadOnlySet<string> Both = Chosen("claude-code", "codex");

    private static AirGatewayRuntime Runtime(Fixture fixture, IReadOnlySet<string> chosen, List<AirStatus>? published = null) =>
        new(fixture.Environment, () => chosen, status => published?.Add(status));

    // Air Governance's settings namespace (enabled, source, agents) moves to the plugin's new id once, and never over an existing one.
    private static void IdMigration(string directory)
    {
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, HostStateStore.FileName);
        File.WriteAllText(file, JsonSerializer.Serialize(new { PluginSettings = new Dictionary<string, object> { ["air-governance"] = new { enabled = true, source = "central", codex = false } } }));
        var migrated = new HostStateStore(directory).Current.PluginSettings;
        Require(!migrated.ContainsKey("air-governance") && migrated[AirGatewayContract.Id] is { } moved && moved.GetProperty("enabled").GetBoolean()
            && moved.GetProperty("source").GetString() == "central" && !moved.GetProperty("codex").GetBoolean(), "The old plugin id's enabled state and settings carry over to Air Gateway.");
        Require(!File.ReadAllText(file).Contains("air-governance", StringComparison.Ordinal), "The old namespace leaves the file in the same save.");
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            PluginSettings = new Dictionary<string, object> { ["air-governance"] = new { enabled = false }, [AirGatewayContract.Id] = new { enabled = true, source = "direct" } }
        }));
        var kept = new HostStateStore(directory).Current.PluginSettings;
        Require(!kept.ContainsKey("air-governance") && kept[AirGatewayContract.Id].GetProperty("source").GetString() == "direct", "An existing Air Gateway namespace wins over the stale one.");
    }

    internal static async Task Run(string root)
    {
        Parsing();
        var directory = Path.Combine(root, "air-gateway");
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
        await Detection(Path.Combine(directory, "detect"));
        Contributions();
        await AutomaticCheck(Path.Combine(directory, "automatic"));
        await Untouched(Path.Combine(directory, "untouched"));
        await Launches(Path.Combine(directory, "launches"));
        await Failures(Path.Combine(directory, "failures"));
        await PiExtension(Path.Combine(directory, "pi-extension"));
        await Access(Path.Combine(directory, "access"));
        await Transport(Path.Combine(directory, "transport"));
        await GovernedAccounts(Path.Combine(directory, "governed"));
        IdMigration(Path.Combine(directory, "id-migration"));
        Directory.Delete(directory, true);
        Console.WriteLine("PASS Air Gateway: detection, source contributions, launch command shapes, untouched agent configuration, failures, access sources, the host seam over plugin RPC and the governed Codex and Claude Code accounts");
    }

    private static void Parsing()
    {
        Require(AirVersion.Parse("central 1.13.0 (commit: abc)")?.Text == "1.13.0" && AirVersion.Parse("synthetic malformed version") is null, "Versions parse like the fork's adapter.");
        Require(AirCentralCli.ParseStatus("\u001b[1mAuth      \u001b[m \u001b[31mnot connected\u001b[m\n\u001b[1mProxy     \u001b[m stopped\n") == ("signed-out", "stopped") &&
            AirCentralCli.ParseStatus("Auth      Someone\nProxy     running on port 1\n") == ("connected", "running") && AirCentralCli.ParseStatus("noise") == ("unknown", "unknown"),
            "Only the Auth and Proxy rows count, and unknown never sets a flag.");
        Require(AirCentralCli.IsSelectionId("license:abc-1") && !AirCentralCli.IsSelectionId("license:a b") && !AirCentralCli.IsSelectionId("--help") && !AirCentralCli.IsSelectionId("workspace:a:b:c"),
            "Only well-formed selection ids reach `central access`.");
    }

    private static async Task Detection(string directory)
    {
        using var fixture = new Fixture(directory);
        using var runtime = Runtime(fixture, Chosen());
        var status = await runtime.StatusAsync(false, default);
        Require(status.Central is { State: "supported", Version: "1.13.0", Auth: "unknown", Proxy: "unknown" } && status.Central.Path == fixture.Central, "Detection reports where central is and its version without asking for sign-in.");
        Require(fixture.Log.SequenceEqual(["--version"]), "Opening the pane runs only `central --version`: " + string.Join("|", fixture.Log));
        fixture.Tokens("needs-login proxy-stopped");
        status = await runtime.StatusAsync(true, default);
        Require(status.Central is { Auth: "signed-out", Proxy: "stopped" }, "An explicit check reads the sign-in and proxy rows.");
        foreach (var (tokens, state) in new[] { ("outdated", "outdated"), ("malformed", "malformed-version"), ("probe-error", "probe-failed") })
        {
            fixture.Tokens(tokens);
            Require((await runtime.StatusAsync(false, default)).Central.State == state, $"{tokens} central is {state}.");
        }
        var empty = new AirEnvironment(fixture.Home, Path.Combine(directory, "nowhere"));
        using var absent = new AirGatewayRuntime(empty, () => Chosen(), _ => { });
        var missing = await absent.StatusAsync(false, default);
        Require(missing.Central is { State: "absent", Path: null } && missing.Central.InstallCommand.StartsWith(OperatingSystem.IsWindows() ? "irm " : "curl ", StringComparison.Ordinal), "A missing CLI offers the install command, never runs it.");
        var local = Path.Combine(fixture.Home, ".local", "bin");
        Directory.CreateDirectory(local);
        File.Copy(fixture.Central, Path.Combine(local, "central"));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(local, "central"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        fixture.Tokens("");
        Require((await absent.StatusAsync(false, default)).Central.Path == Path.Combine(local, "central"), "~/.local/bin is searched after PATH.");
    }

    private static void Contributions()
    {
        var central = Both;
        var none = Chosen();
        Require(AirLaunch.Contribution(none, "claude", "/c") is null && AirLaunch.Contribution(none, "codex", "/c") is null && AirLaunch.Contribution(none, "pi", "/c") is null, "With no agent on Central nothing is contributed.");
        Require(AirLaunch.Contribution(central, "claude", "/opt/c/central") is { ReplacesExecutable: true, Wrapper: ["/opt/c/central", "run", "claude-code", "--"] } &&
            AirLaunch.Contribution(central, "codex", "/opt/c/central") is { ReplacesExecutable: true, Wrapper: ["/opt/c/central", "run", "codex", "--"] }, "Central wraps each agent in `central run <agent> --`.");
        Require(AirLaunch.Contribution(Chosen("claude-code"), "codex", "/c") is null && AirLaunch.Contribution(Chosen("claude-code"), "claude", "/c") is not null &&
            AirLaunch.Contribution(Chosen("codex"), "claude", "/c") is null, "Each agent follows its own Model source.");
        Require(AirLaunch.Contribution(Chosen("pi"), "pi", "/opt/c/central") is { ReplacesExecutable: false, Wrapper.Count: 0, Arguments.Count: 0, BlockedReason: null } && AirLaunch.Contribution(Chosen("pi"), "claude", "/c") is null,
            "Pi is not wrapped in `central run`; without a reading of its extension (the UI half) it adds nothing.");
        Require(AirLaunch.Contribution(Chosen("pi"), "pi", "/c", new("none")) is { BlockedReason: { Length: > 0 }, Wrapper.Count: 0 } && AirLaunch.Contribution(Chosen("pi"), "pi", "/c", new("global")) is { BlockedReason: null, Arguments.Count: 0 }
            && AirLaunch.Contribution(Chosen("pi"), "pi", "/c", new("run", "/h/run.ts")) is { BlockedReason: null, Arguments: ["-e", "/h/run.ts"] },
            "Pi without Central's extension is blocked with a reason; with the global file it adds nothing (Pi loads it); with only the per-run file it adds -e for it.");
        Require(AirLaunch.Contribution(central, "gemini", "/c") is null && AirLaunch.Contribution(central, "codex", null)!.Wrapper[0] == "central", "Unknown launchers are untouched and a missing path fails closed with the bare name.");
        Require(AirLaunch.Shape(central, "claude", "/c") == "/c run claude-code -- <claude arguments>" && AirLaunch.Shape(none, "claude", "/c") is null, "The pane shows the exact command shape.");
        Require(AirLaunch.Contribution(central, "omp", "/c") is null && AirLaunch.Shape(central, "omp", "/c") is null, "omp is not governed through Central.");
        Require(AirLaunch.Chosen([new("omp", ProviderCatalog.JetBrainsAi), new("codex", ProviderCatalog.JetBrainsAi), new("claude-code", "openrouter")]).SetEquals(["codex"]), "Only the agents Central wires, and only on this source, count as chosen.");
        var routing = (AgentRouting?)null;
        Require(AirLaunch.Provider is { NeedsKey: false, Group: ProviderGroup.JetBrainsAi, Apis.Count: 0 } && AirLaunch.Provider.WiredAgents.SequenceEqual(["claude-code", "codex", "pi"]) &&
            ProviderMatching.Works("pi", routing, AirLaunch.Provider) && !ProviderMatching.Works("omp", ClaudeCodeManifest.Manifest.AgentRouting, AirLaunch.Provider) && !ProviderMatching.Works("omp", OmpManifest.Manifest.AgentRouting, AirLaunch.Provider),
            "The provider is wired to Claude Code, Codex and Pi only; omp and the other agents are not offered it.");
    }

    private static string[] Snapshot(Fixture fixture) => [.. Directory.EnumerateFiles(fixture.Home, "*", SearchOption.AllDirectories)
        .Where(file => !file.Contains(".central-stub", StringComparison.Ordinal)).Order(StringComparer.Ordinal)
        .Select(file => file + "|" + Convert.ToHexString(File.ReadAllBytes(file)) + "|" + File.GetLastWriteTimeUtc(file).Ticks)];

    // The automatic check is StatusAsync(probe): only --version and status run, no secret reaches the status.
    private static async Task AutomaticCheck(string directory)
    {
        using var fixture = new Fixture(directory);
        fixture.Tokens("needs-login");
        using var runtime = Runtime(fixture, Both);
        var first = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => runtime.StatusAsync(true, default)));
        Require(first.All(status => status.Central.Auth == "signed-out"), "The automatic check reports signed out.");
        fixture.Tokens("");
        var flipped = await runtime.StatusAsync(true, default);
        Require(flipped.Central.Auth == "connected", "After the fixture signs in, the next check reports signed in.");
        Require(fixture.Log.All(line => line is "--version" or "status" or "limit --json") && !JsonSerializer.Serialize(first.Concat([flipped])).Contains(Sentinel, StringComparison.Ordinal),
            "The automatic check runs only --version, status and limit (never login, export or access) and leaks nothing: " + string.Join("|", fixture.Log));
        Require(flipped.Credits is { Remaining: 16.27, Total: 20, TopUp: 0, RefillNext: 1800000000000 }, "An agent on Central with Central signed in shows the remaining credits.");
        Require(AirSettingsView.CreditsLine(flipped).StartsWith("16.27 of 20.00 credits remaining, refills 2027-", StringComparison.Ordinal) && !AirSettingsView.CreditsLine(flipped).Contains("top-up", StringComparison.Ordinal),
            "The credits line reads: " + AirSettingsView.CreditsLine(flipped));
        fixture.Tokens("limit-topup");
        var topUp = await runtime.StatusAsync(true, default);
        Require(topUp.Credits is { TopUp: 5.5 } && AirSettingsView.CreditsLine(topUp).Contains("plus 5.50 top-up", StringComparison.Ordinal), "A nonzero top-up is shown.");
        foreach (var tokens in new[] { "limit-error", "limit-malformed" })
        {
            fixture.Tokens(tokens);
            Require((await runtime.StatusAsync(true, default)).Credits is null, $"{tokens} shows no credits.");
        }
        fixture.Tokens("limit-topup needs-login");
        Require((await runtime.StatusAsync(true, default)).Credits is null, "Signed out shows no credits.");
        fixture.Tokens("");
        using (var direct = Runtime(fixture, Chosen()))
            Require((await direct.StatusAsync(true, default)).Credits is null, "With no agent on Central its limit is never read.");
        Require(AirCentralCli.ParseLimit("{\"usedDollars\":3.73,\"maxDollars\":20}") is { Remaining: > 16.26 and < 16.28, Total: 20 } &&
            AirCentralCli.ParseLimit("null") is null && AirCentralCli.ParseLimit("not json") is null && AirCentralCli.ParseLimit("{\"tariffQuota\":{\"available\":\"-1\",\"maximum\":\"20\"}}") is null &&
            AirCentralCli.ParseLimit("{\"tariffQuota\":{\"available\":\"30\",\"maximum\":\"20\"}}") is null && AirCentralCli.ParseLimit("{\"tariffQuota\":{\"available\":\"Infinity\",\"maximum\":\"20\"}}") is null,
            "Limit parsing is defensive.");
    }

    private static async Task Untouched(string directory)
    {
        using var fixture = new Fixture(directory);
        var before = Snapshot(fixture);
        var dirs = Directory.EnumerateDirectories(fixture.Home, "*", SearchOption.AllDirectories).Where(path => !path.Contains(".central-stub", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        foreach (var chosen in new[] { Both, Chosen(), Both })
        {
            using var runtime = Runtime(fixture, chosen);
            await runtime.StatusAsync(true, default);
            await runtime.SignInAsync(); await runtime.SignOutAsync(); await runtime.StartProxyAsync(); await runtime.SwitchAccessAsync("license:lic-9");
            Require(AirLaunch.Contribution(chosen, "claude", fixture.Central) is null == (chosen.Count == 0), "Changing a Model source only changes contributions.");
        }
        Require(Snapshot(fixture).SequenceEqual(before) && Directory.EnumerateDirectories(fixture.Home, "*", SearchOption.AllDirectories).Where(path => !path.Contains(".central-stub", StringComparison.Ordinal)).Order(StringComparer.Ordinal).SequenceEqual(dirs),
            "With a fake HOME, ~/.claude, ~/.codex, CLAUDE_CONFIG_DIR and CODEX_HOME (and everything else under HOME) are byte- and time-identical after every action and source switch.");
        Require(fixture.Log.All(line => !line.StartsWith("add", StringComparison.Ordinal) && !line.StartsWith("remove", StringComparison.Ordinal)), "Central's add and remove are never called: " + string.Join("|", fixture.Log));
    }

    // The launch lines the agents build, run by a real shell against the fake central, whose `run` records its argv.
    private static async Task Launches(string directory)
    {
        using var fixture = new Fixture(directory);
        var central = Both;
        var claudeShape = Tereditor.Plugins.ClaudeCode.UI.ClaudeLaunch.SessionCommand("claude", "'it'\\''s \"q\" $(touch injected)'", disableAgentView: false, appendSystemPrompt: false,
            contributions: [AirLaunch.Contribution(central, "claude", fixture.Central)!]);
        var codexShape = Tereditor.Plugins.Codex.CodexLaunch.Line("codex", new(false, false) { InitialPrompt = "it's \"q\" $(touch injected)", Contributions = [AirLaunch.Contribution(central, "codex", fixture.Central)!] });
        Require(claudeShape.StartsWith("TEREDITOR_UI_LAUNCH=claude " + fixture.Central + " run claude-code -- ", StringComparison.Ordinal), "Claude's line keeps tereditor's marker outermost: " + claudeShape);
        Require(codexShape == fixture.Central + " run codex -- 'it'\\''s \"q\" $(touch injected)'", "Codex's line: " + codexShape);
        var direct = Tereditor.Plugins.ClaudeCode.UI.ClaudeLaunch.SessionCommand("claude", "x", false, false, contributions: []);
        Require(direct == "TEREDITOR_UI_LAUNCH=claude claude --plugin-dir \"$" + Tereditor.Plugins.ClaudeCode.ClaudeCodeContract.PluginDirectoryVariable + "\" --add-dir \"$" + Tereditor.Plugins.ClaudeCode.ClaudeCodeContract.ScratchVariable + "\" --disallowedTools=EnterWorktree x", "Direct leaves Claude's line as before: " + direct);
        foreach (var line in new[] { claudeShape, codexShape })
        {
            var start = new System.Diagnostics.ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = directory };
            start.ArgumentList.Add("-c"); start.ArgumentList.Add(line);
            start.Environment["HOME"] = fixture.Home;
            start.Environment[Tereditor.Plugins.ClaudeCode.ClaudeCodeContract.PluginDirectoryVariable] = "/plug in";
            using var process = System.Diagnostics.Process.Start(start)!;
            await process.WaitForExitAsync();
            Require(process.ExitCode == 0, "The shell runs the governed line: " + await process.StandardError.ReadToEndAsync());
        }
        var run = File.ReadAllText(fixture.StubFile("run.log"));
        Require(run.Contains("arg:claude-code\n", StringComparison.Ordinal) && run.Contains("arg:--\n", StringComparison.Ordinal) && run.Contains("arg:codex\n", StringComparison.Ordinal) &&
            run.Split('\n').Count(line => line == "arg:it's \"q\" $(touch injected)") == 2 && run.Contains("arg:/plug in\n", StringComparison.Ordinal),
            "The prompt and a path with a space reach central run as single, literal arguments: " + run);
        Require(!File.Exists(Path.Combine(directory, "injected")), "Quoting stopped a command substitution in the prompt.");

        // Resume and flags keep their shape under the wrapper.
        Require(Tereditor.Plugins.Codex.Host.CodexResume.Command("codex --model x", "abc", false, false, null, contributions: [AirLaunch.Contribution(central, "codex", "/c")!]) is { } revived && revived.StartsWith("/c run codex -- --model x resume ", StringComparison.Ordinal),
            "A revived Codex terminal is governed too.");
    }

    // Pi is not wrapped in `central run`: it runs as itself with Central's extension, installed by `central add pi` and removed by `central remove pi`.
    private static async Task PiExtension(string directory)
    {
        using var fixture = new Fixture(directory);
        var published = new List<AirStatus>();
        using var runtime = Runtime(fixture, Chosen("pi"), published);
        var global = Path.Combine(fixture.Home, ".pi", "agent", "extensions", "jetbrains-central.ts");
        Require(runtime.PiConnection().State == "none" && runtime.Contribution("pi") is { BlockedReason: { Length: > 0 }, Wrapper.Count: 0 } && (await runtime.StatusAsync(false, default)).Pi == "not-connected",
            "Before `central add pi` Pi is not connected: its launch is blocked with a reason and the status says so.");
        Require(fixture.Log.Count(line => line.StartsWith("run", StringComparison.Ordinal)) == 0, "Reading the state runs nothing: no hidden `central run` side effect.");
        var connect = await runtime.ConnectPiAsync();
        Require(connect.Ok && fixture.Log.Contains("add pi") && File.Exists(global) && runtime.PiConnection().State == "global" && connect.Status.Pi == "connected", "Connect runs `central add pi`, which writes the global extension.");
        Require(runtime.Contribution("pi") is { BlockedReason: null, Arguments.Count: 0, Wrapper.Count: 0, ReplacesExecutable: false }, "With the global extension Pi adds no -e, so it is not registered twice.");
        var run = Path.Combine(fixture.Home, ".jetbrains-central", "pi", "jetbrains-central.run.ts");
        Directory.CreateDirectory(Path.GetDirectoryName(run)!); File.WriteAllText(run, "// synthetic");
        Require(runtime.Contribution("pi") is { Arguments.Count: 0 }, "The global extension wins over the per-run file.");
        var disconnect = await runtime.DisconnectPiAsync();
        Require(disconnect.Ok && fixture.Log.Contains("remove pi") && !File.Exists(global), "Disconnect runs `central remove pi`.");
        Require(runtime.PiConnection() == new AirPiConnection("run", run) && runtime.Contribution("pi") is { Arguments: ["-e", var passed] } && passed == run, "With only the per-run file Pi gets -e for it.");
        File.Delete(run);
        fixture.Tokens("add-error");
        var failed = await runtime.ConnectPiAsync();
        Require(!failed.Ok && failed.Message.Contains("failed", StringComparison.Ordinal) && runtime.PiConnection().State == "none", "A failed `central add pi` is reported and leaves Pi not connected.");
        Require(!JsonSerializer.Serialize(published).Contains(".jetbrains-central", StringComparison.Ordinal) && !JsonSerializer.Serialize(published).Contains("127.0.0.1", StringComparison.Ordinal), "The status never carries the extension path or the proxy address.");
    }

    private static async Task Failures(string directory)
    {
        using var fixture = new Fixture(directory);
        using var runtime = Runtime(fixture, Both);
        fixture.Tokens("outdated update-error");
        Require(!(await runtime.UpdateAsync()).Ok, "A failed update reports failure.");
        fixture.Tokens("outdated");
        Require((await runtime.UpdateAsync()).Ok && (await runtime.StatusAsync(false, default)).Central.State == "supported", "Update brings Central to a supported version on explicit request.");
        fixture.Tokens("needs-login");
        Require((await runtime.SignInAsync()).Ok && (await runtime.StatusAsync(true, default)).Central.Auth == "connected", "Sign-in runs only on request and clears the signed-out state.");
        Require((await runtime.SignOutAsync()).Ok && (await runtime.StatusAsync(true, default)).Central.Auth == "signed-out", "Sign-out is explicit and reflected.");
        fixture.Tokens("login-error");
        var failed = await runtime.SignInAsync();
        Require(!failed.Ok && !failed.Message.Contains(Sentinel, StringComparison.Ordinal), "A sign-in that fails fast is reported without Central's output.");
        fixture.Tokens("slow-login");
        var slow = await runtime.SignInAsync();
        Require(slow.Ok && slow.Message.Contains("browser", StringComparison.Ordinal), "A sign-in still waiting on the browser returns without blocking.");
        fixture.Tokens("proxy-stopped");
        Require((await runtime.StartProxyAsync()).Ok && (await runtime.StatusAsync(true, default)).Central.Proxy == "running", "The proxy starts on request.");
        fixture.Tokens("needs-login proxy-stopped");
        var status = await runtime.StatusAsync(true, default);
        Require(status.Agents.Count(agent => agent.Chosen) == 2 && status.Agents.Where(agent => agent.Chosen).All(agent => agent.Launch is not null) && status.Agents.Single(agent => agent.Id == "pi").Launch is null && !JsonSerializer.Serialize(status).Contains(Sentinel, StringComparison.Ordinal), "Status shows the launch shapes and no Central output.");
    }

    private const string RefreshSecret = "SECRET-REFRESH-TOKEN-1f9";
    private const string AccessSecret = "SECRET-ACCESS-TOKEN-7c2";

    private static string Envelope(string environment = "prod", string? refresh = RefreshSecret, string? current = "ws") =>
        "central-" + System.Buffers.Text.Base64Url.EncodeToString(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["version"] = 1,
            ["environment"] = environment,
            ["refresh_token"] = refresh,
            ["ai_access"] = current == "ws" ? new { type = "workspace", org_id = "org-1", workspace_id = "ws-1" } : new { type = "license", license_id = "lic-9" }
        })));

    private const string Options = """
        {"aiAccessOptions":[
          {"type":"workspace","orgId":"org-1","workspaceId":"ws-1","workspaceName":"Team\u0007 workspace","aiAccessEnabled":true},
          {"type":"license","licenseId":"lic-9","licenseName":"Personal license","aiAccessEnabled":true},
          {"type":"license","licenseId":"lic-off","licenseName":"Disabled","aiAccessEnabled":false}]}
        """;

    /// <summary>A loopback HTTP endpoint standing in for the OAuth server and Cloud; the production table is never contacted.</summary>
    private sealed class FakeEndpoint : IDisposable
    {
        private readonly System.Net.HttpListener listener = new();
        internal List<string> Requests { get; } = [];
        internal string? TokenBody, Authorization;
        internal Func<(int Status, string Body, string? Location)> Token = () => (200, $"{{\"access_token\":\"{AccessSecret}\",\"refresh_token\":\"{RefreshSecret}\"}}", null);
        internal Func<(int Status, string Body, string? Location)> Access = () => (200, Options, null);

        internal FakeEndpoint()
        {
            var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); probe.Start();
            var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
            Prefix = $"http://127.0.0.1:{port}/";
            listener.Prefixes.Add(Prefix); listener.Start();
            _ = Task.Run(async () =>
            {
                while (listener.IsListening)
                {
                    System.Net.HttpListenerContext context;
                    try { context = await listener.GetContextAsync(); } catch (Exception) { return; }
                    var token = context.Request.Url!.AbsolutePath == "/token";
                    Requests.Add(context.Request.HttpMethod + " " + context.Request.Url.AbsolutePath);
                    if (token) { using var reader = new StreamReader(context.Request.InputStream); TokenBody = await reader.ReadToEndAsync(); }
                    else Authorization = context.Request.Headers["Authorization"];
                    var (status, body, location) = token ? Token() : Access();
                    context.Response.StatusCode = status;
                    if (location is not null) context.Response.Headers["Location"] = location;
                    var bytes = Encoding.UTF8.GetBytes(body);
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                }
            });
        }

        internal string Prefix { get; }
        internal AirAccessEndpoints Endpoints => new(new(Prefix + "token"), new(Prefix + "options"));
        public void Dispose() => listener.Close();
    }

    private static async Task Access(string directory)
    {
        var table = AirAccessEndpoints.For("prod")!;
        var staging = AirAccessEndpoints.For("staging")!;
        Require(AirAccessEndpoints.For("dev") is null && AirAccessEndpoints.For("") is null && new[] { table, staging }.All(known => known.Token.Scheme == "https" && known.Options.Scheme == "https") &&
            table.Token.Host == "oauth.account.jetbrains.com" && table.Options.Host == "api.jetbrains.cloud" && staging.Options.Host == "api.stgn.jetbrains.cloud",
            "Production endpoints are a fixed HTTPS table keyed by the environment name, nothing the envelope can name.");

        using var fixture = new Fixture(directory);
        using var endpoint = new FakeEndpoint();
        var environment = fixture.Environment with { TestEndpoints = endpoint.Endpoints };
        var surfaced = new List<string>();
        var published = new List<AirStatus>();
        using var runtime = new AirGatewayRuntime(environment, () => Chosen(), status => published.Add(status));
        void Export(string text) { Directory.CreateDirectory(Path.GetDirectoryName(fixture.StubFile("export"))!); File.WriteAllText(fixture.StubFile("export"), text + "\n"); }
        async Task<AirAccessList> List() { var list = await runtime.AccessSourcesAsync(default); surfaced.Add(JsonSerializer.Serialize(list)); return list; }

        // Success: enabled sources only, the current one from the exported selection, names sanitized.
        Export(Envelope());
        var before = fixture.Log.Length;
        var sources = await List();
        Require(sources.Detail is null && sources.Sources.Count == 2 && sources.Sources[0] is { Id: "workspace:org-1:ws-1", Name: "Team workspace", Current: true } && sources.Sources[1] is { Id: "license:lic-9", Current: false },
            "Listing reads the AI access options endpoint: " + JsonSerializer.Serialize(sources));
        Require(fixture.Log.Skip(before).All(line => line is "--version" or "login export") && fixture.Log.Contains("login export"), "Listing runs `login export`, not `central access`.");
        Require(endpoint.TokenBody == $"grant_type=refresh_token&client_id=central-cli&refresh_token={RefreshSecret}" && endpoint.Authorization == "Bearer " + AccessSecret && endpoint.Requests.SequenceEqual(["POST /token", "GET /options"]),
            "The refresh token is exchanged once and the access token is sent only to the options endpoint.");
        Export(Envelope(current: "license"));
        Require((await List()).Sources.Single(source => source.Current).Id == "license:lic-9", "The current marker follows the exported selection.");

        // Genuine empty list keeps the old message.
        endpoint.Access = () => (200, "{\"aiAccessOptions\":[]}", null);
        var empty = await List();
        Require(empty.Sources.Count == 0 && empty.Detail == "Central listed no selectable AI access sources.", "Only a genuinely empty list says there are no selectable sources.");
        endpoint.Access = () => (200, Options, null);

        async Task Refused(string name, string expected, int requests)
        {
            endpoint.Requests.Clear();
            var list = await List();
            Require(list.Sources.Count == 0 && list.Detail is not null && list.Detail.Contains(expected, StringComparison.Ordinal) && !list.Detail.Contains("no selectable", StringComparison.Ordinal) && endpoint.Requests.Count == requests,
                $"{name}: expected '{expected}' after {requests} requests, got '{list.Detail}' after {endpoint.Requests.Count}.");
        }

        fixture.Tokens("needs-login");
        await Refused("Signed out", "no signed-in session", 0);
        fixture.Tokens("");
        File.Delete(fixture.StubFile("export"));
        await Refused("Export fails", "no signed-in session", 0);
        Export("not an envelope"); await Refused("Garbage export", "not in the expected format", 0);
        Export("central-" + System.Buffers.Text.Base64Url.EncodeToString("[]"u8)); await Refused("Wrong shape", "not in the expected format", 0);
        Export(Envelope(refresh: null)); await Refused("No refresh token", "not in the expected format", 0);
        Export(Envelope(environment: "dev")); await Refused("Unknown environment", "unknown environment", 0);
        Export(Envelope());
        endpoint.Token = () => (302, "", "http://127.0.0.1:1/elsewhere"); await Refused("Token redirect", "redirected", 1);
        endpoint.Token = () => (200, $"{{\"access_token\":\"{AccessSecret}\"}}", null);
        endpoint.Access = () => (302, "", "http://127.0.0.1:1/elsewhere"); await Refused("Options redirect", "redirected", 2);
        endpoint.Access = () => (200, "{\"aiAccessOptions\":{}}", null); await Refused("Malformed options", "unexpected list", 2);
        endpoint.Access = () => (200, "{\"aiAccessOptions\":[{\"type\":\"license\",\"licenseId\":\"a b\",\"licenseName\":\"x\",\"aiAccessEnabled\":true}]}", null); await Refused("Bad id", "unexpected list", 2);
        endpoint.Access = () => (200, "not json", null); await Refused("Not JSON", "unexpected list", 2);
        endpoint.Access = () => (500, "boom " + RefreshSecret, null); await Refused("Endpoint error", "HTTP 500", 2);
        endpoint.Access = () => (200, new string(' ', AirAccessLister.MaxResponse + 10) + Options, null); await Refused("Oversized", "too large", 2);
        endpoint.Access = () => (200, Options, null);
        endpoint.Token = () => (401, "{}", null); await Refused("Rejected session", "rejected", 1);
        endpoint.Token = () => (200, "{\"refresh_token\":\"x\"}", null); await Refused("No access token", "unexpected token", 1);
        endpoint.Token = () => (200, $"{{\"access_token\":\"{AccessSecret}\",\"refresh_token\":\"ROTATED-{RefreshSecret}\"}}", null); await Refused("Rotation", "rotated", 1);
        Require(endpoint.Requests.All(request => request != "GET /options"), "A rotated refresh token stops before the options request.");

        // Nothing surfaced carries a secret.
        var everything = string.Concat(surfaced) + JsonSerializer.Serialize(published) + string.Join("\n", fixture.Log);
        Require(!everything.Contains("SECRET-", StringComparison.Ordinal) && !everything.Contains("ROTATED-", StringComparison.Ordinal) && !Snapshot(fixture).Any(line => line.Contains(Convert.ToHexString(Encoding.UTF8.GetBytes(RefreshSecret)), StringComparison.Ordinal)),
            "No token appears in any listing, status or logged argument.");

        // Switching: central access <id>, then the proxy restart, reported separately.
        var switched = await runtime.SwitchAccessAsync("license:lic-9");
        Require(switched.Ok && File.ReadAllText(fixture.StubFile("access")).Trim() == "license:lic-9" && fixture.Log.Contains("proxy restart"), "Switching selects the source and restarts the proxy.");
        fixture.Tokens("proxy-restart-error");
        var warned = await runtime.SwitchAccessAsync("workspace:org-1:ws-1");
        Require(warned.Ok && warned.Message.Contains("could not be restarted", StringComparison.Ordinal), "A proxy that will not restart is a warning, as in the fork.");
        Require(!(await runtime.SwitchAccessAsync("--accept-tos")).Ok && fixture.Log.All(line => !line.Contains("--accept-tos", StringComparison.Ordinal)), "Anything that is not a selection id never reaches Central.");
        fixture.Tokens("access-error");
        Require(!(await runtime.SwitchAccessAsync("license:lic-9")).Ok, "A failing switch returns failure.");

        // Serialisation: distinct sources queue in order, a repeat of the latest queued source shares its switch, A, B, A ends on A.
        fixture.Tokens("slow-access");
        File.Delete(fixture.StubFile("log"));
        var first = runtime.SwitchAccessAsync("license:lic-9");
        var second = runtime.SwitchAccessAsync("workspace:org-1:ws-1");
        var third = runtime.SwitchAccessAsync("license:lic-9");
        var shared = runtime.SwitchAccessAsync("license:lic-9");
        await Task.WhenAll(first, second, third, shared);
        Require(ReferenceEquals(third, shared) && !ReferenceEquals(first, third), "Only a request for the latest queued source is shared.");
        Require(fixture.Log.Where(line => line.StartsWith("access ", StringComparison.Ordinal)).SequenceEqual(["access license:lic-9", "access workspace:org-1:ws-1", "access license:lic-9"]) &&
            File.ReadAllText(fixture.StubFile("access")).Trim() == "license:lic-9", "Switches run one at a time and A, B, A is preserved: " + string.Join("|", fixture.Log));
    }

    // The Codex and Claude Code Account methods under a governing Air Gateway, over the real plugin runtime: the
    // Central account replaces the vendor one, the vendor CLI is never started, and unavailable Centrals say why.
    private static async Task GovernedAccounts(string directory)
    {
        using var fixture = new Fixture(directory);
        var variables = new Dictionary<string, string>
        {
            ["TEREDITOR_STATE_DIR"] = Path.Combine(directory, "state"),
            ["CODEX_HOME"] = Path.Combine(directory, "codex-home"),
            ["CLAUDE_CONFIG_DIR"] = Path.Combine(directory, "claude-home")
        };
        var saved = variables.Keys.ToDictionary(name => name, name => Environment.GetEnvironmentVariable(name));
        foreach (var (name, value) in variables) { Directory.CreateDirectory(value); Environment.SetEnvironmentVariable(name, value); }
        try
        {
            var vendorLog = Path.Combine(directory, "vendor.log");
            var vendor = Path.Combine(directory, "vendor-cli");
            File.WriteAllText(vendor, "#!/bin/sh\necho \"$*\" >> \"" + vendorLog + "\"\nexit 1\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(vendor, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var state = new HostStateStore(Path.Combine(directory, "state"));
            await using var runtime = new PluginRuntime(new()
            {
                StateDirectory = Path.Combine(directory, "state"),
                State = state,
                PublicBaseUrl = () => "http://127.0.0.1:1",
                Builtins = [(ProvidersManifest.Manifest, new ProvidersHost()), (AirGatewayContract.Manifest, new AirGatewayHost { Environment = fixture.Environment }), (CodexManifest.Manifest, new CodexHost()), (ClaudeCodeManifest.Manifest, new ClaudeCodeHost())],
                Worktrees = (_, _) => Task.FromResult<IReadOnlyList<WorktreeInfo>>([])
            });
            await runtime.Start();
            // An agent is governed by Central only through its own Model source (Model providers), which the Air Gateway host follows.
            async Task Choose(params string[] agents)
            {
                await state.ChangeAsync([HostStateChange.PluginSettings("air-gateway", JsonSerializer.Serialize(new { enabled = true })),
                    HostStateChange.PluginSettings("codex", JsonSerializer.Serialize(new { enabled = true, command = vendor })),
                    HostStateChange.PluginSettings("claude-code", JsonSerializer.Serialize(new { enabled = true, command = vendor }))]);
                await runtime.Schedule();
                foreach (var agent in new[] { "claude-code", "codex" })
                    await runtime.CallAsync(new(ProvidersManifest.Id, "setModelSource", new SetModelSourceParams(agent, agents.Contains(agent) ? ProviderCatalog.JetBrainsAi : null), "fixture"));
                for (var attempt = 0; attempt < 200; attempt++)
                {
                    var seen = PluginJson.Convert<AirStatus>(await runtime.CallAsync(new("air-gateway", "status", new AirStatusParams(), "fixture")));
                    if (seen.Agents.Where(agent => agent.Chosen).Select(agent => agent.Id).ToHashSet().SetEquals(agents)) return;
                    await Task.Delay(25);
                }
                throw new InvalidOperationException("The Air Gateway host did not follow the Model sources.");
            }
            async Task<(CodexAccount? Codex, ClaudeAccount? Claude)> Read()
            {
                CodexAccount? codex = null; ClaudeAccount? claude = null;
                try { codex = PluginJson.Convert<CodexAccount>(await runtime.CallAsync(new("codex", "account", new CodexNoParams(), "fixture"))); } catch (Exception) { }
                claude = PluginJson.Convert<ClaudeAccount>(await runtime.CallAsync(new("claude-code", "account", new AccountParams(), "fixture")));
                return (codex, claude);
            }

            // Direct: the vendors' own readers run (the fake CLI records that it was started).
            await Choose();
            await runtime.Schedule();
            var direct = await Read();
            Require(File.Exists(vendorLog) && direct.Claude is { Governed: null } && direct.Codex?.Governed is null, "Without Central the panels read the vendor accounts.");
            await Task.Delay(500); // the fake vendor's late child processes append after the call returns
            File.Delete(vendorLog);

            // Central: both panels show the Central account and no vendor process starts.
            await Choose("claude-code", "codex");
            await runtime.Schedule();
            var governed = await Read();
            foreach (var account in new[] { governed.Codex?.Governed, governed.Claude?.Governed })
                Require(account is { Source: "Central", Identity: "E2E_CENTRAL_CHILD_SENTINEL_email", Plan: "E2E_CENTRAL_CHILD_SENTINEL_plan", Remaining: 16.27, Total: 20, RefillNext: 1800000000000, Problem: null }, "A governed panel carries Central's identity and credits: " + account);
            Require(governed.Codex is { LoggedIn: false, Usage.Count: 0 } && !File.Exists(vendorLog), "The vendor accounts are not read while Central governs: " + (File.Exists(vendorLog) ? File.ReadAllText(vendorLog) : ""));
            var codexSeen = governed.Codex!.Governed!;
            Require(Tereditor.Plugins.Agent.UI.Account.CreditsLine(codexSeen.Remaining!.Value, codexSeen.Total!.Value, codexSeen.TopUp, codexSeen.RefillNext) ==
                AirSettingsView.CreditsLine(new(new("supported", "connected", "running", ""), [], Credits: new(16.27, 20, 0, 1800000000000))), "The credits line matches the Air settings wording.");

            // One agent on its own provider: only the other is governed (read at its contribution, not by starting Codex).
            using (var codexOff = Runtime(fixture, Chosen("claude-code")))
                Require(codexOff.Contribution("codex") is null && codexOff.Contribution("claude")?.Account is { Name: "Central" }, "Each agent is governed only when its own Model source is Central.");

            // Unavailable Central: an actionable message in place of the numbers, still no vendor read.
            await Choose("claude-code", "codex");
            foreach (var (tokens, expected) in new[] { ("needs-login", "Not signed in to Central"), ("limit-error", "Could not read the remaining credits"), ("outdated", "Central is outdated"), ("malformed", "cannot be used") })
            {
                fixture.Tokens(tokens);
                var problem = (await Read()).Claude!.Governed!;
                Require(problem is { Source: "Central", Remaining: null, Identity: null } && problem.Problem!.Contains(expected, StringComparison.Ordinal), $"{tokens}: {problem.Problem}");
            }
            fixture.Tokens("");
            Require(!File.Exists(vendorLog), "Failures under Central never fall back to the vendor account: " + (File.Exists(vendorLog) ? File.ReadAllText(vendorLog) : ""));
            var absent = new AirGatewayRuntime(new AirEnvironment(fixture.Home, Path.Combine(directory, "nowhere")), () => Both, _ => { });
            Require((await absent.AccountAsync(default)).Problem!.Contains("not installed", StringComparison.Ordinal), "A missing Central is reported.");
            absent.Dispose();
            using var directRuntime = Runtime(fixture, Chosen());
            Require(directRuntime.Contribution("codex") is null, "An agent on its own provider contributes no account.");
        }
        finally { foreach (var (name, value) in saved) Environment.SetEnvironmentVariable(name, value); }
    }

    private sealed class Recorder(Action<IPluginHostContext> activated) : PluginHostModule
    {
        public override PluginContract Contract { get; } = PluginContract.Create<AirSettings>("agents", 1, [], [], AirGatewayJson.Default);
        public override ValueTask<Tereditor.Plugins.Api.Host.PluginDisposer?> ActivateAsync(IPluginHostContext context) { activated(context); return ValueTask.FromResult<Tereditor.Plugins.Api.Host.PluginDisposer?>(null); }
    }

    private static async Task Transport(string directory)
    {
        using var fixture = new Fixture(directory);
        var state = new HostStateStore(Path.Combine(directory, "state"));
        IPluginHostContext? agents = null;
        await using var runtime = new PluginRuntime(new()
        {
            StateDirectory = Path.Combine(directory, "state"),
            State = state,
            Builtins = [(ProvidersManifest.Manifest, new ProvidersHost()), (AirGatewayContract.Manifest with { EnabledByDefault = true }, new AirGatewayHost { Environment = fixture.Environment }),
                (new PluginManifest("agents", "Agents", "puzzle-2-line", "1", PluginApi.Generation, 1) { EnabledByDefault = true }, new Recorder(context => agents = context))]
        });
        await runtime.Start();
        Require((await runtime.ListAsync()).Single(entry => entry.Id == "air-gateway") is { Status: PluginStatus.Active, Origin: PluginOrigin.Builtin }, "Air Gateway is a builtin.");
        Require(!AirGatewayContract.Manifest.EnabledByDefault, "It ships disabled: governing agents is the user's choice.");
        async Task<T> Call<T>(string method, object parameters) => PluginJson.Convert<T>(await runtime.CallAsync(new("air-gateway", method, parameters, "fixture")));
        var status = await Call<AirStatus>("status", new AirStatusParams());
        Require(status.Central.State == "supported" && status.Agents.All(agent => !agent.Chosen && agent.Launch is null), "Status answers over plugin RPC, on the agents' own providers by default.");
        Require(agents!.AgentLaunchContributions("codex").Count == 0, "Without a Central choice nothing is contributed on the host.");
        async Task<ModelProvidersReport> Providers(string method, object parameters) => PluginJson.Convert<ModelProvidersReport>(await runtime.CallAsync(new(ProvidersManifest.Id, method, parameters, "fixture")));
        Require((await Providers("models", new ModelProvidersParams())).Providers.Single(row => row.Provider.Id == ProviderCatalog.JetBrainsAi) is { Ready: true, Provider.WiredAgents: ["claude-code", "codex", "pi"], Provider.Contributor: "air-gateway" },
            "Air Gateway puts JetBrains (Air Gateway) in the Model providers list, ready, wired to Claude Code, Codex and Pi.");
        async Task Until(Func<ModelProvidersReport, Task<bool>> done, string what)
        {
            for (var attempt = 0; attempt < 200; attempt++)
            {
                if (await done(await Providers("models", new ModelProvidersParams()))) return;
                await Task.Delay(25);
            }
            throw new InvalidOperationException(what);
        }
        async Task<AirStatus> Status() => await Call<AirStatus>("status", new AirStatusParams());
        async Task Settled(params string[] chosen)
        {
            for (var attempt = 0; attempt < 200; attempt++)
            {
                status = await Status();
                if (status.Agents.Where(agent => agent.Chosen).Select(agent => agent.Id).ToHashSet().SetEquals(chosen)) return;
                await Task.Delay(25);
            }
            throw new InvalidOperationException("The Air Gateway host did not follow the Model sources.");
        }
        await Providers("setModelSource", new SetModelSourceParams("claude-code", ProviderCatalog.JetBrainsAi));
        await Providers("setModelSource", new SetModelSourceParams("pi", ProviderCatalog.JetBrainsAi));
        await Settled("claude-code", "pi");
        Require(status.Agents.Single(agent => agent.Id == "claude-code").Launch == fixture.Central + " run claude-code -- <claude arguments>" && status.Agents.Single(agent => agent.Id == "pi").Launch == "pi <pi arguments>, with Central's extension" &&
            status.Agents.Single(agent => agent.Id == "codex").Launch is null, "The Model sources drive the launch shapes, per agent.");
        Require(agents.AgentLaunchContributions("claude").Single() is { ReplacesExecutable: true } contribution && contribution.Wrapper[0] == fixture.Central && agents.AgentLaunchContributions("codex").Count == 0 &&
            agents.AgentLaunchContributions("pi").Single() is { Wrapper.Count: 0, ReplacesExecutable: false, BlockedReason: { Length: > 0 } }, "The host half contributes to revived launches for the agents that chose Central only; Pi without the extension is blocked.");
        Require(AgentLaunchComposition.Apply("claude --resume abc", "claude", agents.AgentLaunchContributions("claude")) == fixture.Central + " run claude-code -- --resume abc", "A revive offer is rewritten.");
        await Providers("setModelSource", new SetModelSourceParams("pi", null));
        await Settled("claude-code");
        Require(agents.AgentLaunchContributions("pi").Count == 0, "Taking Pi back to its own provider removes its contribution.");
        await Providers("setModelSource", new SetModelSourceParams("claude-code", null));
        await Settled();
        Require(agents.AgentLaunchContributions("claude").Count == 0 && fixture.Log.All(line => !line.StartsWith("run", StringComparison.Ordinal)), "Switching back removes the contribution; Central was never asked to run an agent.");
        try { await Providers("setModelSource", new SetModelSourceParams("omp", ProviderCatalog.JetBrainsAi)); Require(false, "omp must not take JetBrains (Air Gateway)."); }
        catch (PluginCallException) { }
        await Providers("setModelSource", new SetModelSourceParams("claude-code", ProviderCatalog.JetBrainsAi));
        await Settled("claude-code");
        await state.ChangeAsync([HostStateChange.PluginSettings("air-gateway", JsonSerializer.Serialize(new { enabled = false }))]);
        for (var attempt = 0; attempt < 200 && agents.AgentLaunchContributions("claude").Count > 0; attempt++) await Task.Delay(25);
        Require(agents.AgentLaunchContributions("claude").Count == 0, "A disabled Air Gateway contributes nothing.");
        await Until(models => Task.FromResult(models.Providers.All(row => row.Provider.Id != ProviderCatalog.JetBrainsAi) && models.Sources.Count == 0), "A disabled Air Gateway leaves the Model providers list and drops the choices that used it.");
    }

    internal static void RunUi(string root)
    {
        var directory = Path.Combine(root, "air-gateway-ui");
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
        Directory.CreateDirectory(directory);
        // The governed account section the agent panels share: credits and identity, or one actionable message.
        var shown = Tereditor.Plugins.Agent.UI.Account.Governed("Central", "me@example.test", "JB Alumni", 16.27, 20, 5.5, 1800000000000, null, "Codex");
        Require(shown.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Name == "CodexGovernedCredits" && text.Text!.StartsWith("16.27 of 20.00 credits remaining", StringComparison.Ordinal) && text.Text.Contains("plus 5.50 top-up", StringComparison.Ordinal)) &&
            !shown.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Name == "CodexGovernedProblem"), "A governed account shows its credits line.");
        var failed = Tereditor.Plugins.Agent.UI.Account.Governed("Central", null, null, null, null, 0, null, "Not signed in to Central.", "Claude");
        Require(failed.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Name == "ClaudeGovernedProblem" && text.Text == "Not signed in to Central.") &&
            !failed.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Name == "ClaudeGovernedCredits"), "A governed account that cannot be read shows only the message.");
        var profile = new ProfileStore(Path.Combine(directory, "profile"));
        var store = profile.OpenState();
        var roster = new PluginRosterEntry("air-gateway", "Air Gateway", "asset:air-gateway.svg", "0.1.0", 1, PluginOrigin.Builtin, PluginStatus.Disabled)
        {
            Channels = new Dictionary<string, PluginRosterChannel> { ["status"] = new(PluginChannelKind.State, "status", []) },
            DependsOn = [ProvidersManifest.Id]
        };
        var models = new PluginRosterEntry(ProvidersManifest.Id, "Model providers", "asset:providers.svg", "0.1.0", ProvidersContract.WireVersion, PluginOrigin.Builtin, PluginStatus.Disabled)
        {
            Channels = new Dictionary<string, PluginRosterChannel> { ["models"] = new(PluginChannelKind.State, "models", []) }
        };
        var fake = new FakePluginHost(new LocalStateAdapter(store), store.Current, roster, models);
        // The agents whose Model source is JetBrains (Air Gateway), as Model providers reports them.
        static ModelProvidersReport Report(params string[] agents) => new([new(AirLaunch.Provider, true)], [.. agents.Select(agent => new ModelSourceChoice(agent, ProviderCatalog.JetBrainsAi))]);
        AirStatus Status(string state, string auth, params string[] agents)
        {
            var chosen = agents.ToHashSet();
            var path = state == "absent" ? null : "/usr/local/bin/central";
            return new(new(state, auth, "running", "curl -fsSL https://example.test/install.sh | bash", path, state == "absent" ? null : "1.13.0"),
                [.. AirLaunch.Agents.Select(agent => new AirAgent(agent.AgentId, agent.Label, chosen.Contains(agent.AgentId), AirLaunch.Shape(chosen, agent.LauncherId, path)))]);
        }
        // A Model source change: Model providers pushes its report, and the host half pushes the status that follows it.
        void Choose(string state, string auth, params string[] agents)
        {
            fake.Replies["models"] = Report(agents);
            fake.Replies["status"] = Status(state, auth, agents);
            fake.Push(ProvidersManifest.Id, "models", Report(agents));
            fake.Push("air-gateway", "status", Status(state, auth, agents));
        }
        fake.Replies["status"] = Status("absent", "unknown");
        fake.Replies["models"] = Report();
        using var workbench = new Workbench(profile, new SharedState(fake, profile.Data.Preferences), E2eTerminals.Plain, false, () => new LocalProjectAdapter(new ProjectServices(directory, store)), fake);
        var window = workbench.Open(profile.Data.Windows[0], "");
        window.Width = 1200; window.Height = 800; window.Show();
        try
        {
            _ = workbench.State.ChangeAsync([HostStateChange.PluginEnabled(ProvidersManifest.Id, true), HostStateChange.PluginEnabled("air-gateway", true)]);
            E2eWorkspace.Until(() => workbench.PluginRegistry.Active.Contains("air-gateway") && fake.Subscriptions >= 2);
            Require(fake.Calls.All(call => call.Method is "status" or "models"), "Enabling the plugin only reads its status and the Model sources.");
            var idle = fake.Subscriptions;
            Require(workbench.PluginRegistry.SettingsSections.All(row => row.PluginId != "air-gateway"), "Air Gateway registers no settings section: Central is set up in the JetBrains (Air Gateway) pane of Model providers.");
            window.ShowSettings("plugin:providers:providers");
            E2eWorkspace.Until(() => window.OpenSettingsViews.Any());
            var settings = window.OpenSettingsViews.Single();
            E2eWorkspace.Until(() => settings.GetLogicalDescendants().OfType<ListBox>().Any(list => list.Name == "ModelProvidersRail" && list.ItemsSource is IEnumerable<Control> items && items.Any(item => item.Tag as string == "jetbrains-ai")));
            var rail = settings.GetLogicalDescendants().OfType<ListBox>().Single(list => list.Name == "ModelProvidersRail");
            rail.SelectedItem = ((IEnumerable<Control>)rail.ItemsSource!).First(item => item.Tag as string == "jetbrains-ai");
            T Find<T>(string name) where T : Control => settings.GetLogicalDescendants().OfType<T>().Single(control => control.Name == name);
            E2eWorkspace.Until(() => fake.Subscriptions > idle && Find<TextBlock>("AirCentralLine").Text?.Contains("not installed", StringComparison.Ordinal) == true);
            Require(Find<StackPanel>("AirInstall").IsVisible && Find<TextBox>("AirInstallCommand").Text!.Contains("install.sh", StringComparison.Ordinal) && !Find<Button>("AirSignIn").IsEnabled,
                "A missing CLI shows the install command and offers no action.");
            var about = Find<Button>("AirAboutLink");
            Require(about.Classes.Contains("link") && about.Content as string == "What is Air Gateway? ↗" && AirLaunch.AboutUrl == "https://www.jetbrains.com/air/gateway/",
                "The pane links to the official Air Gateway page with the web link control, no ellipsis.");
            Require(Find<TextBlock>("AirCentralLine").FontSize <= 13 && !settings.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text?.StartsWith("Choose JetBrains (Air Gateway) as the Model source", StringComparison.Ordinal) == true),
                "The status line is body size and the intro is said once.");
            Require(!settings.GetLogicalDescendants().OfType<RadioButton>().Any() && !settings.GetLogicalDescendants().OfType<CheckBox>().Any(), "The pane has no AI source choice and no agent list: that is each agent's Model source.");

            fake.Push("air-gateway", "status", Status("supported", "unknown"));
            E2eWorkspace.Until(() => Find<TextBlock>("AirCentralLine").Text?.Contains("1.13.0", StringComparison.Ordinal) == true);
            Require(workbench.PluginRegistry.LaunchContributions("claude").Count == 0 && workbench.PluginRegistry.LaunchContributions("codex").Count == 0 && workbench.PluginRegistry.LaunchContributions("pi").Count == 0,
                "With no agent on Central nothing is contributed to launches.");

            Choose("supported", "unknown", "claude-code", "codex");
            E2eWorkspace.Until(() => workbench.PluginRegistry.LaunchContributions("claude").Count == 1 && workbench.PluginRegistry.LaunchContributions("codex").Count == 1);
            Require(workbench.PluginRegistry.LaunchContributions("codex").Single().Wrapper.SequenceEqual(["/usr/local/bin/central", "run", "codex", "--"]) && fake.Calls.All(call => call.Method is "status" or "models"),
                "An agent's Model source contributes the exact command shape, running nothing.");
            Require(workbench.PluginRegistry.LaunchContributions("claude").Single().Wrapper.SequenceEqual(["/usr/local/bin/central", "run", "claude-code", "--"]), "The UI half contributes the wrapper with the detected path.");
            Choose("supported", "unknown", "claude-code", "pi");
            E2eWorkspace.Until(() => workbench.PluginRegistry.LaunchContributions("codex").Count == 0 && workbench.PluginRegistry.LaunchContributions("pi").Count == 1);
            Require(workbench.PluginRegistry.LaunchContributions("claude").Count == 1 && workbench.PluginRegistry.LaunchContributions("pi").Single() is { Wrapper.Count: 0, ReplacesExecutable: false },
                "Each agent follows its own Model source, Pi included.");

            fake.Replies["access-sources"] = new AirAccessList([new("workspace:o:w", "Team workspace", true), new("license:l", "Personal license", false)], null);
            // An agent on Central but sign-in unknown: nothing is listed, and the pane says what it waits for. No list button exists.
            E2eWorkspace.Until(() => Find<TextBlock>("AirAccessNote").Text!.Contains("sign-in", StringComparison.Ordinal));
            Require(!settings.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "AirListAccess") && fake.Calls.All(call => call.Method != "access-sources") &&
                Find<TextBlock>("AirAccessNote").Text!.Contains("sign-in", StringComparison.Ordinal), "No list button; a Central that is not yet known to be signed in lists nothing.");
            // Once signed in the sources are listed on their own (here: the refresh that follows an agent taking Central again).
            Choose("supported", "connected");
            Choose("supported", "connected", "claude-code", "codex");
            E2eWorkspace.Until(() => settings.GetLogicalDescendants().OfType<Button>().Count(button => button.Name == "AirSwitchAccess") == 1);
            Require(fake.Calls.Count(call => call.Method == "access-sources") == 1 && settings.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text == "Team workspace (current)"),
                "A signed-in Central lists its sources automatically, once, with the current one marked.");
            fake.Replies["switch-access"] = new AirOutcome(true, "Switched. The proxy was restarted.", Status("supported", "connected", "claude-code", "codex"));
            settings.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "AirSwitchAccess").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            E2eWorkspace.Until(() => fake.Calls.Any(call => call.Method == "switch-access"));
            Require(fake.Calls.Last(call => call.Method == "switch-access").Params is AirSwitchParams { SourceId: "license:l" }, "Switching sends the opaque id.");
            E2eWorkspace.Until(() => fake.Calls.Count(call => call.Method == "access-sources") == 2);

            // Automatic checks: once on open, throttled on activation, polled while a sign-in is awaited, never listing.
            int Probes() => fake.Calls.Count(call => call.Method == "status" && call.Params is AirStatusParams { Probe: true });
            var view = settings.GetLogicalDescendants().OfType<AirSettingsView>().Single();
            Require(Probes() >= 1 && fake.Calls.All(call => call.Method is "status" or "models" or "access-sources" or "switch-access"), "Opening the pane checked sign-in on its own.");
            var before = Probes();
            view.OnActivated(); view.OnActivated();
            Dispatcher.UIThread.RunJobs(); System.Threading.Thread.Sleep(200); Dispatcher.UIThread.RunJobs();
            Require(Probes() == before, "Activation inside the throttle window runs no check.");
            var throttle = AirSettingsView.Throttle; var interval = AirSettingsView.PollInterval;
            AirSettingsView.Throttle = TimeSpan.Zero; AirSettingsView.PollInterval = TimeSpan.FromMilliseconds(100);
            try
            {
                view.OnActivated();
                E2eWorkspace.Until(() => Probes() == before + 1);
                fake.Replies["status"] = Status("supported", "signed-out", "claude-code", "codex");
                fake.Replies["sign-in"] = new AirOutcome(true, "Complete sign-in in the browser.", Status("supported", "unknown", "claude-code", "codex"));
                Find<Button>("AirSignIn").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                E2eWorkspace.Until(() => Probes() >= before + 4);
                Require(Find<TextBlock>("AirCentralLine").Text!.Contains("signed out", StringComparison.Ordinal) && Find<Button>("AirSignIn").IsEnabled && !Find<Button>("AirSignOut").IsEnabled,
                    "While a sign-in is awaited the pane polls and shows signed out.");
                fake.Replies["status"] = Status("supported", "connected", "claude-code", "codex");
                E2eWorkspace.Until(() => Find<TextBlock>("AirCentralLine").Text!.Contains("signed in", StringComparison.Ordinal));
                var settled = Probes();
                System.Threading.Thread.Sleep(500); Dispatcher.UIThread.RunJobs();
                Require(Probes() == settled, "Polling stops once signed in.");
            }
            finally { AirSettingsView.Throttle = throttle; AirSettingsView.PollInterval = interval; }

            Require(!settings.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "AirCheck"), "There is no manual sign-in check button.");
            var probed = Probes();
            Choose("supported", "signed-out");
            // An agent leaving Central rechecks the sign-in state on its own; signed out offers Sign in and shows no credits.
            // The poll above also left probes behind, so wait for a new one and for the pane to show what it answered.
            E2eWorkspace.Until(() => Probes() > probed && Find<Button>("AirSignIn").IsEnabled && !Find<Button>("AirSignOut").IsEnabled && !Find<TextBlock>("AirCredits").IsVisible);
            E2eWorkspace.Until(() => !settings.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "AirSwitchAccess"));
            Require(Find<TextBlock>("AirAccessNote").Text == "", "With no agent on Central the access list is cleared.");
            fake.Replies["status"] = Status("supported", "connected", "claude-code") with { Credits = new(16.27, 20, 5.5, 1800000000000) };
            fake.Push(ProvidersManifest.Id, "models", Report("claude-code"));
            fake.Push("air-gateway", "status", (AirStatus)fake.Replies["status"]!);
            E2eWorkspace.Until(() => Find<TextBlock>("AirCredits").IsVisible && Find<TextBlock>("AirCredits").Text!.StartsWith("16.27 of 20.00 credits remaining", StringComparison.Ordinal));
            settings.Close();
            E2eWorkspace.Until(() => fake.Subscriptions == idle);
            _ = workbench.State.ChangeAsync(HostStateChange.PluginEnabled("air-gateway", false));
            E2eWorkspace.Until(() => !workbench.PluginRegistry.Active.Contains("air-gateway"));
            Require(workbench.PluginRegistry.LaunchContributions("claude").Count == 0, "Disabling the plugin removes its contributions at once.");
        }
        finally { window.Close(); }
        RunHeader(root);
        RunLaunchers(root);
        Console.WriteLine("PASS Air Gateway UI: plugin settings persistence, launch command shape, access switching, contributions and subscription teardown, and the header's credits item");
    }

    // The real launchers of the Claude Code and Codex plugins in the app, with a fake central first on PATH.
    private static void RunLaunchers(string root)
    {
        var directory = Path.Combine(root, "air-gateway-launchers");
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
        using var fixture = new Fixture(directory);
        var saved = new Dictionary<string, string?>();
        foreach (var (name, value) in new Dictionary<string, string> { ["PATH"] = Path.GetDirectoryName(fixture.Central) + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"), ["TEREDITOR_STATE_DIR"] = Path.Combine(directory, "state") })
        {
            saved[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }
        try
        {
            using var app = new E2eWorkspace(Path.Combine(directory, "project"), openFiles: false);
            var registry = app.Workbench.PluginLoader!.Registry;
            E2eWorkspace.Until(() => registry.Entry("air-gateway") is not null);
            string Command(string id) => registry.LauncherList.Single(launcher => launcher.Id == id).TerminalCommand(new() { InitialPrompt = "go" });
            void Settings(string plugin, object value) => StateWrites.Wait(() => app.State!.ChangeAsync([HostStateChange.PluginSettings(plugin, JsonSerializer.Serialize(value))]));
            // An agent runs through Central only when its own Model source is JetBrains (Air Gateway).
            void Choose(params string[] agents)
            {
                foreach (var agent in new[] { "claude-code", "codex" })
                    app.Workbench.Plugins!.CallAsync(new(ProvidersManifest.Id, "setModelSource", new SetModelSourceParams(agent, agents.Contains(agent) ? ProviderCatalog.JetBrainsAi : null), "launchers")).AsTask().GetAwaiter().GetResult();
            }
            Settings("claude-code", new { enabled = true }); Settings("codex", new { enabled = true });
            E2eWorkspace.Until(() => registry.LauncherList.Any(launcher => launcher.Id == "claude") && registry.LauncherList.Any(launcher => launcher.Id == "codex"));
            var plainClaude = Command("claude"); var plainCodex = Command("codex");
            Require(!plainClaude.Contains("central", StringComparison.Ordinal) && !plainCodex.Contains("central", StringComparison.Ordinal), "Without the plugin the launchers are unchanged.");
            Settings("air-gateway", new { enabled = true });
            E2eWorkspace.Until(() => registry.Active.Contains("air-gateway") && app.Workbench.Plugins!.ListAsync().AsTask().GetAwaiter().GetResult().Any(entry => entry.Id == ProvidersManifest.Id && entry.Status == PluginStatus.Active));
            E2eWorkspace.Until(() => { try { Choose("claude-code", "codex"); return true; } catch (PluginCallException) { return false; } });
            E2eWorkspace.Until(() => Command("claude").Contains(fixture.Central, StringComparison.Ordinal));
            var claude = Command("claude"); var codex = Command("codex");
            Require(claude.Contains(fixture.Central + " run claude-code -- ", StringComparison.Ordinal) && claude.StartsWith("TEREDITOR_UI_LAUNCH=claude ", StringComparison.Ordinal) &&
                codex.Contains("TEREDITOR_UI_LAUNCH=codex " + fixture.Central + " run codex -- ", StringComparison.Ordinal), "Both agents' launchers run through `central run`: " + claude + " / " + codex);
            Choose("claude-code");
            E2eWorkspace.Until(() => !Command("codex").Contains("central", StringComparison.Ordinal));
            Require(Command("claude").Contains("central", StringComparison.Ordinal), "Taking Codex back to its own provider leaves Claude governed.");
            Settings("claude-code", new { enabled = true, command = "my-claude --x" });
            E2eWorkspace.Until(() => Command("claude").Contains("my-claude", StringComparison.Ordinal));
            Require(!Command("claude").Contains("central", StringComparison.Ordinal), "A custom Claude command is never rewritten.");
            Settings("claude-code", new { enabled = true, command = "" });
            Choose();
            E2eWorkspace.Until(() => !Command("claude").Contains("central", StringComparison.Ordinal));
            Choose("claude-code", "codex");
            E2eWorkspace.Until(() => Command("claude").Contains("central", StringComparison.Ordinal));
            Settings("air-gateway", new { enabled = false });
            E2eWorkspace.Until(() => !registry.Active.Contains("air-gateway"));
            Require(!Command("claude").Contains("central", StringComparison.Ordinal) && !Command("codex").Contains("central", StringComparison.Ordinal), "Disabling the plugin returns every launch to normal.");
            Require(fixture.Log.All(line => !line.StartsWith("run", StringComparison.Ordinal)), "Building commands never runs an agent through central.");
        }
        finally { foreach (var (name, value) in saved) Environment.SetEnvironmentVariable(name, value); }
    }

    // The header item (Plugin API W24): shown only while Central governs an agent, with the credits or the reason they are missing.
    private static void RunHeader(string root)
    {
        var directory = Path.Combine(root, "air-gateway-header");
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
        Directory.CreateDirectory(directory);
        var profile = new ProfileStore(Path.Combine(directory, "profile"));
        var store = profile.OpenState();
        var roster = new PluginRosterEntry("air-gateway", "Air Gateway", "asset:air-gateway.svg", "0.1.0", 1, PluginOrigin.Builtin, PluginStatus.Disabled)
        {
            Channels = new Dictionary<string, PluginRosterChannel> { ["status"] = new(PluginChannelKind.State, "status", []) },
            DependsOn = [ProvidersManifest.Id]
        };
        var models = new PluginRosterEntry(ProvidersManifest.Id, "Model providers", "asset:providers.svg", "0.1.0", ProvidersContract.WireVersion, PluginOrigin.Builtin, PluginStatus.Disabled)
        {
            Channels = new Dictionary<string, PluginRosterChannel> { ["models"] = new(PluginChannelKind.State, "models", []) }
        };
        var fake = new FakePluginHost(new LocalStateAdapter(store), store.Current, roster, models);
        static AirStatus Status(string auth, AirCredits? credits = null) =>
            new(new("supported", auth, "running", "curl", "/usr/local/bin/central", "1.13.0"), [], Credits: credits);
        fake.Replies["status"] = Status("unknown");
        fake.Replies["models"] = new ModelProvidersReport([], []);
        using var workbench = new Workbench(profile, new SharedState(fake, profile.Data.Preferences), E2eTerminals.Plain, false, () => new LocalProjectAdapter(new ProjectServices(directory, store)), fake);
        var window = workbench.Open(profile.Data.Windows[0], "");
        window.Width = 1200; window.Height = 800; window.Show();
        var throttle = AirCreditsFeed.Throttle;
        AirCreditsFeed.Throttle = TimeSpan.Zero;
        try
        {
            int Probes() => fake.Calls.Count(call => call.Method == "status" && call.Params is AirStatusParams { Probe: true });
            void Enable(bool on) => _ = workbench.State.ChangeAsync([HostStateChange.PluginEnabled(ProvidersManifest.Id, on), HostStateChange.PluginEnabled("air-gateway", on)]);
            // Model providers pushes its report when an agent's Model source changes.
            void Choose(params string[] agents) => fake.Push(ProvidersManifest.Id, "models", new ModelProvidersReport([new(AirLaunch.Provider, true)], [.. agents.Select(agent => new ModelSourceChoice(agent, ProviderCatalog.JetBrainsAi))]));
            AirCreditsHeader? Item() => window.GetLogicalDescendants().OfType<AirCreditsHeader>().SingleOrDefault();
            string Text() => Item()!.GetLogicalDescendants().OfType<TextBlock>().Single(text => text.Name == "AirCreditsHeaderText").Text ?? "";
            string Tip() => ToolTip.GetTip(Item()!) as string ?? "";
            void Settle() { for (var i = 0; i < 5; i++) { Dispatcher.UIThread.RunJobs(); System.Threading.Thread.Sleep(40); } }

            Require(Item() is null, "A disabled plugin contributes no header item.");
            Enable(true);
            E2eWorkspace.Until(() => Item() is not null);
            Settle();
            Require(!Item()!.IsVisible && Probes() == 0, "With no agent on Central the item shows nothing and reads nothing.");

            Choose();
            Settle();
            Require(!Item()!.IsVisible && Probes() == 0, "No agent on Central after a report: nothing is shown and Central is not read.");

            fake.Replies["status"] = Status("connected", new(16.27, 20, 0, 1800000000000, 1790000000000));
            Choose("claude-code");
            E2eWorkspace.Until(() => Item()!.IsVisible && Text() == "16.27 / 20.00 credits");
            Require(Probes() >= 1 && Tip().Contains("for Claude Code", StringComparison.Ordinal) && Tip().Contains("Refills 2027-", StringComparison.Ordinal) &&
                Tip().Contains("Updated 2026-", StringComparison.Ordinal) && Tip().Contains("Settings › Plugins › Model providers", StringComparison.Ordinal) && !Tip().Contains("Top-up", StringComparison.Ordinal),
                "One governed agent shows the credits, with the refill and read time in the tooltip: " + Tip());
            var label = Item()!.GetLogicalDescendants().OfType<TextBlock>().Single(text => text.Name == "AirCreditsHeaderText");
            Require(ReferenceEquals(label.Foreground, Tereditor.Plugins.UI.Kit.Ui.Muted), "Plenty of credits are muted.");

            var before = Probes();
            fake.Replies["status"] = Status("connected", new(1.5, 20, 0.25, 1800000000000, 1790000000000));
            Choose("claude-code", "codex");
            E2eWorkspace.Until(() => Text() == "1.50 / 20.00 credits");
            Require(Probes() > before && ReferenceEquals(label.Foreground, Tereditor.Plugins.UI.Kit.Ui.Warning) && Tip().Contains("Claude Code and Codex", StringComparison.Ordinal) && Tip().Contains("Top-up: 0.25", StringComparison.Ordinal),
                "A Model source change reads at once; under a tenth left turns the warning color and the tooltip names the top-up.");

            fake.Replies["status"] = Status("signed-out");
            Choose("codex");
            E2eWorkspace.Until(() => Text() == "credits ?");
            Require(Item()!.IsVisible && Tip().Contains("Not signed in to Central.", StringComparison.Ordinal) && Tip().Contains("for Codex", StringComparison.Ordinal),
                "Credits that cannot be read show a warning with the reason: " + Tip());

            fake.Push("air-gateway", "status", Status("connected", new(10, 20)));
            E2eWorkspace.Until(() => Text() == "10.00 / 20.00 credits");

            Item()!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            E2eWorkspace.Until(() => window.OpenSettingsViews.Any());
            var settings = window.OpenSettingsViews.Single();
            Require(settings.Section == "plugin:providers:providers", "Clicking the item opens Settings › Plugins › Model providers, not " + settings.Section);
            settings.Close();
            Settle();

            Choose();
            E2eWorkspace.Until(() => !Item()!.IsVisible);
            before = Probes();
            Settle();
            Require(Probes() == before, "Taking every agent off Central hides the item and stops reading.");

            Enable(false);
            E2eWorkspace.Until(() => Item() is null);
        }
        finally { AirCreditsFeed.Throttle = throttle; window.Close(); }
    }
}