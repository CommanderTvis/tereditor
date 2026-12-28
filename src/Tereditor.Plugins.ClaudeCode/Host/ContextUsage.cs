using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.Plugins.ClaudeCode.Host.ClaudeConfig;

namespace Tereditor.Plugins.ClaudeCode.Host;

/// <summary>
/// Reads what <c>claude /context --output-format json</c> prints. The JSON wraps the same Markdown report the TUI
/// command renders in its <c>result</c> field, so the report's tables are read by their section titles and header rows.
/// </summary>
internal static class ContextReport
{
    /// <summary>The breakdown inside the CLI's JSON reply, or null when it holds no context report.</summary>
    public static ClaudeContextBreakdown? ParseJson(string output)
    {
        try
        {
            using var document = JsonDocument.Parse(output);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("result", out var result) &&
                result.ValueKind == JsonValueKind.String ? Parse(result.GetString()!) : null;
        }
        catch (JsonException) { return null; }
    }

    public static ClaudeContextBreakdown? Parse(string markdown)
    {
        string? model = null;
        long used = 0, window = 0;
        var sections = new Dictionary<string, List<string[]>>(StringComparer.OrdinalIgnoreCase);
        List<string[]>? rows = null;
        foreach (var raw in markdown.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('#'))
            {
                sections[line.TrimStart('#').Trim()] = rows = [];
                continue;
            }
            if (Field(line, "Model") is { } named) model = named;
            else if (Field(line, "Tokens") is { } tokens && tokens.Split('/') is [var left, var right])
            {
                used = Tokens(left) ?? 0;
                window = Tokens(right.Split('(')[0]) ?? 0;
            }
            else if (rows is not null && line.StartsWith('|'))
            {
                var cells = line.Trim('|').Split('|').Select(cell => cell.Trim()).ToArray();
                // The header row and the |---| rule carry no data.
                if (cells.All(cell => cell.Length > 0 && cell.All(c => c is '-' or ':'))) continue;
                rows.Add(cells);
            }
        }
        if (model is null || window <= 0) return null;
        static IEnumerable<string[]> Data(List<string[]>? table) => table?.Skip(1) ?? [];
        var categories = Data(sections.GetValueOrDefault("Estimated usage by category")).Where(cells => cells.Length >= 2)
            .Select(cells => new ClaudeContextCategory(cells[0], Tokens(cells[1]) ?? 0, cells.Length > 2 ? Percent(cells[2]) : 0)).ToArray();
        ClaudeContextItem[] Items(string title) => [.. Data(sections.GetValueOrDefault(title)).Where(cells => cells.Length >= 3)
            .Select(cells => new ClaudeContextItem(cells[0], cells[1], Tokens(cells[2]) ?? 0))];
        // The memory table reads Type | Path | Tokens; the item is named by its path, sourced by its scope.
        var memory = Data(sections.GetValueOrDefault("Memory Files")).Where(cells => cells.Length >= 3)
            .Select(cells => new ClaudeContextItem(cells[1], cells[0], Tokens(cells[2]) ?? 0)).ToArray();
        return new(model, used, window, categories) { McpTools = Items("MCP Tools"), MemoryFiles = memory, Skills = Items("Skills") };
    }

    /// <summary>
    /// The memory table's paths in the form the configuration resolver lists them: <c>~</c> expanded and absolute. A path
    /// that is a symbolic link, or sits under one, is matched through its target against the resolver's paths.
    /// </summary>
    public static ClaudeContextBreakdown Normalise(ClaudeContextBreakdown breakdown, string cwd, IReadOnlyList<string> known)
    {
        // Links along the whole path: /context names a file in a linked folder by its target.
        static string Real(string path) => ClaudeConfig.ClaudePaths.RealPath(path) ?? path;
        var byTarget = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in known) byTarget.TryAdd(Real(path), path);
        ClaudeContextItem Map(ClaudeContextItem file)
        {
            var path = file.Name.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(ClaudeEnvironment.Home(), file.Name[2..]) : file.Name;
            path = Path.GetFullPath(path, cwd);
            return file with { Name = known.Contains(path) ? path : byTarget.GetValueOrDefault(Real(path), path) };
        }
        return breakdown with { MemoryFiles = [.. breakdown.MemoryFiles.Select(Map)] };
    }

    private static string? Field(string line, string name)
    {
        var prefix = $"**{name}:**";
        return line.StartsWith(prefix, StringComparison.Ordinal) ? line[prefix.Length..].Trim() : null;
    }

    /// <summary>"15.1k", "1m", "~60", "&lt; 20" or "10" as a token count.</summary>
    public static long? Tokens(string text)
    {
        var value = text.Trim().TrimStart('~', '<', ' ').Replace(",", "", StringComparison.Ordinal).Trim();
        if (value.EndsWith(" tokens", StringComparison.Ordinal)) value = value[..^7];
        var scale = 1.0;
        if (value.EndsWith('k') || value.EndsWith('K')) { scale = 1_000; value = value[..^1]; }
        else if (value.EndsWith('m') || value.EndsWith('M')) { scale = 1_000_000; value = value[..^1]; }
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? (long)Math.Round(number * scale) : null;
    }

    private static double Percent(string text) =>
        double.TryParse(text.Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0;
}

