using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Tereditor.Plugins.Forge;

namespace Tereditor.Plugins.Forge.Host;

/// <summary>The forge account and repository an answer belongs to; saved answers of one never reach the other.</summary>
public readonly record struct ForgeScope(string Account, string Repo);

/// <summary>
/// Stale while revalidate, shared by every forge. A request that holds no revision (a tab just opened) gets the saved answer at once,
/// marked as refreshing, while one fetch runs in the background and saves its result. The tab asks again; that call waits for the same
/// fetch and gets the fresh answer, or <c>Unchanged</c> when it matches what was shown. A failed fetch with a saved answer returns the
/// saved answer with the reason. Without a saved answer, without a scope, or with the cache off, the answer is the live one.
/// A forge supplies only the fetches and the scope (account and repository).
/// </summary>
public sealed class ForgeAnswers(ForgeCache? cache)
{
    private static readonly TimeSpan FlightKeep = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, (Task Task, long At)> flights = new();

    private sealed record Fetched<T>(T Full, ForgeCacheHit? Saved);

    private sealed record Codec<T>(Func<T, string?> Problem, Func<T, string> Revision, Func<T, bool> Cacheable, Func<T, string?, T> Trim, Func<T, ForgeCacheNote, T> Note,
        Func<T, string> Write, Func<string, T?> Read) where T : class;

    private static readonly Codec<ForgeList> ListCodec = new(l => l.Problem, l => l.Revision, _ => true,
        (l, have) => have == l.Revision ? l with { Unchanged = true, Items = [] } : l, (l, note) => l with { Cached = note },
        l => JsonSerializer.Serialize(l, ForgeJson.Default.ForgeList), s => Parse(s, ForgeJson.Default.ForgeList));

    private static readonly Codec<ForgeView> ViewCodec = new(v => v.Problem, v => v.Revision, _ => true,
        (v, have) => have == v.Revision ? v with { Unchanged = true, Rows = [], Cards = [], Runs = [], Groups = [] } : v, (v, note) => v with { Cached = note },
        v => JsonSerializer.Serialize(v, ForgeJson.Default.ForgeView), s => Parse(s, ForgeJson.Default.ForgeView));

    private static readonly Codec<ForgeDetail> DetailCodec = new(d => d.Problem, d => d.Revision, d => d.TimelineProblem is null,
        (d, have) => have == d.Revision ? d with { Unchanged = true, Body = "", Timeline = [] } : d, (d, note) => d with { Cached = note },
        d => JsonSerializer.Serialize(d, ForgeJson.Default.ForgeDetail), s => Parse(s, ForgeJson.Default.ForgeDetail));

    private static T? Parse<T>(string json, JsonTypeInfo<T> info) where T : class
    {
        try { return JsonSerializer.Deserialize(json, info); }
        catch (JsonException) { return null; }
    }

    /// <summary>The cache, when there is one and it is switched on.</summary>
    public ForgeCache? Cache => cache;

    /// <summary>An issue or change request list; <paramref name="fetch"/> asks the forge with no revision.</summary>
    public Task<ForgeList> ListAsync(Func<CancellationToken, Task<ForgeScope?>> scope, ForgeListParams p, Func<ForgeListParams, CancellationToken, Task<ForgeList>> fetch, CancellationToken ct) =>
        ServeAsync(scope, "list:" + p.Kind, p.Query.Trim() + "|" + Math.Clamp(p.Limit, 1, 100).ToString(CultureInfo.InvariantCulture), p.Revision, ListCodec,
            token => fetch(p with { Revision = null }, token), ct);

    /// <summary>One conversation.</summary>
    public Task<ForgeDetail> DetailAsync(Func<CancellationToken, Task<ForgeScope?>> scope, ForgeDetailParams p, Func<ForgeDetailParams, CancellationToken, Task<ForgeDetail>> fetch, CancellationToken ct) =>
        ServeAsync(scope, "detail:" + p.Kind, p.Number.ToString(CultureInfo.InvariantCulture), p.Revision, DetailCodec,
            token => fetch(p with { Revision = null }, token), ct);

