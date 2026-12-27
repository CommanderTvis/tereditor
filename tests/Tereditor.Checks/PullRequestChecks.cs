using System.Diagnostics;
using System.Net;

using Microsoft.Extensions.DependencyInjection;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.Host.Remote;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.GitHub.Host;

namespace Tereditor.Checks;

/// <summary>Open-PR lookup and PR opening against local bare origins and PATH shims for gh; nothing reaches a network.</summary>
internal static class PullRequestChecks
{
    /// <summary>The GitHub provider for a ProjectServices that runs without a plugin runtime, with tools run by the host's bounded runner.</summary>
    internal static RepoHostRoute? GitHubRoute(string url)
    {
        var provider = new GitHubProvider(async (tool, directory, args, timeout, environment, ct) =>
        {
            var result = await ChildProcess.RunAsync(tool, directory, args, timeout, ct, environment);
            return new(result.ExitCode, result.Output, result.Error);
        });
        return url.Length == 0 || provider.Recognizes(url) ? new("github", provider) : null;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task<string> Git(string cwd, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new IOException(await error);
        return await output;
    }

    internal const string GhShim = """
        #!/bin/bash
        echo "$@" >> "$SHIM_DIR/log"
        [ -f "$SHIM_DIR/hang" ] && { (sleep 30) & sleep 30; exit 0; }
        [ -f "$SHIM_DIR/slow" ] && sleep 1
        case "$1 $2" in
          "pr list") [ -f "$SHIM_DIR/fail-list" ] && exit 1; cat "$SHIM_DIR/pr.json" 2>/dev/null || echo '[]' ;;
          "pr create")
            echo '[{"number":7,"url":"https://github.com/o/r/pull/7","state":"OPEN"}]' > "$SHIM_DIR/pr.json"
            [ -f "$SHIM_DIR/fail-create" ] && exit 1
            echo https://github.com/o/r/pull/7 ;;
          "pr edit") exit 0 ;;
          "auth status") [ -f "$SHIM_DIR/unauth" ] && exit 1; exit 0 ;;
        esac
        """;

    /// <summary>The open pull request of the branch through the host's branch status.</summary>
    private static async Task<Tereditor.Host.Abstractions.PullRequest?> OpenReview(IProjectServices host, bool fresh) =>
        (await host.GetBranchStatusAsync(fresh))?.Review is { State: "open" } review ? review : null;

    private static int Calls(string shim, string text) =>
        File.Exists(Path.Combine(shim, "log")) ? File.ReadAllLines(Path.Combine(shim, "log")).Count(line => line.StartsWith(text, StringComparison.Ordinal)) : 0;

    internal static async Task<string> MakeRepo(string parent, string name, bool github)
    {
        var bare = Path.Combine(parent, name + ".git");
        var seed = Path.Combine(parent, name + "-seed");
        var work = Path.Combine(parent, name);
        Directory.CreateDirectory(seed);
        await Git(parent, "init", "--bare", "-b", "main", bare);
        await Git(seed, "init", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(seed, "a.txt"), "a\n");
        await Git(seed, "add", ".");
        await Git(seed, "commit", "-m", "Seed");
        await Git(seed, "remote", "add", "origin", bare);
        await Git(seed, "push", "origin", "main");
        await Git(parent, "clone", bare, work);
        await Git(work, "checkout", "-b", "feature");
        await File.WriteAllTextAsync(Path.Combine(work, "b.txt"), "b\n");
        await Git(work, "add", ".");
        await Git(work, "commit", "-m", "Add b");
        if (github)
        {
            await Git(work, "remote", "set-url", "origin", "https://github.com/o/r.git");
            await Git(work, "config", "url." + bare + ".pushInsteadOf", "https://github.com/o/r.git");
        }
        return work;
    }

    public static Task Run(string fixture) => OperatingSystem.IsWindows() ? Task.CompletedTask : RunShimmed(fixture);

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static async Task RunShimmed(string fixture)
    {
        var parent = Path.Combine(fixture, "pr-checks");
        var shim = Path.Combine(parent, "shim");
        var gitOnly = Path.Combine(parent, "git-only");
        Directory.CreateDirectory(shim);
        Directory.CreateDirectory(gitOnly);
        var gh = Path.Combine(shim, "gh");
        await File.WriteAllTextAsync(gh, GhShim.Replace("\n        ", "\n").TrimStart());
        File.SetUnixFileMode(gh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var gitPath = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Select(dir => Path.Combine(dir, "git")).First(File.Exists);
        File.CreateSymbolicLink(Path.Combine(gitOnly, "git"), gitPath);
        var config = Path.Combine(parent, "gitconfig");
        await File.WriteAllTextAsync(config, "[user]\n\tname = T\n\temail = t@example.com\n[commit]\n\tgpgsign = false\n[http]\n\tproxy = http://127.0.0.1:1\n");

        var saved = new[] { "PATH", "GIT_CONFIG_GLOBAL", "GIT_CONFIG_NOSYSTEM", "SHIM_DIR", "TEREDITOR_GH_OFFLINE", "GIT_SSH_COMMAND" }
            .ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", config);
            Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
            Environment.SetEnvironmentVariable("SHIM_DIR", shim);
            Environment.SetEnvironmentVariable("TEREDITOR_GH_OFFLINE", null);
            Environment.SetEnvironmentVariable("GIT_SSH_COMMAND", null);
            await Plain(parent, gitOnly);
            await ProviderOff(parent, shim, gitOnly);
            Environment.SetEnvironmentVariable("PATH", shim + ":" + gitOnly + ":/usr/bin:/bin");
            await GitHub(parent, shim, gitOnly);
            Console.WriteLine("PASS pull request lookup and opening through gh shims and bare origins, locally and over WebSocket RPC");
        }
        finally { foreach (var (name, value) in saved) Environment.SetEnvironmentVariable(name, value); }
    }

    /// <summary>Recognition, and the plain-remote outcome when no provider owns a GitHub remote: push still works and no gh is spawned.</summary>
    private static async Task ProviderOff(string parent, string shim, string gitOnly)
    {
        foreach (var url in new[] { "https://github.com/o/r.git", "git@github.com:o/r.git", "ssh://git@github.com/o/r" })
            Require(GitHubRoute(url) is { PluginId: "github" }, "A github.com remote must be recognized: " + url);
        foreach (var url in new[] { "https://gitlab.com/o/r.git", "https://github.example.com/o/r.git", "/tmp/bare.git", "https://github.com/o" })
            Require(GitHubRoute(url) is null, "Only github.com remotes belong to the GitHub provider: " + url);
        Environment.SetEnvironmentVariable("PATH", gitOnly);
        if (File.Exists(Path.Combine(shim, "log"))) File.Delete(Path.Combine(shim, "log"));
        var work = await MakeRepo(parent, "provider-off", github: true);
        IProjectServices host = new LocalProjectAdapter(new ProjectServices(work));
        await host.OpenProjectAsync(work);
        Require(await OpenReview(host, true) is null, "Without a provider a GitHub remote has no review.");
        var status = await host.GetBranchStatusAsync(true);
        Require(status is { HasOrigin: true, Provider: "", Review: null }, $"Without a provider the remote is plain: {status}.");
        var result = await host.OpenPrAsync(new("Title", true, "Body", false));
        Require(result.Action == "pushed" && Calls(shim, "") == 0, $"Open PR must only push without a provider, got {result.Action}.");
    }

    private static async Task Plain(string parent, string gitOnly)
    {
        Environment.SetEnvironmentVariable("PATH", gitOnly);
        var work = await MakeRepo(parent, "plain", github: false);
        var bare = Path.Combine(parent, "plain.git");
        IProjectServices host = new LocalProjectAdapter(new ProjectServices(work, repoHosts: GitHubRoute));
        await host.OpenProjectAsync(work);
        Require(await OpenReview(host, true) is null, "A non-GitHub origin must have no open review.");
        var draft = await host.PreviewPrAsync();
        Require(draft.Title == "feature" && draft.Body == "- Add b", $"Unexpected draft: {draft}.");

        await File.WriteAllTextAsync(Path.Combine(work, "dirty.txt"), "x");
        var pushed = await host.OpenPrAsync(new("t", false, "", false));
        Require(pushed.Action == "pushed" && pushed.DirtyFiles == 1, "A non-GitHub origin should only push, reporting dirty files.");
        Require((await Git(bare, "rev-parse", "refs/heads/feature")).Trim() == (await Git(work, "rev-parse", "HEAD")).Trim(), "The branch did not reach origin.");

        var mainBefore = (await Git(bare, "rev-parse", "refs/heads/main")).Trim();
        await Git(work, "checkout", "main");
        await Git(work, "commit", "--allow-empty", "-m", "Local main work");
        try { await host.OpenPrAsync(new("t", false, "", false)); throw new InvalidOperationException("The default branch was pushed."); }
        catch (InvalidOperationException error) when (error.Message.Contains("default branch", StringComparison.Ordinal)) { }
        Require((await Git(bare, "rev-parse", "refs/heads/main")).Trim() == mainBefore, "Origin's default branch moved.");

        await Git(work, "checkout", "feature");
        await Git(work, "remote", "set-head", "origin", "-d");
        var featureBefore = (await Git(bare, "rev-parse", "refs/heads/feature")).Trim();
        await Git(work, "commit", "--allow-empty", "-m", "More");
        try { await host.OpenPrAsync(new("t", false, "", false)); throw new InvalidOperationException("A non-origin base was accepted."); }
        catch (InvalidOperationException error) when (error.Message.Contains("not on origin", StringComparison.Ordinal)) { }
        Require((await Git(bare, "rev-parse", "refs/heads/feature")).Trim() == featureBefore, "A rejected base still pushed.");
    }

    private sealed class FixedProvider(int number) : RepoHostProvider
    {
        public override bool Recognizes(string remoteUrl) => true;
        public override ValueTask<RepoHostSignIn> SignInAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public override ValueTask<Tereditor.Plugins.Api.Host.PullRequest?> FindAsync(RepoHostBranch branch, CancellationToken cancellationToken) =>
            ValueTask.FromResult<Tereditor.Plugins.Api.Host.PullRequest?>(new(number, "T", "https://forge.test/" + number, "open", false, "", "", "", [], true));
        public override ValueTask<RepoHostOutcome> CreateOrUpdateAsync(RepoHostBranch branch, RepoHostRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override ValueTask ReadyAsync(RepoHostBranch branch, Tereditor.Plugins.Api.Host.PullRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override ValueTask ReopenAsync(RepoHostBranch branch, Tereditor.Plugins.Api.Host.PullRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override ValueTask MergeAsync(RepoHostBranch branch, Tereditor.Plugins.Api.Host.PullRequest request, string method, string head, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override string CompareUrl(RepoHostBranch branch, RepoHostRequest request) => "";
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static async Task GitHub(string parent, string shim, string gitOnly)
    {
        var work = await MakeRepo(parent, "hub", github: true);
        var bare = Path.Combine(parent, "hub.git");
        IProjectServices host = new LocalProjectAdapter(new ProjectServices(work, repoHosts: GitHubRoute));
        await host.OpenProjectAsync(work);
        var found = "[{\"number\":7,\"url\":\"https://github.com/o/r/pull/7\",\"state\":\"OPEN\"}]";

        // Lookup: empty answers are cached, fresh bypasses, failures and non-https links are not served.
        Require(await OpenReview(host, false) is null, "No pull request expected yet.");
        await File.WriteAllTextAsync(Path.Combine(shim, "pr.json"), found);
        Require(await OpenReview(host, false) is null && Calls(shim, "pr list") == 1, "A repeated lookup within the TTL must be served from cache.");
        var review = await OpenReview(host, true);
        Require(review is { Number: 7, Url: "https://github.com/o/r/pull/7" } && Calls(shim, "pr list") == 2, "A fresh lookup must bypass the cache.");
        await File.WriteAllTextAsync(Path.Combine(shim, "pr.json"), found.Replace("https://", "javascript://"));
        Require(await OpenReview(host, true) is null, "A non-https url must be dropped.");
        await File.WriteAllTextAsync(Path.Combine(shim, "pr.json"), found);
        await File.WriteAllTextAsync(Path.Combine(shim, "fail-list"), "");
        Require(await OpenReview(host, true) is null, "A failing gh must degrade to no review.");
        File.Delete(Path.Combine(shim, "fail-list"));
        Require(await OpenReview(host, false) is { Number: 7 }, "A failure must not be cached.");

        // The answer belongs to the provider that gave it: with that one off, another provider of the same remote is asked at once.
        var owner = new RepoHostRoute("first", new FixedProvider(31));
        IProjectServices switched = new LocalProjectAdapter(new ProjectServices(work, repoHosts: _ => owner));
        await switched.OpenProjectAsync(work);
        await Git(work, "checkout", "-b", "two-forges");
        Require(await OpenReview(switched, false) is { Number: 31 }, "The first provider answers.");
        owner = new("second", new FixedProvider(32));
        Require(await OpenReview(switched, false) is { Number: 32 }, "A provider that is off still answers for the remote.");
        await Git(work, "checkout", "feature");

        // Concurrent lookups share one gh call.
        await File.WriteAllTextAsync(Path.Combine(shim, "slow"), "");
        File.Delete(Path.Combine(shim, "log"));
        await Git(work, "checkout", "-b", "other");
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ => await OpenReview(host, true)));
        Require(Calls(shim, "pr list") == 1, $"Concurrent lookups ran gh {Calls(shim, "pr list")} times.");
        await Git(work, "checkout", "feature");
        File.Delete(Path.Combine(shim, "slow"));

        // A hung gh whose grandchild keeps the pipe open is killed within the budget.
        await File.WriteAllTextAsync(Path.Combine(shim, "hang"), "");
        var clock = Stopwatch.StartNew();
        Require(await OpenReview(host, true) is null && clock.Elapsed < TimeSpan.FromSeconds(14), "A hung gh was not stopped in time.");
        File.Delete(Path.Combine(shim, "hang"));

        // Opening: an existing pull request is edited by number, the title only when edited.
        File.Delete(Path.Combine(shim, "log"));
        var updated = await host.OpenPrAsync(new("New title", false, "Body", false));
        var edit = File.ReadAllLines(Path.Combine(shim, "log")).Single(line => line.StartsWith("pr edit", StringComparison.Ordinal));
        Require(updated is { Action: "updated", Number: 7 } && edit.StartsWith("pr edit 7", StringComparison.Ordinal) && !edit.Contains("--title", StringComparison.Ordinal),
            "An untouched title must not be sent when updating.");
        await host.OpenPrAsync(new("New title", true, "Body", false));
        Require(File.ReadAllLines(Path.Combine(shim, "log")).Any(line => line.StartsWith("pr edit 7", StringComparison.Ordinal) && line.Contains("--title New title", StringComparison.Ordinal)),
            "An edited title must be sent.");
        Require((await Git(bare, "rev-parse", "refs/heads/feature")).Trim() == (await Git(work, "rev-parse", "HEAD")).Trim(), "Opening did not push the branch.");
        Require((await OpenReview(host, true))?.Unpushed == 0, "Unpushed commits should be zero after a push.");

        // Creating names the base explicitly, and a create that failed after succeeding is still created.
        File.Delete(Path.Combine(shim, "pr.json"));
        File.Delete(Path.Combine(shim, "log"));
        var created = await host.OpenPrAsync(new("T", false, "B", true));
        Require(created is { Action: "created", Number: 7 } && File.ReadAllText(Path.Combine(shim, "log")).Contains("pr create --base main --head feature", StringComparison.Ordinal) &&
            File.ReadAllText(Path.Combine(shim, "log")).Contains("--draft", StringComparison.Ordinal), "Create must pass an explicit base and honor draft.");
        File.Delete(Path.Combine(shim, "pr.json"));
        await File.WriteAllTextAsync(Path.Combine(shim, "fail-create"), "");
        Require((await host.OpenPrAsync(new("T", false, "B", false))).Action == "created", "A failed create followed by a found pull request must report created.");
        File.Delete(Path.Combine(shim, "fail-create"));

        // gh failure falls back to a compare link with a capped body and the problem.
        File.Delete(Path.Combine(shim, "pr.json"));
        await File.WriteAllTextAsync(Path.Combine(shim, "fail-list"), "");
        await File.WriteAllTextAsync(Path.Combine(shim, "unauth"), "");
        var compare = await host.OpenPrAsync(new("T", false, new string('a', 6000), false));
        Require(compare.Action == "compare" && compare.Problem == "unauthenticated" && compare.Url.StartsWith("https://github.com/o/r/compare/main...feature?quick_pull=1", StringComparison.Ordinal) &&
            compare.Url.Contains(new string('a', 4000), StringComparison.Ordinal) && !compare.Url.Contains(new string('a', 4001), StringComparison.Ordinal), "Unexpected compare fallback: " + compare);
        File.Delete(Path.Combine(shim, "fail-list"));
        File.Delete(Path.Combine(shim, "unauth"));

        // The offline seam never calls gh; a missing gh is reported as missing.
        File.Delete(Path.Combine(shim, "log"));
        Environment.SetEnvironmentVariable("TEREDITOR_GH_OFFLINE", "1");
        Require((await host.OpenPrAsync(new("T", false, "", false))).Action == "compare" && Calls(shim, "pr") == 0, "Offline mode must not call gh.");
        Environment.SetEnvironmentVariable("TEREDITOR_GH_OFFLINE", null);
        var path = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", gitOnly);
        try { Require((await host.OpenPrAsync(new("T", false, "", false))).Problem == "missing", "A missing gh must be reported."); }
        finally { Environment.SetEnvironmentVariable("PATH", path); }

        // A rejected SSH login is classified instead of surfacing as a generic failure.
        var key = Path.Combine(parent, "deny-ssh");
        await File.WriteAllTextAsync(key, "#!/bin/bash\necho 'git@github.com: Permission denied (publickey).' >&2\nexit 255\n");
        File.SetUnixFileMode(key, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await Git(work, "config", "url.ssh://git@github.com/o/r.git.pushInsteadOf", "https://github.com/o/r.git");
        await Git(work, "config", "--unset", "url." + bare + ".pushInsteadOf");
        Environment.SetEnvironmentVariable("GIT_SSH_COMMAND", key);
        Require((await host.OpenPrAsync(new("T", false, "", false))).Action == "authFailed", "An SSH authentication failure must be classified.");
        Environment.SetEnvironmentVariable("GIT_SSH_COMMAND", null);
        await Git(work, "config", "--unset", "url.ssh://git@github.com/o/r.git.pushInsteadOf");
        await Git(work, "config", "url." + bare + ".pushInsteadOf", "https://github.com/o/r.git");

        // The remote adapter returns what the local one does.
        await File.WriteAllTextAsync(Path.Combine(shim, "pr.json"), found);
        await using var server = RemoteServer.Create(work, IPAddress.Loopback, 0, "pr-test");
        await server.StartAsync();
        // The host starts its plugins in the background; until the GitHub plugin is active no provider owns the remote.
        await server.Services.GetRequiredService<Tereditor.Host.Core.Plugins.PluginRuntime>().Started;
        var address = server.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features
            .Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.Single();
        using var remote = new RemoteProjectAdapter(new Uri(address), "pr-test");
        await remote.OpenProjectAsync(work);
        var overWire = await OpenReview(remote, true);
        var direct = await OpenReview(host, true);
        Require(overWire is not null && direct is not null && overWire with { MergeMethods = [] } == direct with { MergeMethods = [] } && overWire.MergeMethods.SequenceEqual(direct.MergeMethods), "Remote open review differs.");
        Require(await remote.PreviewPrAsync() == await host.PreviewPrAsync(), "Remote draft differs.");
        var request = new PrRequest("T", false, "B", false);
        Require(await remote.OpenPrAsync(request) == await host.OpenPrAsync(request), "Remote pull request result differs.");
        await server.StopAsync();
    }
}