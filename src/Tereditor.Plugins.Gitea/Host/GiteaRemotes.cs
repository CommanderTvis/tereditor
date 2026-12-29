using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.Gitea.Host;

/// <summary>
/// A git remote matched to a tea login: the repository (owner and name) and where the server's pages live (WebRoot: scheme, host, port and
/// path prefix of the login's address; WebHost: its host).
/// </summary>
public sealed record TeaTarget(TeaLogin Login, string Owner, string Name, string WebRoot, string WebHost)
{
    public string Slug => Owner + "/" + Name;

    /// <summary>The API path of the repository, each part escaped.</summary>
    public string Api => "/repos/" + Uri.EscapeDataString(Owner) + "/" + Uri.EscapeDataString(Name);

    /// <summary>The repository's web page.</summary>
    public string Url => WebRoot + "/" + Owner + "/" + Name;
}

/// <summary>A remote URL split into what matching needs. Kind is http (http or https) or ssh; user info is dropped.</summary>
public readonly record struct RemoteAddress(string Kind, string Scheme, string Host, int Port, string Path);

/// <summary>
/// Which git remotes are Gitea or Forgejo repositories: only those on a server the user signed in to with tea, so no unknown host is ever asked.
/// It keeps tea's logins (names, addresses and SSH hosts, never tokens) in memory and matches a remote to them without running anything, so the
/// host's synchronous recognition (H24) can ask at any time. Rules, stricter than tea's own prefix match:
/// <list type="bullet">
/// <item>http and https remotes: the login's scheme, host and port, and its path prefix (a server under <c>/gitea</c>), then exactly owner/name.</item>
/// <item>SSH remotes (<c>ssh://</c> and <c>user@host:path</c>): the login's SSH host (tea's <c>ssh_host</c>, else the login's host), or an SSH config
/// alias that <c>ssh -G</c> resolves to one of them; the SSH port is not compared, since it differs from the web port.</item>
/// <item>Several logins on one server: tea's default login wins, else the first in tea's order.</item>
/// </list>
/// </summary>
public sealed partial class GiteaRemotes(ToolRunner run, Tea tea)
{
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(60);

    // An answer that failed is not an answer: whoever waits for the logins next reads them again, but a tea that keeps failing is not run in a loop.
    private static readonly TimeSpan Failed = TimeSpan.FromSeconds(2);

    private volatile Snapshot current = new([], 0, null);
    private readonly ConcurrentDictionary<string, string?> aliases = new(StringComparer.OrdinalIgnoreCase);
    private Task? refreshing;
    // A run asked for while one was under way; its read has not started yet.
    private Task? queued;
    private readonly object gate = new();

    private sealed record Snapshot(IReadOnlyList<TeaLogin> Logins, long At, string? Problem);

    /// <summary>Raised on a pool thread when tea lists other logins than before.</summary>
    public event Action? Changed;

    /// <summary>The logins tea listed last.</summary>
    public IReadOnlyList<TeaLogin> Logins => current.Logins;

    /// <summary>Why tea's logins could not be read last time (tea missing, offline), or null.</summary>
    public string? Problem => current.Problem;

    /// <summary>Whether the logins were read at least once.</summary>
    public bool Loaded => current.At != 0;

    /// <summary>Hosts of the logins' web addresses, lower case: the only hosts avatars are fetched from (besides Gravatar).</summary>
    public bool IsLoginHost(string host) => current.Logins.Any(l => Uri.TryCreate(l.Url, UriKind.Absolute, out var u) && u.Host.Equals(host, StringComparison.OrdinalIgnoreCase));

    /// <summary>The login and repository of a remote URL, from what is already known; null when no login serves it. Starts a refresh when the logins are old.</summary>
    public TeaTarget? Match(string remoteUrl)
    {
        if (Environment.TickCount64 - current.At > Fresh.TotalMilliseconds) _ = RefreshAsync(CancellationToken.None);
        return Match(remoteUrl, current.Logins, alias => aliases.TryGetValue(alias, out var host) ? host : null);
    }

