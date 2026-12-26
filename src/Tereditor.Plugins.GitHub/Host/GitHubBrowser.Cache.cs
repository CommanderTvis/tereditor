using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.GitHub.Host;

/// <summary>
/// The saved copy of GitHub answers goes through the shared <see cref="ForgeAnswers"/> (stale while revalidate); GitHub supplies the fetches
/// and the scope: the gh login and the repository of the remote the request names.
/// </summary>
public sealed partial class GitHubBrowser
{
    private static readonly TimeSpan AccountTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FallbackAccountTtl = TimeSpan.FromMinutes(1);

    private sealed record Account(string? Login, long At, TimeSpan Ttl);

    private Account? account;
    private readonly ConcurrentDictionary<string, (string? Slug, long At)> remotes = new();

    public Task<ForgeList> ListAsync(string directory, ForgeListParams p, CancellationToken ct) =>
        answers.ListAsync(token => ScopeAsync(directory, p.Remote, token), p, (q, token) => FetchListAsync(directory, q, token), ct);

    public Task<ForgeDetail> DetailAsync(string directory, ForgeDetailParams p, CancellationToken ct) =>
        answers.DetailAsync(token => ScopeAsync(directory, p.Remote, token), p, (q, token) => FetchDetailAsync(directory, q, token), ct);

    public Task<ForgeView> ViewAsync(string directory, ForgeViewParams p, CancellationToken ct) =>
        answers.ViewAsync(token => ScopeAsync(directory, p.Remote, token), p, (q, token) => FetchViewAsync(directory, q, token), ct);

    /// <summary>Bytes the local copy takes on disk.</summary>
    public async Task<long> CacheSizeAsync() => (cache is null ? 0 : await cache.SizeAsync()) + (avatars is null ? 0 : await avatars.SizeAsync());

    /// <summary>Deletes the local copy; returns the bytes freed. Works while the cache is switched off.</summary>
    public async Task<long> ClearCacheAsync() => (cache is null ? 0 : await cache.ClearAsync()) + (avatars is null ? 0 : await avatars.ClearAsync());

    /// <summary>One avatar image: the saved copy at once, else fetched and saved; null when the address is not allowed or the fetch failed.</summary>
    public Task<byte[]?> AvatarAsync(string url, CancellationToken ct) => avatars is null ? Task.FromResult<byte[]?>(null) : avatars.GetAsync(url, ct);

    /// <summary>The gh login and the repository of the named remote, or null when either is unknown (then nothing is cached).</summary>
    private async Task<ForgeScope?> ScopeAsync(string directory, string remote, CancellationToken ct)
    {
        try
        {
            var login = await LoginAsync(directory, ct);
            var slug = await RemoteSlugAsync(directory, remote, ct);
            return login is null || slug is null ? null : new ForgeScope(login, slug);
        }
        catch (Exception error) when (error is IOException or TimeoutException or Win32Exception) { return null; }
    }

    /// <summary>The signed-in login (gh api user); offline, the active account that gh auth status lists, so the saved copy still opens.</summary>
    private async Task<string?> LoginAsync(string directory, CancellationToken ct)
    {
        var current = account;
        if (current is { Login: not null } && Environment.TickCount64 - current.At < current.Ttl.TotalMilliseconds) return current.Login;
        string? login = null;
        var ttl = AccountTtl;
        try
        {
            var result = await run("gh", directory, ["api", "user", "--jq", ".login"], TimeSpan.FromSeconds(6), GhEnvironment, ct);
            if (result.ExitCode == 0 && result.Output.Trim() is { Length: > 0 } name) login = name;
        }
        catch (Exception error) when (error is TimeoutException or IOException) { }
        if (login is null)
        {
            ttl = FallbackAccountTtl;
            var status = await run("gh", directory, ["auth", "status"], TimeSpan.FromSeconds(8), GhEnvironment, ct);
            login = ActiveAccount(status.Output + "\n" + status.Error);
        }
        account = new(login, Environment.TickCount64, ttl);
        return login;
    }