/// <summary>One baseline measurement: where and how to run the CLI, and the files whose change makes the result stale.</summary>
internal sealed record ContextRunSpec(string WorkspaceId, string Binary, string Cwd, IReadOnlyList<string> Flags,
    IReadOnlyDictionary<string, string> Environment, IReadOnlyList<string> Inputs)
{
    /// <summary>The cache key: a directory and the launch flags that shape what a session there starts with.</summary>
    public string Key => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Binary + "\0" + Cwd + "\0" + string.Join('\0', Flags))))[..16];

    // Plain /context: in print mode "/context all" gives the same report (2.1.323), it only unfolds what the TUI collapses.
    public IReadOnlyList<string> Argv => [Binary, "/context", "--output-format", "json", "--no-session-persistence", .. Flags];

    private const string AppendFlag = "--append-system-prompt-file";

    /// <summary>
    /// The same run without its appended prompt files, or null when it appends none. <c>/context</c> folds an appended
    /// prompt into its "System prompt" category, so the difference between the two runs is what the files cost.
    /// </summary>
    public ContextRunSpec? WithoutAppendix
    {
        get
        {
            var flags = new List<string>();
            var appended = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < Flags.Count; index++)
            {
                if (Flags[index] == AppendFlag && index + 1 < Flags.Count) appended.Add(Path.GetFullPath(Flags[++index], Cwd));
                else flags.Add(Flags[index]);
            }
            return appended.Count == 0 ? null : this with { Flags = flags, Inputs = [.. Inputs.Where(input => !appended.Contains(input))] };
        }
    }
}

/// <summary>
/// What a session's context depends on in <c>~/.claude.json</c>. Claude Code keeps its own bookkeeping in the same file and
/// writes it on nearly every start: a run with <c>--plugin-dir</c> counts the plugin's use (<c>pluginUsage</c>), and the feature
/// flag caches come and go. So the file's size and time say nothing about the context, and a measurement would make itself stale.
/// </summary>
internal static class ContextState
{
    private static readonly string[] GlobalKeys = ["mcpServers", "autoCompactEnabled", "claudeInChromeDefaultEnabled"];
    private static readonly string[] ProjectKeys = ["mcpServers", "disabledMcpServers", "enabledMcpServers", "enabledMcpjsonServers", "disabledMcpjsonServers",
        "mcpContextUris", "hasTrustDialogAccepted", "hasClaudeMdExternalIncludesApproved"];

    /// <summary>
    /// The values that shape the context, as text to compare. Every project's entry counts, not only this directory's: Claude
    /// Code files a worktree or a subfolder under its main checkout, and these keys change only when someone changes them.
    /// </summary>
    public static string Print(string path)
    {
        // The first run creates the file, which by itself changes nothing.
        if (!File.Exists(path)) return "{}";
        if (Json.ReadObject(path) is not { } state) return "?";
        var kept = new JsonObject();
        Keep(state, GlobalKeys, kept);
        // The account decides the connectors and the models; the rest of its block is refreshed by itself.
        if (state["oauthAccount"] is JsonObject account) Keep(account, ["accountUuid", "organizationUuid"], kept);
        if (state["projects"] is JsonObject projects)
            foreach (var (name, entry) in projects.OrderBy(project => project.Key, StringComparer.Ordinal))
            {
                var project = new JsonObject();
                if (entry is JsonObject values) Keep(values, ProjectKeys, project);
                if (project.Count > 0) kept["project " + name] = project;
            }
        return kept.ToJsonString();
    }