    /// <summary>A generic view (runs, a run, or a kind of the forge's own).</summary>
    public Task<ForgeView> ViewAsync(Func<CancellationToken, Task<ForgeScope?>> scope, ForgeViewParams p, Func<ForgeViewParams, CancellationToken, Task<ForgeView>> fetch, CancellationToken ct) =>
        ServeAsync(scope, "view:" + p.Kind, p.Id + "|" + string.Join(',', p.Filters.Where(f => f.Value.Length > 0).GroupBy(f => f.Key).Select(g => g.Key + "=" + g.Last().Value).Order(StringComparer.Ordinal))
            + "|" + Math.Clamp(p.Limit, 1, 100).ToString(CultureInfo.InvariantCulture) + "|" + Math.Max(1, p.Page).ToString(CultureInfo.InvariantCulture), p.Revision, ViewCodec,
            token => fetch(p with { Revision = null }, token), ct);

    /// <summary>
    /// Makes the next read of one kind live: deletes its saved answers for the scope and forgets the fetches still running (a write, such as
    /// a new issue, made them out of date).
    /// </summary>
    public async Task ForgetAsync(ForgeScope? scope, string group)
    {
        foreach (var key in flights.Keys.Where(k => k.Contains("|" + group + "|", StringComparison.Ordinal))) flights.TryRemove(key, out _);
        if (cache is not null && scope is { } known) await cache.ForgetAsync(known.Account, known.Repo, group);
    }

    private async Task<T> ServeAsync<T>(Func<CancellationToken, Task<ForgeScope?>> scopeOf, string group, string key, string? have, Codec<T> codec, Func<CancellationToken, Task<T>> fetch, CancellationToken ct) where T : class
    {
        if (cache is not { Enabled: true }) return codec.Trim(await fetch(ct), have);
        if (await scopeOf(ct) is not { } scope) return codec.Trim(await fetch(ct), have);
        var (login, slug) = (scope.Account, scope.Repo);
        var flightKey = login + "|" + slug + "|" + group + "|" + key;
        var running = flights.TryGetValue(flightKey, out var existing) && Environment.TickCount64 - existing.At < FlightKeep.TotalMilliseconds;
        if (string.IsNullOrEmpty(have) && await cache.ReadAsync(login, slug, group, key) is { } hit && codec.Read(hit.Payload) is { } saved)
        {
            if (!running) _ = Start();
            return codec.Note(saved, new(true, hit.FetchedAt.ToString("o", CultureInfo.InvariantCulture)));
        }
        var flight = running ? (Task<Fetched<T>>)existing.Task : Start();
        var fetched = await flight.WaitAsync(ct);
        if (fetched.Saved is { } stale && codec.Read(stale.Payload) is { } copy)
            return codec.Note(codec.Trim(copy, have), new(false, stale.FetchedAt.ToString("o", CultureInfo.InvariantCulture), codec.Problem(fetched.Full)));
        return codec.Trim(fetched.Full, have);

        Task<Fetched<T>> Start()
        {
            var task = Task.Run(async () =>
            {
                var full = await fetch(CancellationToken.None);
                if (codec.Problem(full) is null)
                {
                    if (codec.Cacheable(full)) await cache.WriteAsync(login, slug, group, key, codec.Write(full), codec.Revision(full));
                    return new Fetched<T>(full, null);
                }
                return new Fetched<T>(full, await cache.ReadAsync(login, slug, group, key));
            });
            foreach (var old in flights.Where(f => Environment.TickCount64 - f.Value.At >= FlightKeep.TotalMilliseconds).Select(f => f.Key)) flights.TryRemove(old, out _);
            flights[flightKey] = (task, Environment.TickCount64);
            _ = task.ContinueWith(t => { flights.TryRemove(flightKey, out _); return t.Exception; }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return task;
        }
    }
}