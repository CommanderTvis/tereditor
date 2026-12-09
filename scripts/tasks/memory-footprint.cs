#!/usr/bin/env dotnet
// `scripts/mise run memory-footprint [--label NAME] [--settle MINUTES] [--print] [TEREDITOR_MEMORY_*=VALUE ...]`: runs the
// instrumented NativeAOT app (scripts/mise run instrumented-native --no-run builds it) with the chosen memory switches, records the
// Tereditor-Memory and runtime counters from launch, takes `footprint` and `vmmap -summary` after the settle time (default 7 minutes),
// then waits for you to quit the app and prints one table of every recorded run, so a baseline and a switched run sit side by side.
// `--table` only prints the table; `--clear` deletes the recorded runs. Records go to artifacts/memory-footprint (git-ignored).
// macOS only for a run (footprint and vmmap are macOS tools); --print and --table work anywhere. Agents never run it without --print.
#:include ../lib/Tasks.cs
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Tasks;

return Guard(() =>
{
    var records = At("artifacts", "memory-footprint");
    if (args.Contains("--clear"))
    {
        DeleteAll(records);
        Console.WriteLine("Deleted the recorded runs.");
        return 0;
    }
    if (args.Contains("--table")) return PrintTable(records);
    var print = args.Contains("--print");
    string? label = null;
    var settle = 7.0;
    var switches = new SortedDictionary<string, string>(StringComparer.Ordinal);
    for (var index = 0; index < args.Length; index++)
    {
        var argument = args[index];
        if (argument == "--print") continue;
        if (argument == "--label" && index + 1 < args.Length) label = args[++index];
        else if (argument == "--settle" && index + 1 < args.Length && double.TryParse(args[++index], NumberStyles.Float, CultureInfo.InvariantCulture, out var minutes) && minutes >= 1) settle = minutes;
        else if (argument.Split('=', 2) is [var name, var value] && name.StartsWith("TEREDITOR_MEMORY_", StringComparison.Ordinal)) switches[name] = value;
        else throw new TaskFailure($"Unknown argument '{argument}'. Use --label NAME, --settle MINUTES, --print, --table, --clear or TEREDITOR_MEMORY_*=VALUE (scripts/README.md, Memory switches).");
    }
    label ??= switches.Count == 0 ? "baseline" : string.Join('+', switches.Select(pair => pair.Key["TEREDITOR_MEMORY_".Length..].ToLowerInvariant() + "-" + pair.Value));
    if (label.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || label.Contains(' ')) throw new TaskFailure($"The label '{label}' must be a plain file name.");
    var executable = At("artifacts", "instrumented-native", "tereditor.app", "Contents", "MacOS", AppExecutable);
    var counters = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tereditor", "diag-tools", "dotnet-counters");
    var duration = TimeSpan.FromMinutes(settle + 1);
    string[] collect = ["collect", "--process-id", "<pid>", "--refresh-interval", "5", "--duration", duration.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture),
        "--format", "json", "-o", Path.Combine(records, label + "-counters.json"), "--counters", "System.Runtime,Tereditor-Memory"];
    if (print)
    {
        Console.WriteLine($"{string.Join(' ', switches.Select(pair => $"{pair.Key}={pair.Value}"))} {executable}".TrimStart());
        Console.WriteLine($"{counters} {string.Join(' ', collect)}");
        Console.WriteLine($"(after {settle.ToString(CultureInfo.InvariantCulture)} min) footprint <pid> > {Path.Combine(records, label + "-footprint.txt")}");
        Console.WriteLine($"(after {settle.ToString(CultureInfo.InvariantCulture)} min) vmmap -summary <pid> > {Path.Combine(records, label + "-vmmap.txt")}");
        Console.WriteLine($"(after you quit the app) the table of every run in {records}");
        return 0;
    }
    if (!OperatingSystem.IsMacOS()) throw new TaskFailure("A footprint run needs macOS (footprint, vmmap). --print and --table work anywhere.");
    if (!File.Exists(executable)) throw new TaskFailure($"No instrumented build at {executable}. Build it with: scripts/mise run instrumented-native --no-run");
    if (!File.Exists(counters)) throw new TaskFailure($"No dotnet-counters at {counters}. Install it with: dotnet tool install dotnet-counters --tool-path ~/.tereditor/diag-tools");
    Directory.CreateDirectory(records);

    var app = new ProcessStartInfo(executable) { UseShellExecute = false };
    app.Environment["TEREDITOR_ROOT"] = Env("TEREDITOR_ROOT") ?? Root;
    foreach (var name in Environment.GetEnvironmentVariables().Keys.OfType<string>().Where(name => name.StartsWith("TEREDITOR_MEMORY_", StringComparison.Ordinal)))
        app.Environment.Remove(name); // only the switches named on this command line
    foreach (var (name, value) in switches) app.Environment[name] = value;
    foreach (var name in new[] { "CLAUDECODE", "CLAUDE_CODE_ENTRYPOINT", "CLAUDE_CODE_SESSION_ID" }) app.Environment.Remove(name);
    using var process = Process.Start(app) ?? throw new TaskFailure("Cannot start the app.");
    var pid = process.Id.ToString(CultureInfo.InvariantCulture);
    Console.WriteLine($"Run '{label}' started (pid {pid}). Use the app as you usually do for about {Math.Max(1, settle - 3).ToString("0", CultureInfo.InvariantCulture)} minutes, then leave it alone; the footprint is taken {settle.ToString(CultureInfo.InvariantCulture)} minutes after launch.");
    // The diagnostics socket appears once the runtime is up; dotnet-counters fails rather than waits for it.
    Process? recorder = null;
    for (var attempt = 0; attempt < 30 && recorder is null && !process.HasExited; attempt++)
    {
        Thread.Sleep(TimeSpan.FromSeconds(1));
        if (!Directory.EnumerateFiles(Path.GetTempPath(), $"dotnet-diagnostic-{pid}-*").Any()) continue;
        recorder = Process.Start(new ProcessStartInfo(counters, collect.Select(part => part == "<pid>" ? pid : part)) { UseShellExecute = false, RedirectStandardOutput = true });
        recorder?.StandardOutput.ReadToEndAsync(); // keep its progress line off the console
    }
    if (recorder is null) Console.Error.WriteLine("No diagnostics socket appeared: is this the instrumented build? The run continues with footprint only.");
    var started = Stopwatch.StartNew();
    while (!process.HasExited && started.Elapsed < TimeSpan.FromMinutes(settle)) Thread.Sleep(TimeSpan.FromSeconds(1));
    if (process.HasExited) throw new TaskFailure("The app quit before the footprint was taken; nothing was recorded.");
    File.WriteAllText(Path.Combine(records, label + "-footprint.txt"), Capture("footprint", [pid], discardError: true).Output);
    File.WriteAllText(Path.Combine(records, label + "-vmmap.txt"), Capture("vmmap", ["-summary", pid], discardError: true).Output);
    File.WriteAllText(Path.Combine(records, label + "-switches.txt"), string.Join('\n', switches.Select(pair => $"{pair.Key}={pair.Value}")) + "\n");
    Console.WriteLine("Footprint taken. Waiting for the counters to finish, then quit the app (Cmd+Q) to see the table.");
    recorder?.WaitForExit();
    process.WaitForExit();
    return PrintTable(records);
});