    /// <summary>
    /// Why these remotes, which no login serves, may still be Gitea's: tea's logins could not be read. Null when they were read, when tea is switched
    /// off or was never set up here, and for remotes on hosts that are known to run something else, so a person without tea is told nothing.
    /// </summary>
    public string? Unanswered(IEnumerable<string> urls) =>
        current.Problem is { } problem && !Tea.Offline && (problem != Tea.Missing || TeaConfig.Exists())
        && urls.Any(url => Parse(url) is { } address && !IsOther(address.Host)) ? problem : null;

    private static readonly HashSet<string> OtherForges = ["github.com", "ssh.github.com", "gitlab.com", "altssh.gitlab.com", "bitbucket.org", "altssh.bitbucket.org", "ssh.dev.azure.com", "dev.azure.com", "vs-ssh.visualstudio.com", "git.sr.ht"];

    /// <summary>Whether a host is known to run something other than Gitea or Forgejo.</summary>
    internal static bool IsOther(string host) => OtherForges.Contains(host.ToLowerInvariant());

    /// <summary>
    /// Reads tea's logins again unless they are fresh; callers share one run. With <paramref name="force"/> the answer is from a read
    /// that starts after the call: a run already under way may have looked before what the caller knows changed.
    /// </summary>
    public Task RefreshAsync(CancellationToken ct, bool force = false)
    {
        lock (gate)
        {
            if (!force && Environment.TickCount64 - current.At <= (current.Problem is null ? Fresh : Failed).TotalMilliseconds && current.At != 0) return Task.CompletedTask;
            if (queued is { } next) return next.WaitAsync(ct);
            if (refreshing is { IsCompleted: false } running) return (force ? queued = ReadAfterAsync(running) : running).WaitAsync(ct);
            return (refreshing = ReadAsync()).WaitAsync(ct);
        }
    }

    private async Task ReadAfterAsync(Task running)
    {
        // Yields even when the run has just ended, so the caller's assignment of queued comes first.
        await running.ConfigureAwait(ConfigureAwaitOptions.ForceYielding | ConfigureAwaitOptions.SuppressThrowing);
        Task read;
        lock (gate)
        {
            queued = null;
            read = refreshing = ReadAsync();
        }
        await read.ConfigureAwait(false);
    }

    private Task ReadAsync() => Task.Run(async () =>
    {
        var before = current.Logins;
        try { current = new(await tea.LoginsAsync(Path.GetTempPath(), CancellationToken.None), Environment.TickCount64, null); }
        catch (Exception error) when (error is IOException or TimeoutException or System.Text.Json.JsonException or InvalidOperationException)
        {
            current = new(current.Logins, Environment.TickCount64, error.Message);
        }
        if (!before.SequenceEqual(current.Logins)) Changed?.Invoke();
    });

