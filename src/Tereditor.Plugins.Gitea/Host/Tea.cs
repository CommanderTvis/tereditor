using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.Gitea.Host;

/// <summary>Runs a command-line tool through the host's bounded runner (H24); checks hand in a fake.</summary>
public delegate ValueTask<RepoHostToolResult> ToolRunner(string tool, string directory, IReadOnlyList<string> args, TimeSpan timeout,
    IReadOnlyDictionary<string, string?>? environment, CancellationToken cancellationToken);

/// <summary>One login of tea as <c>tea login list --output json</c> prints it. tea's config file also holds the token; this plugin never reads it.</summary>
public sealed record TeaLogin(string Name, string Url, string SshHost, string User, bool Default);

/// <summary>One HTTP answer through <c>tea api --include</c>: the status from the first header line, the headers, and the body.</summary>
public sealed record TeaAnswer(int Status, string Body, IReadOnlyDictionary<string, string> Headers)
{
    public bool Ok => Status is >= 200 and < 300;

    /// <summary>Gitea's count of all matches of a list (<c>X-Total-Count</c>), or -1.</summary>
    public int Total => Headers.TryGetValue("x-total-count", out var total) && int.TryParse(total, CultureInfo.InvariantCulture, out var n) ? n : -1;
}

/// <summary>A tea call that did not give an answer: the tool is missing, a login is unknown, or the server refused (Status).</summary>
public sealed class TeaException(string message, int status = 0) : IOException(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// Every call to Gitea goes through here: <c>tea api --login NAME --include [-X METHOD] [-d JSON] /repos/…</c>. The login is always named, so tea
/// never guesses from the folder or prompts; the endpoint is always a path this plugin built, never an address from a payload, so tea never sends a
/// token to another host. User text travels only inside the JSON body (<c>-d</c>, built with the JSON writer), never as <c>-f</c> or <c>-F</c>
/// (<c>-F</c> reads a value that starts with @ as a file). tea api exits 0 on an HTTP error (checked with tea 0.16.0), so the status comes from the header lines it writes to standard error.
/// </summary>
public sealed partial class Tea(ToolRunner run)
{
    public static readonly TimeSpan Query = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan Write = TimeSpan.FromSeconds(60);

    // No prompts, no colors, no pager; the variables tea reads a login from are removed so the named login is the one used.
    private static readonly Dictionary<string, string?> Environment = new()
    {
        ["NO_COLOR"] = "1",
        ["GIT_TERMINAL_PROMPT"] = "0",
        ["TERM"] = "dumb",
        ["GITEA_TOKEN"] = null,
        ["GITEA_INSTANCE_URL"] = null,
        ["GITEA_SERVER_URL"] = null,
        ["GITEA_SERVER_TOKEN"] = null,
        ["GH_TOKEN"] = null,
    };

    /// <summary>Whether tea is switched off for this session (<c>TEREDITOR_TEA_OFFLINE=1</c>): every call then reports it.</summary>
    public static bool Offline => OfflineOverride ?? System.Environment.GetEnvironmentVariable("TEREDITOR_TEA_OFFLINE") == "1";

    /// <summary>The checks switch tea off for every host they start and back on for the Gitea checks, which hand in a fake tea.</summary>
    internal static bool? OfflineOverride { get; set; }

    /// <summary>tea's logins, in its own order; never their tokens.</summary>
    public async Task<IReadOnlyList<TeaLogin>> LoginsAsync(string directory, CancellationToken ct)
    {
        if (Offline) throw new TeaException("Gitea is switched off for this session.");
        RepoHostToolResult result;
        try { result = await run("tea", directory, ["login", "list", "--output", "json"], TimeSpan.FromSeconds(10), Environment, ct); }
        catch (Win32Exception) { throw new TeaException(Missing); }
        if (result.ExitCode != 0) throw new TeaException(Scrub(FirstLine(result.Error, "tea could not list its logins.")) is var why && why.Contains("tea login", StringComparison.Ordinal) ? "tea could not list its logins." : why);
        var text = result.Output.Trim();
        if (text.Length == 0 || text == "null") return [];
        using var json = JsonDocument.Parse(text);
        if (json.RootElement.ValueKind != JsonValueKind.Array) return [];
        return [.. json.RootElement.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Select(e => new TeaLogin(Text(e, "name"), Text(e, "url").TrimEnd('/'), Text(e, "ssh_host"), Text(e, "user"),
            Text(e, "default") is "true" or "True" || e.TryGetProperty("default", out var d) && d.ValueKind == JsonValueKind.True)).Where(l => l.Name.Length > 0 && l.Url.Length > 0)];
    }

    /// <summary>The sentence shown when tea is not installed.</summary>
    public const string Missing = "The tea command-line tool is not installed on the computer that runs tereditor's host.";

    /// <summary>The sentence for a login the server refuses; the screens offer Sign in beside it.</summary>
    public const string Refused = "Gitea did not accept the login. Sign in again.";

    /// <summary>The sentence for a login tea lost since the logins were read.</summary>
    public const string Gone = "tea no longer has this login. Sign in again.";

    /// <summary>The sentence when tea has no login at all.</summary>
    public const string NoLogin = "You are not signed in to a Gitea or Forgejo server.";

    /// <summary>The start of the sentence for a remote on a server without a login.</summary>
    public const string NoLoginFor = "You are not signed in to ";

    /// <summary>The end of the sentence for a login whose token lacks a scope.</summary>
    public const string Scopes = "The token may lack a permission. Sign in again with a token that has it.";

    /// <summary>Whether signing in helps against this problem text.</summary>
    internal static bool SignInHelps(string problem) =>
        problem.Contains(Refused, StringComparison.Ordinal) || problem.Contains(Gone, StringComparison.Ordinal) || problem.Contains(NoLoginFor, StringComparison.Ordinal) || problem.Contains(Scopes, StringComparison.Ordinal);

    /// <summary>One API call. A status of 400 or more throws with the server's message; <paramref name="allow"/> lists statuses returned instead.</summary>
    public async Task<TeaAnswer> ApiAsync(string directory, string login, string endpoint, CancellationToken ct, string method = "GET", string? json = null, TimeSpan? timeout = null, params int[] allow)
    {
        if (Offline) throw new TeaException("Gitea is switched off for this session.");
        if (!endpoint.StartsWith('/') || endpoint.StartsWith("//", StringComparison.Ordinal) || endpoint.Contains("://", StringComparison.Ordinal)) throw new ArgumentException("Not an API path: " + endpoint);
        if (!LoginName().IsMatch(login)) throw new TeaException("Not a tea login name: " + login);
        var args = new List<string> { "api", "--login", login, "--include" };
        if (method != "GET") { args.Add("-X"); args.Add(method); }
        if (json is not null) { args.Add("-d"); args.Add(json); }
        args.Add(endpoint);
        RepoHostToolResult result;
        try { result = await run("tea", directory, args, timeout ?? Query, Environment, ct); }
        catch (Win32Exception) { throw new TeaException(Missing); }
        var (status, headers) = Headers(result.Error);
        if (result.ExitCode != 0 || status == 0)
        {
            var line = Scrub(FirstLine(result.Error, "tea could not reach Gitea."));
            if (line.Contains("does not exist", StringComparison.Ordinal)) throw new TeaException(Gone);
            // An OAuth login whose refresh token ran out: tea stops before it asks the server.
            if (line.Contains("Failed to refresh token", StringComparison.Ordinal)) throw new TeaException(Refused, 401);
            throw new TeaException(line.Contains("tea login", StringComparison.Ordinal) ? "tea could not use this login." : line);
        }
        var answer = new TeaAnswer(status, result.Output, headers);
        if (answer.Ok || allow.Contains(status)) return answer;
        throw new TeaException(Refusal(status, result.Output), status);
    }

    /// <summary>The server's own message for a refused call, with what to do for a sign-in or permission problem.</summary>
    internal static string Refusal(int status, string body)
    {
        var message = "";
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind == JsonValueKind.Object) message = Text(json.RootElement, "message");
        }
        catch (JsonException) { }
        message = Scrub(message.Split('\n')[0].Trim());
        return status switch
        {
            401 => Refused,
            403 when message.Contains("scope", StringComparison.OrdinalIgnoreCase) => message.TrimEnd('.') + ". " + Scopes,
            403 => (message.Length > 0 ? message.TrimEnd('.') + ". " : "") + "Your account may not be allowed to do this.",
            404 => message.Length > 0 && message != "not found" ? message : "The server did not find it. The repository may be private, or the feature may be turned off.",
            _ => message.Length > 0 ? message : "Gitea answered with status " + status.ToString(CultureInfo.InvariantCulture) + "."
        };
    }

    /// <summary>The status and the headers <c>tea api --include</c> writes to standard error, lower-case names.</summary>
    internal static (int Status, Dictionary<string, string> Headers) Headers(string error)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var status = 0;
        foreach (var raw in error.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (status == 0)
            {
                if (StatusLine().Match(line) is { Success: true } match) status = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                continue;
            }
            if (line.Length == 0) break;
            var colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim().ToLowerInvariant()] = line[(colon + 1)..].Trim();
        }
        return (status, headers);
    }

    private static string FirstLine(string text, string fallback) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(l => !StatusLine().IsMatch(l)) is { Length: > 0 } line
            ? (line.StartsWith("Error: ", StringComparison.Ordinal) ? line[7..] : line) : fallback;

    /// <summary>Removes anything that looks like a credential from a line before it is shown or logged.</summary>
    internal static string Scrub(string line) => Secret().Replace(line, "$1***");

    internal static string Text(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) ? value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => ""
        } : "";

    [GeneratedRegex(@"^HTTP/[\d.]+ (\d{3})")]
    private static partial Regex StatusLine();

    /// <summary>Whether a name is safe as an argument of tea: it cannot read as an option.</summary>
    internal static bool IsLoginName(string name) => LoginName().IsMatch(name);

    // tea names a login after the server, with its port.
    [GeneratedRegex(@"^[A-Za-z0-9._@+][A-Za-z0-9._@+: -]{0,99}$")]
    private static partial Regex LoginName();

    [GeneratedRegex(@"(token[=: ]+|Authorization: *\w+ +|//[^/@\s:]+:)[^\s@/]+", RegexOptions.IgnoreCase)]
    private static partial Regex Secret();
}