// One column per recorded run: the counters' last values at the settled point, and footprint's own total.
static int PrintTable(string records)
{
    if (!Directory.Exists(records) || !Directory.EnumerateFiles(records, "*-footprint.txt").Any())
    {
        Console.WriteLine($"No recorded runs in {records}.");
        return 0;
    }
    (string Key, string Label)[] rows =
    [
        ("footprint (tool)", "Physical footprint, footprint's total (MB)"),
        ("Physical footprint (macOS)", "Physical footprint, counter (MB)"),
        ("Owned graphics memory (macOS)", "Owned graphics memory (MB)"),
        ("GC committed now", "GC committed (MB)"),
        ("GC Heap Size", "GC heap size (MB)"),
        ("Skia GPU memory it owns", "Skia GPU owned (MB)"),
        ("Skia GPU resource cache in use", "Skia GPU cache in use (MB)"),
        ("Skia GPU resource cache limit", "Skia GPU cache limit (MB)"),
        ("Skia GPU textures and render targets", "Skia GPU textures (MB)"),
        ("Skia GPU buffers it owns", "Skia GPU buffers (MB)"),
        ("Skia GPU textures of exactly 4 MiB", "Skia 4 MiB textures"),
        ("Skia GPU buffers of exactly 32 KiB", "Skia 32 KiB buffers"),
        ("Skia probe draws", "Skia probe draws"),
        ("Skia GPU memory the last idle purge freed", "Last idle GPU purge freed (MB)"),
        ("Idle GPU purges since launch", "Idle GPU purges"),
        ("Opacity mask layers shown", "Mask layers shown, upper bound (MB)"),
        ("Scroll views with a curtain mask shown", "Curtain masks shown"),
        ("Scroll views with curtain overlays shown", "Curtain overlays shown"),
        ("Skia resource cache (CPU)", "Skia CPU cache (MB)"),
        ("Skia resource cache limit (CPU)", "Skia CPU cache limit (MB)"),
        ("Skia glyph cache (CPU)", "Skia glyph cache (MB)"),
        ("Ghostty render targets", "Ghostty targets and kept frames (MB)"),
        ("Ghostty font atlas textures", "Ghostty atlas textures (MB)"),
        ("Ghostty cell and uniform buffers", "Ghostty buffers (MB)"),
        ("Ghostty surfaces holding a swap chain", "Ghostty swap chains"),
        ("Ghostty texture views alive", "Ghostty views"),
        ("Ghostty texture views shown", "Ghostty views shown"),
        ("Terminal replay and resume buffers", "Terminal replay buffers (MB)"),
    ];
    var runs = Directory.EnumerateFiles(records, "*-footprint.txt").Order(StringComparer.Ordinal)
        .Select(path => Path.GetFileName(path)[..^"-footprint.txt".Length]).ToList();
    var columns = new List<Dictionary<string, double>>();
    foreach (var run in runs)
    {
        var values = ReadCounters(Path.Combine(records, run + "-counters.json"));
        var footprint = File.ReadAllText(Path.Combine(records, run + "-footprint.txt"));
        if (System.Text.RegularExpressions.Regex.Match(footprint, @"Footprint:\s*([\d.]+)\s*([KMG])B") is { Success: true } total)
            values["footprint (tool)"] = double.Parse(total.Groups[1].Value, CultureInfo.InvariantCulture) * total.Groups[2].Value switch { "K" => 1.0 / 1024, "G" => 1024, _ => 1 };
        columns.Add(values);
    }
    var width = Math.Max(10, runs.Max(run => run.Length) + 2);
    Console.WriteLine();
    Console.WriteLine($"{"",-44}{string.Concat(runs.Select(run => run.PadLeft(width)))}");
    foreach (var (key, title) in rows)
        Console.WriteLine($"{title,-44}{string.Concat(columns.Select(values => (Find(values, key) is { } value && !double.IsNaN(value) ? value.ToString("0.0", CultureInfo.InvariantCulture) : "-").PadLeft(width)))}");
    foreach (var run in runs)
        if (File.Exists(Path.Combine(records, run + "-switches.txt")) && File.ReadAllText(Path.Combine(records, run + "-switches.txt")).Trim() is { Length: > 0 } on)
            Console.WriteLine($"{run}: {on.Replace('\n', ' ')}");
    Console.WriteLine($"\nSend this table and the files in {records} (footprint, vmmap and counters of each run).");
    return 0;
}