    // An empty list, an empty object and false read like an absent key: Claude Code writes such defaults for every new project.
    private static void Keep(JsonObject from, string[] keys, JsonObject to)
    {
        foreach (var key in keys)
            if (from[key] is { } value and not JsonArray { Count: 0 } and not JsonObject { Count: 0 } &&
                (key == "autoCompactEnabled" || value.GetValueKind() != JsonValueKind.False))
                to[key] = value.DeepClone();
    }
}

/// <summary>The launch flags of a running session that change what it starts with, read off its process command line.</summary>
internal static class ContextLaunch
{
    private static readonly HashSet<string> ValueFlags = ["--plugin-dir", "--add-dir", "--model", "--effort", "--mcp-config", "--settings", "--setting-sources", "--system-prompt-file", "--disallowedTools", "--disallowed-tools"];
    private static readonly HashSet<string> SwitchFlags = ["--strict-mcp-config", "--chrome", "--no-chrome"];

    /// <summary>
    /// The context-shaping flags of <paramref name="command"/>, in order; session flags (resume, continue, a prompt) are
    /// dropped so the measurement starts fresh and never touches the tab's own conversation.
    /// </summary>
    public static IReadOnlyList<string> Flags(string command, string cwd)
    {
        var flags = new List<string>();
        foreach (var file in SessionContext.AppendedPromptFiles(command, cwd)) flags.AddRange(["--append-system-prompt-file", file]);
        Add(flags, command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), 1);
        return flags;
    }

    /// <summary>The same flags of a launch's argument list, a chat's; its appended prompt file is one of the words.</summary>
    public static IReadOnlyList<string> Flags(IReadOnlyList<string> arguments)
    {
        var flags = new List<string>();
        for (var index = 0; index + 1 < arguments.Count; index++)
            if (arguments[index] == "--append-system-prompt-file") flags.AddRange(["--append-system-prompt-file", arguments[index + 1]]);
        Add(flags, arguments, 0);
        return flags;
    }

    private static void Add(List<string> flags, IReadOnlyList<string> words, int from)
    {
        for (var index = from; index < words.Count; index++)
        {
            var word = words[index];
            var equals = word.IndexOf('=', StringComparison.Ordinal);
            var name = equals > 0 ? word[..equals] : word;
            if (SwitchFlags.Contains(name)) flags.Add(name);
            else if (ValueFlags.Contains(name))
            {
                if (equals > 0) flags.AddRange([name, word[(equals + 1)..]]);
                else if (index + 1 < words.Count) flags.AddRange([name, words[++index]]);
            }
        }
    }
}

