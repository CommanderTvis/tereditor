#!/usr/bin/env dotnet
// Compares the TRX result files of several runs of the checks and names the flake candidates: cases whose outcome
// differs between runs, which includes a case that fails only under some case order. A case that fails in every run
// is reported apart as a plain failure. The report goes to the console and, under GitHub Actions, the step summary.
// Usage: dotnet run --file scripts/flaky-compare.cs -- <directory> [expected-runs]
// The directory holds one subdirectory per run (named run-<n>, optionally ending -seed-<seed>), each with the *.trx files
// of its shards (checks-<k>of<N>.trx). A shard that was canceled or timed out leaves no file for that run: its cases are
// "Not run" there, which is no outcome, and the report says how many runs each shard completed. A case absent from a
// shard file that is there (the run ended early, for example on a hung case) is "Missing", which counts as a difference.
// With expected-runs, a shard that completed fewer runs makes the report fail. A case seen in one run only is not compared.
// Exit code: 0 stable and complete, 1 flake candidates, failures or missing runs, 2 usage or fewer than two runs with results.
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

if (args.Length is < 1 or > 2 || !Directory.Exists(args[0]) || (args.Length == 2 && !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out _)))
{ Console.Error.WriteLine("usage: flaky-compare.cs -- <directory of run-<n> directories> [expected runs per shard]"); return 2; }

XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
var runs = Directory.GetDirectories(args[0]).Order(StringComparer.Ordinal).Select(path =>
{
    var name = Path.GetFileName(path);
    var seed = Regex.Match(name, @"-seed-(\d+)$") is { Success: true } match ? match.Groups[1].Value : null;
    var outcomes = new Dictionary<string, string>(StringComparer.Ordinal);
    var caseShards = new Dictionary<string, int>(StringComparer.Ordinal);
    var shards = new HashSet<int>();
    int? shardCount = null;
    foreach (var file in Directory.GetFiles(path, "*.trx", SearchOption.AllDirectories))
    {
        int? shardNumber = null;
        if (Regex.Match(Path.GetFileName(file), @"^checks-(\d+)of(\d+)\.trx$") is { Success: true } shard)
        {
            shardNumber = int.Parse(shard.Groups[1].Value, CultureInfo.InvariantCulture);
            shards.Add(shardNumber.Value);
            shardCount = int.Parse(shard.Groups[2].Value, CultureInfo.InvariantCulture);
        }
        foreach (var result in XDocument.Load(file).Descendants(ns + "UnitTestResult"))
        {
            var testName = (string)result.Attribute("testName")!;
            outcomes[testName] = (string)result.Attribute("outcome")!;
            if (shardNumber is { } owner) caseShards[testName] = owner;
        }
    }
    return (Name: name, Seed: seed, Outcomes: outcomes, CaseShards: caseShards, Shards: shards, ShardCount: shardCount);
}).Where(run => run.Outcomes.Count > 0).ToList();

var report = new StringBuilder();
static void Publish(StringBuilder report)
{
    Console.Write(report);
    if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary) File.AppendAllText(summary, report.ToString());
}

if (runs.Count < 2)
{
    report.AppendLine("### Flaky check candidates: no comparison").AppendLine();
    report.AppendLine(CultureInfo.InvariantCulture, $"Need result files from at least two runs; found {runs.Count} run(s) with results. The shard jobs ended before they finished two runs; see their logs.").AppendLine();
    Publish(report);
    return 2;
}

// Shard completion: a run counts for a shard when that shard's result file is there.
var shardTotal = runs.Select(run => run.ShardCount ?? 0).Max();
var completed = Enumerable.Range(1, shardTotal).ToDictionary(k => k, k => runs.Count(run => run.Shards.Contains(k)));
var expected = args.Length == 2 ? int.Parse(args[1], CultureInfo.InvariantCulture) : completed.Values.DefaultIfEmpty(0).Max();
var incomplete = completed.Where(pair => pair.Value < expected).ToList();

// A case belongs to the shard whose file lists it. Absent from a run whose file for that shard is missing: "Not run", no outcome.
// Absent from a run whose file is there: "Missing", a difference like any other (the run stopped early).
var shardOf = new Dictionary<string, int>(StringComparer.Ordinal);
foreach (var run in runs) foreach (var pair in run.CaseShards) shardOf.TryAdd(pair.Key, pair.Value);
var cases = runs.SelectMany(run => run.Outcomes.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
string Outcome(Dictionary<string, string> outcomes, HashSet<int> shards, string name) =>
    outcomes.TryGetValue(name, out var value) ? value : shardOf.TryGetValue(name, out var shard) && !shards.Contains(shard) ? "Not run" : "Missing";
var seen = cases.ToDictionary(name => name, name => runs.Select(run => Outcome(run.Outcomes, run.Shards, name)).Where(outcome => outcome != "Not run").ToList(), StringComparer.Ordinal);
var flaky = cases.Where(name => seen[name].Distinct().Count() > 1).ToList();
var failing = cases.Where(name => seen[name].Count >= 2 && seen[name].All(outcome => outcome == "Failed")).ToList();
var single = cases.Count(name => seen[name].Count < 2);

report.AppendLine(CultureInfo.InvariantCulture, $"### Flaky check candidates: {flaky.Count} of {cases.Count} cases, {runs.Count} runs").AppendLine();
report.AppendLine("Runs: " + string.Join(", ", runs.Select(run => run.Seed is null ? run.Name : $"{run.Name} (order seed {run.Seed})")) + ".").AppendLine();
report.AppendLine("Runs completed per shard: " + string.Join(", ", completed.Select(pair => $"shard {pair.Key}/{shardTotal}: {pair.Value} of {expected}")) + ".").AppendLine();
if (incomplete.Count > 0)
    report.AppendLine("Incomplete: " + string.Join(", ", incomplete.Select(pair => $"shard {pair.Key}/{shardTotal} finished {pair.Value} of {expected} runs")) + ". The others were canceled or timed out. Only the runs that finished are compared, so a flake may be hidden in the missing ones.").AppendLine();
if (single > 0) report.AppendLine(CultureInfo.InvariantCulture, $"{single} case(s) finished in one run only and could not be compared.").AppendLine();
if (flaky.Count > 0)
{
    report.AppendLine("A case below passed in some runs and did not in others. Reproduce with `--order-seed <seed>` of a failing run.").AppendLine();
    report.AppendLine("| Case | " + string.Join(" | ", runs.Select(run => run.Name)) + " |");
    report.AppendLine("| --- |" + string.Concat(runs.Select(_ => " --- |")));
    foreach (var name in flaky) report.AppendLine($"| `{name}` | " + string.Join(" | ", runs.Select(run => Outcome(run.Outcomes, run.Shards, name))) + " |");
    report.AppendLine();
}
if (failing.Count > 0)
{
    report.AppendLine($"Failed in every run (a real failure, not a flake): {string.Join(", ", failing.Select(name => $"`{name}`"))}.").AppendLine();
}
if (flaky.Count == 0 && failing.Count == 0) report.AppendLine("Every case had the same outcome in every run it finished in.").AppendLine();

Publish(report);
if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
    foreach (var name in flaky) Console.WriteLine($"::error title=Flake candidate::{name} changed outcome between runs");
return flaky.Count > 0 || failing.Count > 0 || incomplete.Count > 0 ? 1 : 0;