    /// <summary>The account gh marks active (or the only one) in the text of gh auth status.</summary>
    internal static string? ActiveAccount(string text)
    {
        string? last = null, first = null;
        foreach (var line in text.Split('\n'))
        {
            if (AccountLine().Match(line) is { Success: true } match) { last = match.Groups[1].Value; first ??= last; }
            else if (last is not null && line.Contains("Active account: true", StringComparison.Ordinal)) return last;
        }
        return first;
    }

    /// <summary>The owner/name of a github.com remote, lower case, or null for another host or an unknown remote. Empty means origin.</summary>
    internal async Task<string?> RemoteSlugAsync(string directory, string remote, CancellationToken ct)
    {
        var name = RemoteName(remote);
        if (name is null) return null;
        var cacheKey = directory + "\0" + name;
        if (remotes.TryGetValue(cacheKey, out var known) && Environment.TickCount64 - known.At < RemoteTtl.TotalMilliseconds) return known.Slug;
        // The address it fetches from decides, else the first GitHub one it pushes to (a second URL or a pushurl).
        var urls = await UrlsAsync(directory, name, push: false, ct);
        var slug = urls.Select(Slug).FirstOrDefault(found => found is not null) ?? (await UrlsAsync(directory, name, push: true, ct)).Select(Slug).FirstOrDefault(found => found is not null);
        remotes[cacheKey] = (slug, Environment.TickCount64);
        return slug;
    }

    /// <summary>Forgets where a workspace's remotes point, when the Forge pane read them anew, so open tabs follow a changed remote at once.</summary>
    internal void RemotesListed(string directory, IReadOnlyList<ForgeRemote> listed)
    {
        foreach (var (key, known) in remotes)
            if (key.StartsWith(directory + "\0", StringComparison.Ordinal)
                && !listed.Any(remote => key == directory + "\0" + remote.Name && string.Equals(remote.Repo, known.Slug, StringComparison.OrdinalIgnoreCase)))
                remotes.TryRemove(key, out _);
    }

    private async Task<IReadOnlyList<string>> UrlsAsync(string directory, string name, bool push, CancellationToken ct)
    {
        var result = await run("git", directory, push ? ["remote", "get-url", "--push", "--all", name] : ["remote", "get-url", name], TimeSpan.FromSeconds(5), GhEnvironment, ct);
        return result.ExitCode == 0 ? result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
    }

    /// <summary>Whether origin fetches from somewhere else and only pushes to GitHub, so gh would look at another repository.</summary>
    private async Task<bool> PushOnlyAsync(string directory, CancellationToken ct) =>
        await UrlsAsync(directory, "origin", push: false, ct) is [var fetch, ..] && Slug(fetch) is null && await RemoteSlugAsync(directory, "", ct) is not null;

    /// <summary>The owner/name of a github.com remote URL, lower case; null for any other URL.</summary>
    internal static string? Slug(string url) => RemoteUrl().Match(url) is { Success: true } m ? (m.Groups[1].Value + "/" + m.Groups[2].Value).ToLowerInvariant() : null;

    /// <summary>The remote's name as git takes it, origin for an empty one; null for a name that could read as an option or a path trick.</summary>
    internal static string? RemoteName(string remote) =>
        remote.Length == 0 ? "origin" : RemoteNameRule().IsMatch(remote) && !remote.StartsWith('-') && !remote.Contains("..", StringComparison.Ordinal) ? remote : null;

    [GeneratedRegex(@"^[A-Za-z0-9._/-]{1,100}$")]
    private static partial Regex RemoteNameRule();

    [GeneratedRegex(@"account (\S+)")]
    private static partial Regex AccountLine();

    [GeneratedRegex(@"^(?:[a-z+]+://)?(?:[^@/\s]*@)?(?:www\.|ssh\.)?github\.com(?::\d+(?=/))?[:/]+([^/\s]+)/([^/\s]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex RemoteUrl();
}