/// <summary>
/// The host's baseline cache: one entry per (directory, launch flags), measured by running the CLI in the background,
/// at most one run per entry at a time, each with a deadline and cancelled with the activation. An entry goes stale
/// when a file it reads changes; a burst of changes is debounced into one run. A run nobody asked for starts no sooner than
/// <paramref name="interval"/> after the entry's last one, so a file that Claude Code itself rewrites cannot keep it running.
/// </summary>
internal sealed class ContextUsageRunner(Func<ContextRunSpec, TimeSpan, CancellationToken, Task<BoundedRun>> run, TimeSpan timeout, TimeSpan debounce,
    TimeSpan interval, Action<string> finished) : IDisposable
{
    private sealed class Entry(ContextRunSpec spec)
    {
        public ContextRunSpec Spec = spec;
        public ClaudeContextBreakdown? Breakdown;
        public string? Error;
        public string? MeasuredAt;
        public string? Fingerprint;
        // The run without the appended prompt: its "System prompt" tokens and the fingerprint they were measured at.
        public long? BareSystemPrompt;
        public string? BareFingerprint;
        public Task? Running;
        public Timer? Pending;
        // When the last run started (Stopwatch time); null lets the next automatic run start at once.
        public long? StartedAt;
        // Every skill and MCP tool a run of this entry listed, by name, as last listed.
        public readonly Dictionary<string, ClaudeContextItem> SeenSkills = new(StringComparer.Ordinal), SeenMcpTools = new(StringComparer.Ordinal);
    }

    // What earlier runs listed that this one does not: a denied skill or tool drops out of /context, and the pane keeps it listed as denied.
    private static ClaudeContextBreakdown WithEarlier(Entry entry, ClaudeContextBreakdown breakdown)
    {
        static IReadOnlyList<ClaudeContextItem> Remember(Dictionary<string, ClaudeContextItem> seen, IReadOnlyList<ClaudeContextItem> now)
        {
            foreach (var item in now) seen[item.Name] = item;
            var listed = now.Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
            return [.. seen.Values.Where(item => !listed.Contains(item.Name))];
        }
        return breakdown with { EarlierSkills = Remember(entry.SeenSkills, breakdown.Skills), EarlierMcpTools = Remember(entry.SeenMcpTools, breakdown.McpTools) };
    }

    private readonly Lock gate = new();
    private readonly Dictionary<string, Entry> entries = [];
    private readonly CancellationTokenSource lifetime = new();

    /// <summary>Runs started so far, for the checks.</summary>
    public int Runs { get; private set; }

    /// <summary>
    /// Size and modification time of every input, and for <c>~/.claude.json</c> what the context depends on; a missing file is
    /// part of the print, so creating one counts.
    /// </summary>
    public static string Fingerprint(IEnumerable<string> paths)
    {
        var builder = new StringBuilder();
        var state = ClaudePaths.ClaudeStatePath();
        foreach (var path in paths.Order(StringComparer.Ordinal))
        {
            try
            {
                if (path == state)
                {
                    builder.Append(path).Append('|').Append(ContextState.Print(path)).Append('\n');
                    continue;
                }
                var file = new FileInfo(path);
                if (file.Exists) builder.Append(path).Append('|').Append(file.Length).Append('|').Append(file.LastWriteTimeUtc.Ticks).Append('\n');
                else if (Directory.Exists(path)) builder.Append(path).Append("|d|").Append(Directory.GetLastWriteTimeUtc(path).Ticks).Append('\n');
                else builder.Append(path).Append("|-\n");
            }
            // ArgumentException: a hand-edited ~/.claude.json that names one key twice.
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { builder.Append(path).Append("|?\n"); }
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())))[..16];
    }

    /// <summary>
    /// The cached answer for this spec; starts a background run when there is none, it is stale, or a refresh is asked for.
    /// A stale one inside the interval is measured when the interval ends; a refresh never waits.
    /// </summary>
    public ClaudeContextUsage Get(ContextRunSpec spec, bool refresh)
    {
        var fingerprint = Fingerprint(spec.Inputs);
        lock (gate)
        {
            if (!entries.TryGetValue(spec.Key, out var entry)) entries[spec.Key] = entry = new(spec);
            entry.Spec = spec;
            if (entry.Running is null && (refresh || entry.Fingerprint != fingerprint))
            {
                var wait = Held(entry);
                if (refresh || wait <= TimeSpan.Zero) Start(entry, fingerprint);
                else if (entry.Pending is null) Schedule(entry, wait);
            }
            return Snapshot(entry);
        }
    }

    private static ClaudeContextUsage Snapshot(Entry entry) =>
        new(entry.Running is not null) { Breakdown = entry.Breakdown, Error = entry.Error, MeasuredAt = entry.MeasuredAt };

    // How long an automatic run of this entry still has to wait.
    private TimeSpan Held(Entry entry) => entry.StartedAt is { } started ? interval - Stopwatch.GetElapsedTime(started) : TimeSpan.Zero;

    // Called under the gate. Measures the entry after the delay if its inputs really differ by then.
    private void Schedule(Entry entry, TimeSpan delay)
    {
        if (lifetime.IsCancellationRequested) return;
        entry.Pending?.Dispose();
        Timer? mine = null;
        entry.Pending = mine = new Timer(_ =>
        {
            var fingerprint = Fingerprint(entry.Spec.Inputs);
            lock (gate)
            {
                // A later change replaced this timer while it was on its way here.
                if (entry.Pending != mine) return;
                entry.Pending?.Dispose();
                entry.Pending = null;
                if (entry.Running is not null || entry.Fingerprint == fingerprint) return;
                if (Held(entry) is var wait && wait > TimeSpan.Zero) Schedule(entry, wait);
                else Start(entry, fingerprint);
            }
        }, null, delay, Timeout.InfiniteTimeSpan);
    }

    // Called under the gate.
    private void Start(Entry entry, string fingerprint)
    {
        if (lifetime.IsCancellationRequested) return;
        Runs++;
        entry.StartedAt = Stopwatch.GetTimestamp();
        var spec = entry.Spec;
        entry.Running = Task.Run(async () =>
        {
            ClaudeContextBreakdown? breakdown = null;
            string? error = null;
            try
            {
                // The bare run goes alongside the real one, and only when its own inputs changed: editing the appended
                // prompt re-runs the real one alone.
                var bare = spec.WithoutAppendix;
                var bareFingerprint = bare is null ? null : Fingerprint(bare.Inputs);
                long? bareSystem;
                lock (gate) bareSystem = bare is not null && entry.BareFingerprint == bareFingerprint ? entry.BareSystemPrompt : null;
                var bareRun = bare is not null && bareSystem is null ? MeasureSystemPrompt(bare) : Task.FromResult(bareSystem);
                var result = await run(spec, timeout, lifetime.Token);
                bareSystem = await bareRun;
                if (bare is not null)
                    lock (gate) { entry.BareSystemPrompt = bareSystem; entry.BareFingerprint = bareSystem is null ? null : bareFingerprint; }
                if (result.LaunchFailed) error = $"Could not run {spec.Binary}: {result.Err.Trim()}";
                else if (result.TimedOut) error = $"claude /context did not finish within {timeout.TotalSeconds:0} s.";
                else if ((breakdown = ContextReport.ParseJson(result.Out)) is null)
                    error = result.Err.Trim() is { Length: > 0 } stderr ? stderr : "Claude Code printed no context report.";
                else
                {
                    breakdown = ContextReport.Normalise(breakdown, spec.Cwd, spec.Inputs);
                    if (bareSystem is { } without && SystemPrompt(breakdown) is { } with)
                        breakdown = breakdown with { AppendedPromptTokens = Math.Max(0, with - without) };
                }
            }
            catch (OperationCanceledException)
            {
                lock (gate) entry.Running = null;
                return;
            }
            catch (Exception failure) { error = failure.Message; }
            lock (gate)
            {
                entry.Running = null;
                entry.Fingerprint = fingerprint;
                entry.Error = error;
                if (breakdown is not null)
                {
                    entry.Breakdown = WithEarlier(entry, breakdown);
                    entry.MeasuredAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                }
            }
            finished(spec.WorkspaceId);
        });
    }

    private static long? SystemPrompt(ClaudeContextBreakdown breakdown) =>
        breakdown.Categories.FirstOrDefault(category => category.Name == "System prompt")?.Tokens;

    // A failed bare run only leaves the appended prompt unmeasured; the real run still reports.
    private async Task<long?> MeasureSystemPrompt(ContextRunSpec spec)
    {
        try
        {
            var result = await run(spec, timeout, lifetime.Token);
            return result is { LaunchFailed: false, TimedOut: false } && ContextReport.ParseJson(result.Out) is { } breakdown ? SystemPrompt(breakdown) : null;
        }
        catch (Exception failure) when (failure is not OperationCanceledException) { return null; }
    }

    /// <summary>
    /// Files changed: every entry reading one of them measures again once the burst has been quiet for the debounce,
    /// and only if its inputs really differ from what it last measured.
    /// </summary>
    public void Changed(IReadOnlyCollection<string> paths, string? workspaceId = null, bool all = false)
    {
        lock (gate)
            foreach (var entry in entries.Values)
            {
                if (entry.Breakdown is null && entry.Error is null && entry.Running is null) continue;
                var reads = all ? entry.Spec.WorkspaceId == workspaceId : paths.Any(path => entry.Spec.Inputs.Any(input =>
                    path == input || path.StartsWith(input.TrimEnd('/', '\\') + Path.DirectorySeparatorChar, StringComparison.Ordinal)));
                if (!reads) continue;
                Schedule(entry, debounce);
            }
    }

    /// <summary>
    /// The user changed the configuration through the host, in one workspace or (null) for all: what that changed is measured
    /// without waiting for the interval.
    /// </summary>
    public void Edited(string? workspaceId)
    {
        lock (gate)
            foreach (var entry in entries.Values)
            {
                if (workspaceId is not null && entry.Spec.WorkspaceId != workspaceId) continue;
                entry.StartedAt = null;
                Schedule(entry, debounce);
            }
    }

    /// <summary>Waits for every run under way, for the checks.</summary>
    public async Task IdleAsync()
    {
        while (true)
        {
            Task[] running;
            lock (gate) running = [.. entries.Values.Select(entry => entry.Running).OfType<Task>()];
            if (running.Length == 0) return;
            await Task.WhenAll(running);
        }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        lock (gate)
            foreach (var entry in entries.Values) { entry.Pending?.Dispose(); entry.Pending = null; }
    }
}