    /// <summary>
    /// Resolves the SSH hosts of these remote URLs that match no login by name through <c>ssh -G</c>, which reads the SSH config and connects to
    /// nothing, so an alias such as <c>git@work:team/app</c> matches the login whose host it stands for. Each host is asked once per session.
    /// </summary>
    public async Task ResolveAliasesAsync(string directory, IEnumerable<string> urls, CancellationToken ct)
    {
        foreach (var url in urls)
        {
            if (Parse(url) is not { Kind: "ssh" } address || aliases.ContainsKey(address.Host) || !AliasName().IsMatch(address.Host)) continue;
            if (Match(url, current.Logins, _ => null) is not null) continue;
            string? resolved = null;
            try
            {
                var result = await run("ssh", directory, ["-G", address.Host], TimeSpan.FromSeconds(5), null, ct);
                if (result.ExitCode == 0)
                    resolved = result.Output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("hostname ", StringComparison.Ordinal))?["hostname ".Length..].Trim();
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or TimeoutException or IOException) { }
            aliases[address.Host] = resolved is { Length: > 0 } && !resolved.Equals(address.Host, StringComparison.OrdinalIgnoreCase) ? resolved : null;
        }
    }

    /// <summary>Matches one remote URL against logins by the rules above; <paramref name="alias"/> gives the host an SSH alias stands for.</summary>
    public static TeaTarget? Match(string remoteUrl, IReadOnlyList<TeaLogin> logins, Func<string, string?> alias)
    {
        if (Parse(remoteUrl) is not { } remote) return null;
        foreach (var login in logins.OrderBy(l => l.Default ? 0 : 1))
        {
            if (!Uri.TryCreate(login.Url, UriKind.Absolute, out var server) || server.Scheme is not ("http" or "https")) continue;
            var prefix = server.AbsolutePath.Trim('/');
            string path;
            if (remote.Kind == "http")
            {
                if (remote.Scheme != server.Scheme || !remote.Host.Equals(server.Host, StringComparison.OrdinalIgnoreCase) || remote.Port != server.Port) continue;
                path = remote.Path;
                if (prefix.Length > 0)
                {
                    if (!path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)) continue;
                    path = path[(prefix.Length + 1)..];
                }
            }
            else
            {
                var sshHost = login.SshHost.Length > 0 ? SshHostName(login.SshHost) : server.Host;
                var hosts = new[] { sshHost, server.Host };
                if (!hosts.Any(h => h.Equals(remote.Host, StringComparison.OrdinalIgnoreCase)) && !(alias(remote.Host) is { } real && hosts.Any(h => h.Equals(real, StringComparison.OrdinalIgnoreCase)))) continue;
                path = remote.Path;
            }
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || !Segment().IsMatch(parts[0]) || !Segment().IsMatch(parts[1])) continue;
            var root = server.GetLeftPart(UriPartial.Authority) + (prefix.Length > 0 ? "/" + prefix : "");
            return new(login, parts[0], parts[1], root, server.Host);
        }
        return null;
    }

    // tea fills ssh_host from the login's address when none was given, so it may carry the web port; only the name counts for SSH.
    private static string SshHostName(string sshHost)
    {
        var host = sshHost.Trim();
        if (host.StartsWith('[') && host.IndexOf(']') is > 0 and var end) return host[1..end];
        var colon = host.LastIndexOf(':');
        return colon > 0 && host.IndexOf(':') == colon ? host[..colon] : host;
    }

    /// <summary>Splits a remote URL: http(s) with host, port and path; ssh:// and scp-like user@host:path with host and path. Null for anything else (file paths, git://).</summary>
    public static RemoteAddress? Parse(string url)
    {
        url = url.Trim();
        if (url.Length == 0) return null;
        static string Clean(string path) => (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? path[..^4] : path).Trim('/');
        if (url.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host.Length == 0) return null;
            return uri.Scheme switch
            {
                "http" or "https" => new RemoteAddress("http", uri.Scheme, uri.Host, uri.Port, Clean(Uri.UnescapeDataString(uri.AbsolutePath))),
                "ssh" or "git+ssh" or "ssh+git" => new RemoteAddress("ssh", "ssh", uri.Host, uri.IsDefaultPort ? 22 : uri.Port, Clean(Uri.UnescapeDataString(uri.AbsolutePath))),
                _ => null
            };
        }
        if (ScpLike().Match(url) is { Success: true } scp) return new RemoteAddress("ssh", "ssh", scp.Groups[1].Value, 22, Clean(scp.Groups[2].Value));
        return null;
    }

    /// <summary>A short form of a remote URL for logs: kind, host and path, never user info.</summary>
    public static string Describe(string url) => Parse(url) is { } a ? a.Kind + " " + a.Host + (a.Kind == "http" ? ":" + a.Port.ToString(CultureInfo.InvariantCulture) : "") + "/" + a.Path : "a remote";

    [GeneratedRegex(@"^(?:[^@/\s]+@)?([A-Za-z0-9._-]+):(?!//)([^\s]+)$")]
    private static partial Regex ScpLike();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$")]
    private static partial Regex AliasName();

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex Segment();
}