// A row's key is the start of the counter's display name, so a longer name (", upper bound ...") still matches.
static double? Find(Dictionary<string, double> values, string key) =>
    values.TryGetValue(key, out var exact) ? exact : values.Where(pair => pair.Key.StartsWith(key, StringComparison.Ordinal)).Select(pair => (double?)pair.Value).FirstOrDefault();

// dotnet-counters' JSON: an Events array whose entries name the counter by its display name (with the unit appended) and carry a
// value; the last one of each name is the settled reading.
static Dictionary<string, double> ReadCounters(string path)
{
    var values = new Dictionary<string, double>(StringComparer.Ordinal);
    if (!File.Exists(path)) return values;
    // dotnet-counters 10 writes an empty capture as `"Events": ]`, and a run cut short leaves the array unclosed; a counter
    // that has no reading (the macOS ones elsewhere) may come out as NaN, which JSON has no word for.
    var text = File.ReadAllText(path);
    text = System.Text.RegularExpressions.Regex.Replace(text, @"""Events""\s*:\s*\]", "\"Events\": []");
    text = System.Text.RegularExpressions.Regex.Replace(text, @":\s*""?-?(NaN|Infinity)""?(?=\s*[,}])", ": null");
    var root = Parse(text) ?? (text.LastIndexOf('}') is var last and > 0 ? Parse(text[..(last + 1)] + "]}") : null);
    foreach (var item in root?["Events"]?.AsArray() ?? [])
        if (item?["name"]?.GetValue<string>() is { } name && item["value"] is JsonValue value && value.TryGetValue<double>(out var number))
        {
            // The display name carries the unit: "(MB)" as the table shows it, "(B)" for runtime sizes in bytes.
            var bytes = name.EndsWith(" (B)", StringComparison.Ordinal);
            var key = name.EndsWith(" (MB)", StringComparison.Ordinal) ? name[..^5] : bytes ? name[..^4] : name;
            values[key] = bytes ? number / 1048576 : number;
        }
    return values;
}

static JsonNode? Parse(string text)
{
    try { return JsonNode.Parse(text); }
    catch (JsonException) { return null; }
}
