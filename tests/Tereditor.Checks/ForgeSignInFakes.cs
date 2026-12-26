using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;

using Avalonia.Threading;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Forge.Host;
using Tereditor.Plugins.Gitea.Host;

namespace Tereditor.Checks;

/// <summary>
/// Real programs named <c>tea</c> and <c>gh</c> first on this process's PATH: shell scripts that keep logins as files, answer in the words of
/// tea 0.16.0 and gh 2.108.0, and record every call with its arguments and the environment that matters. Nothing reaches a real tool, a
/// browser or the network.
/// </summary>
internal sealed class FakeSignInTools : IDisposable
{
    public string Root { get; } = CheckRoot.Create("forge-sign-in");
    private readonly string path = Environment.GetEnvironmentVariable("PATH") ?? "";
    private readonly Dictionary<string, string?> held = [];

    // The state of tea: logins/NAME holds "url user token"; default holds the default login's name.
    private const string Tea = """
        #!/bin/sh
        d='@ROOT@/tea'
        { printf 'tea'; for a in "$@"; do printf '\t%s' "$a"; done; printf '\n'; } >> "$d/calls"
        { echo "== $1 $2"; env | grep -E '^(GITEA|GH_|GITHUB)'; } >> "$d/env"
        name=''; url=''; oauth=''
        for a in "$@"; do case "$a" in --name=*) name="${a#--name=}" ;; --url=*) url="${a#--url=}" ;; --oauth) oauth=1 ;; esac; done
        wait_browser() {
          echo 'Please authorize the application by visiting this URL in your browser:'
          echo "$1/login/oauth/authorize?client_id=fake&state=x"
          echo $$ > "$d/pid"
          while [ ! -f "$d/approve" ] && [ ! -f "$d/deny" ]; do sleep 0.05; done
          if [ -f "$d/deny" ]; then rm "$d/deny"; echo 'Error: authorization failed: access_denied. Run tea login add again' >&2; exit 1; fi
          user=$(cat "$d/approve"); rm "$d/approve"
        }
        case "$1 $2" in
          'login list')
            printf '['; sep=''
            for f in "$d"/logins/*; do
              [ -f "$f" ] || continue
              n=$(basename "$f"); read -r u w t < "$f"; def=false; [ "$(cat "$d/default" 2>/dev/null)" = "$n" ] && def=true
              printf '%s{"name":"%s","url":"%s","ssh_host":"","user":"%s","default":"%s"}' "$sep" "$n" "$u" "$w" "$def"; sep=','
            done
            printf ']\n' ;;
          'login add')
            [ -f "$d/logins/$name" ] && { echo "Error: login name '$name' has already been used" >&2; exit 1; }
            if [ -n "$oauth" ]; then wait_browser "$url"; token=oauth; touch "$d/refresh/$name"
            else [ -n "$GITEA_SERVER_TOKEN" ] || { echo 'Error: no token set' >&2; exit 1; }; token=$GITEA_SERVER_TOKEN; user=$(cat "$d/token-user"); fi
            echo "$url $user $token" > "$d/logins/$name"
            [ -f "$d/default" ] || echo "$name" > "$d/default"
            echo "Login as $user on $url successful." ;;
          'login delete') [ -f "$d/locked" ] && { echo 'Error: the file is locked' >&2; exit 1; }
            [ -f "$d/logins/$3" ] || { echo "Error: login name '$3' does not exist" >&2; exit 1; }
            rm -f "$d/logins/$3" "$d/refresh/$3" "$d/refused/$3"; [ "$(cat "$d/default" 2>/dev/null)" = "$3" ] && rm "$d/default"; exit 0 ;;
          'login default') echo "$3" > "$d/default" ;;
          'login oauth-refresh')
            [ -f "$d/refresh/$3" ] || { echo "Error: login '$3' does not have a refresh token. Use 'tea login add --oauth'" >&2; exit 1; }
            read -r u w t < "$d/logins/$3"; wait_browser "$u"; echo "$u $user oauth" > "$d/logins/$3"; rm -f "$d/refused/$3" ;;
          'api --login')
            if [ -f "$d/refused/$3" ]; then echo '{"message":"invalid token"}'; echo 'HTTP/1.1 401 Unauthorized' >&2; exit 0; fi
            [ -f "$d/logins/$3" ] || { echo "Error: login name '$3' does not exist" >&2; exit 1; }
            read -r u w t < "$d/logins/$3"
            echo 'HTTP/1.1 200 OK' >&2
            case "$5" in /user) echo "{\"id\":1,\"login\":\"$w\"}" ;; /version) echo '{"version":"1.26.0"}' ;; *) echo '[]' ;; esac ;;
          *) echo "Error: unexpected $*" >&2; exit 1 ;;
        esac
        """;

    // The state of gh: accounts/NAME holds its scopes, bad/NAME marks a refused token, active holds the account in use.
    private const string Gh = """
        #!/bin/sh
        d='@ROOT@/gh'
        { printf 'gh'; for a in "$@"; do printf '\t%s' "$a"; done; printf '\n'; } >> "$d/calls"
        { echo "== $1 $2"; env | grep -E '^(GITEA|GH_|GITHUB|BROWSER)'; } >> "$d/env"
        scope=''; prev=''
        for a in "$@"; do [ "$prev" = --scopes ] && scope=$a; [ "$prev" = --user ] && who=$a; prev=$a; done
        device() {
          echo '! First copy your one-time code: AB12-CD34' >&2
          echo 'Open this URL to continue in your web browser: https://github.com/login/device' >&2
          echo $$ > "$d/pid"
          while [ ! -f "$d/approve" ] && [ ! -f "$d/deny" ]; do sleep 0.05; done
          if [ -f "$d/deny" ]; then rm "$d/deny"; echo 'failed to authenticate via web browser: access_denied. Run gh auth login' >&2; exit 1; fi
          user=$(cat "$d/approve"); rm "$d/approve"
        }
        case "$1 $2" in
          'auth status')
            any=''; code=0
            if [ -n "$GH_TOKEN" ]; then echo 'github.com'; echo '  ✓ Logged in to github.com account robot (GH_TOKEN)'; echo '  - Active account: true'; exit 0; fi
            for f in "$d"/accounts/*; do
              [ -f "$f" ] || continue
              [ -z "$any" ] && echo 'github.com'; any=1; n=$(basename "$f"); act=false; [ "$(cat "$d/active")" = "$n" ] && act=true
              if [ -f "$d/bad/$n" ]; then code=1; echo "  X Failed to log in to github.com account $n (keyring)"; echo "  - Active account: $act"; echo '  - The token in keyring is invalid.'; echo '  - To re-authenticate, run: gh auth login -h github.com'
              else echo "  ✓ Logged in to github.com account $n (keyring)"; echo "  - Active account: $act"; echo '  - Git operations protocol: ssh'; echo "  - Token scopes: $(cat "$f")"; fi
            done
            [ -n "$any" ] || { echo 'You are not logged into any GitHub hosts. To log in, run: gh auth login' >&2; exit 1; }
            exit $code ;;
          'auth login') device; echo "'gist', 'read:org', 'repo'" > "$d/accounts/$user"; rm -f "$d/bad/$user"; echo "$user" > "$d/active" ;;
          'auth refresh') device; act=$(cat "$d/active")
            [ "$user" = "$act" ] || { echo "error refreshing credentials for $act, received credentials for $user, did you use the correct account in the browser?" >&2; exit 1; }
            echo "$(cat "$d/accounts/$act"), '$scope'" > "$d/accounts/$act" ;;
          'auth logout') [ -f "$d/accounts/$who" ] || { echo "not logged in to github.com account $who" >&2; exit 1; }; rm -f "$d/accounts/$who" "$d/bad/$who"; ls "$d/accounts" | head -1 > "$d/active" ;;
          'auth setup-git') [ -s "$d/active" ] || { echo 'You are not logged into any GitHub hosts. Run gh auth login to authenticate.' >&2; exit 1; } ;;
          'api user') cat "$d/active" ;;
          'repo view') [ -s "$d/active" ] || { echo 'To get started with GitHub CLI, please run:  gh auth login' >&2; exit 4; }
            echo '{"owner":{"login":"o"},"name":"r","url":"https://github.com/o/r","hasDiscussionsEnabled":false,"hasIssuesEnabled":true,"isArchived":false,"viewerPermission":"WRITE"}' ;;
          'api -i'|'api repos/'*|'api orgs/'*|'api users/'*)
            if grep -q 'read:packages' "$d/accounts/$(cat "$d/active")"; then echo '[]'; else echo 'gh: You need at least read:packages scope to list packages. (HTTP 403)' >&2; echo 'This API operation needs the "read:packages" scope. To request it, run:  gh auth refresh -h github.com -s read:packages' >&2; exit 1; fi ;;
          *) echo "unexpected $*" >&2; exit 1 ;;
        esac
        """;

    public FakeSignInTools()
    {
        foreach (var folder in new[] { "bin", "tea-home", "tea/logins", "tea/refresh", "tea/refused", "gh/accounts", "gh/bad" }) Directory.CreateDirectory(Path.Combine(Root, folder));
        foreach (var (name, text) in new[] { ("tea", Tea), ("gh", Gh) })
        {
            File.WriteAllText(Path.Combine(Root, "bin", name), text.Replace("@ROOT@", Root, StringComparison.Ordinal) + "\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(Root, "bin", name), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        File.WriteAllText(Path.Combine(Root, "gh", "active"), "");
        // A token of the person who runs the check must neither be used nor printed.
        foreach (var name in new[] { "GH_TOKEN", "GITHUB_TOKEN", "GITEA_TOKEN", "GITEA_SERVER_TOKEN", "TEREDITOR_GH_OFFLINE" }) Set(name, null);
        Install();
        // The folder where tea would keep its file, so the one of the person who runs the check is not looked at.
        TeaConfig.FoldersOverride = [Path.Combine(Root, "tea-home")];
    }

    /// <summary>Whether tea was ever set up on this computer.</summary>
    public bool TeaWasUsed
    {
        set { var file = Path.Combine(Root, "tea-home", "config.yml"); if (value) File.WriteAllText(file, "logins: []\n"); else File.Delete(file); }
    }

    private void Set(string name, string? value)
    {
        held.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    public void Install() => Environment.SetEnvironmentVariable("PATH", Path.Combine(Root, "bin") + Path.PathSeparator + path);

    /// <summary>A PATH with the system's own folders only and neither tool.</summary>
    public void Uninstall() => Environment.SetEnvironmentVariable("PATH", Path.Combine(Root, "empty"));

    public void Token(string? value) => Set("GH_TOKEN", value);

    public void Dispose()
    {
        TeaConfig.FoldersOverride = null;
        Environment.SetEnvironmentVariable("PATH", path);
        foreach (var (name, value) in held) Environment.SetEnvironmentVariable(name, value);
        foreach (var tool in new[] { "tea", "gh" }) File.WriteAllText(Path.Combine(Root, tool, "deny"), "");
    }

    public string[] Calls(string tool) => File.Exists(Path.Combine(Root, tool, "calls")) ? File.ReadAllLines(Path.Combine(Root, tool, "calls")) : [];
    public string Env(string tool) => File.Exists(Path.Combine(Root, tool, "env")) ? File.ReadAllText(Path.Combine(Root, tool, "env")) : "";
    public void Clear() { foreach (var file in new[] { "tea/calls", "tea/env", "gh/calls", "gh/env" }) File.Delete(Path.Combine(Root, file)); }

    public void Approve(string tool, string user) { File.WriteAllText(Path.Combine(Root, tool, "approve.new"), user); File.Move(Path.Combine(Root, tool, "approve.new"), Path.Combine(Root, tool, "approve")); }
    public void Deny(string tool) => File.WriteAllText(Path.Combine(Root, tool, "deny"), "");

    public void TeaLogin(string name, string url, string user, bool isDefault = false, bool refused = false, bool oauth = false)
    {
        // Moved into place: a page that is open may be listing the logins.
        var made = Path.Combine(Root, "tea", name + ".new");
        File.WriteAllText(made, url + " " + user + " old-token\n");
        File.Move(made, Path.Combine(Root, "tea", "logins", name), overwrite: true);
        if (isDefault) File.WriteAllText(Path.Combine(Root, "tea", "default"), name);
        if (refused) File.WriteAllText(Path.Combine(Root, "tea", "refused", name), "");
        if (oauth) File.WriteAllText(Path.Combine(Root, "tea", "refresh", name), "");
    }

    /// <summary>The logins there are. The fake tea may remove one between listing and reading; that login is gone, not an error.</summary>
    public string[] TeaLogins() => [.. Directory.GetFiles(Path.Combine(Root, "tea", "logins")).Order(StringComparer.Ordinal).Select(Login).OfType<string>()];

    private static string? Login(string file)
    {
        try { return Path.GetFileName(file) + " " + File.ReadAllText(file).Trim(); }
        catch (FileNotFoundException) { return null; }
    }
    public string TeaDefault() => File.Exists(Path.Combine(Root, "tea", "default")) ? File.ReadAllText(Path.Combine(Root, "tea", "default")).Trim() : "";
    public void TokenUser(string user) => File.WriteAllText(Path.Combine(Root, "tea", "token-user"), user);

    public void GhAccount(string name, bool active = true, bool refused = false)
    {
        File.WriteAllText(Path.Combine(Root, "gh", "accounts", name), "'gist', 'read:org', 'repo'\n");
        if (active) File.WriteAllText(Path.Combine(Root, "gh", "active"), name);
        if (refused) File.WriteAllText(Path.Combine(Root, "gh", "bad", name), "");
    }

    public string[] GhAccounts() => [.. Directory.GetFiles(Path.Combine(Root, "gh", "accounts")).Select(Path.GetFileName).Order(StringComparer.Ordinal)!];

    /// <summary>Whether the tool that last waited for a browser still runs.</summary>
    public bool Waits(string tool)
    {
        var file = Path.Combine(Root, tool, "pid");
        if (!File.Exists(file) || !int.TryParse(File.ReadAllText(file), out var pid)) return false;
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
    }
}

/// <summary>A small server on this computer that answers as a Gitea server does before any login: its version, whose token it is, and a redirect to itself elsewhere. It keeps every request with its Authorization header.</summary>
internal sealed class FakeGiteaServer : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    public readonly ConcurrentQueue<(string Path, string Authorization)> Requests = new();
    public string Root => "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
    public string Version { get; set; } = "1.26.0";
    public string? RedirectTo { get; set; }
    public bool Plain { get; set; }
    public bool OAuth { get; set; } = true;
    public Dictionary<string, (int Status, string Body)> Tokens { get; } = [];

    public FakeGiteaServer()
    {
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
                try { _ = AnswerAsync(await listener.AcceptTcpClientAsync(stop.Token)); }
                catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
        });
    }

    private async Task AnswerAsync(TcpClient client)
    {
        using (client)
            try
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                while (await reader.ReadLineAsync() is { Length: > 0 } first)
                {
                    var path = first.Split(' ')[1];
                    var authorization = "";
                    while (await reader.ReadLineAsync() is { Length: > 0 } header)
                        if (header.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)) authorization = header[14..].Trim();
                    Requests.Enqueue((path, authorization));
                    var (status, body, extra) = Answer(path, authorization);
                    var bytes = Encoding.UTF8.GetBytes(body);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\n{extra}\r\n"));
                    await stream.WriteAsync(bytes);
                }
            }
            catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException) { }
    }

    private (int Status, string Body, string Extra) Answer(string path, string authorization) =>
        RedirectTo is { } elsewhere ? (302, "", "Location: " + elsewhere + path + "\r\n")
        : Plain ? (200, "<html>A web page</html>", "")
        : path == "/api/v1/version" ? (200, "{\"version\":\"" + Version + "\"}", "")
        : path == "/.well-known/openid-configuration" ? (OAuth ? 200 : 404, "{}", "")
        : path == "/api/v1/user" && Tokens.TryGetValue(authorization, out var known) ? (known.Status, known.Body, "")
        : path == "/api/v1/user" ? (401, "{\"message\":\"invalid username, password or token\"}", "")
        : (404, "{}", "");

    public void Dispose() { stop.Cancel(); listener.Stop(); stop.Dispose(); }
}

/// <summary>A plugin host context that runs the real host half: its methods are kept to be called, tools run as real processes, git answers from <see cref="Remotes"/>.</summary>
public class SignInHostContext : DispatchProxy
{
    internal readonly ConcurrentDictionary<string, Delegate> Handlers = new();
    internal readonly ConcurrentQueue<string> Log = new();
    internal event Action<string, object>? Published;
    internal IReadOnlyList<(string Name, string Url)> Remotes = [];
    internal RepoHostProvider? Provider;
    internal readonly Dictionary<string, string> Others = [];
    internal string PluginId = "";

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method?.Name)
        {
            case "get_Id": return PluginId;
            case "get_Log":
                var log = Create<IPluginLogger, SignInLog>();
                ((SignInLog)(object)log).Lines = Log;
                return log;
            case "Settings": return Activator.CreateInstance(method.GetGenericArguments()[0]);
            case "Method": Handlers[((PluginMethodSpec)args![0]!).Name] = (Delegate)args[1]!; return null;
            case "Publish": Published?.Invoke(((PluginChannelSpec)args![0]!).Name, args[1]!); return null;
            case "RepoHost": Provider = (RepoHostProvider)args![0]!; return null;
            case "WorkspaceAsync": return ValueTask.FromResult<HostWorkspace?>(new HostWorkspace((string)args![0]!, "p", "w", "main", Path.GetTempPath(), false));
            case "RepoHostRemotesAsync":
                return ValueTask.FromResult<IReadOnlyList<RepoHostRemote>>([.. Remotes.Select(r => new RepoHostRemote(r.Name, r.Url, Provider?.Recognizes(r.Url) == true ? PluginId : Others.GetValueOrDefault(r.Url, "")))]);
            case "RepoHostSubmoduleRemotesAsync": return ValueTask.FromResult<IReadOnlyList<RepoHostRemote>>([]);
            case "RepoHostFolderAsync": return ValueTask.FromResult(new RepoHostFolder((string)args![0]!, (string)args[1]!, ""));
            case "RunToolAsync": return RunAsync((string)args![0]!, (IReadOnlyList<string>)args[2]!, (IReadOnlyDictionary<string, string?>?)args[4], (CancellationToken)args[5]!);
        }
        return method is { ReturnType.IsValueType: true } && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
    }

    private async ValueTask<RepoHostToolResult> RunAsync(string tool, IReadOnlyList<string> args, IReadOnlyDictionary<string, string?>? environment, CancellationToken ct)
    {
        if (tool == "git")
            return (args is ["remote", "get-url", var name] || args is ["remote", "get-url", "--push", "--all", _] && (name = args[^1]).Length > 0) && Remotes.FirstOrDefault(r => r.Name == name) is { Url: { } url } ? new(0, url + "\n", "") : new(2, "", "error: No such remote");
        if (tool == "ssh") return new(0, "hostname " + args[^1] + "\n", "");
        return await ForgeSignInTool.RunAsync(tool, args, environment ?? new Dictionary<string, string?>(), _ => { }, ct);
    }
}

public class SignInLog : DispatchProxy
{
    internal ConcurrentQueue<string> Lines = new();
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        Lines.Enqueue(string.Join(' ', args?.Select(a => a?.ToString()) ?? []));
        return null;
    }
}

/// <summary>A plugin UI context over <see cref="SignInHostContext"/>: requests cross as JSON where the sign-in serializer knows them, and every answer is kept, so a check can look for a token in all of them.</summary>
public class SignInUiContext : DispatchProxy
{
    internal SignInHostContext Host = null!;
    internal string PluginId = "";
    internal bool Local = true;
    internal readonly ConcurrentQueue<string> Answers = new();
    internal readonly ConcurrentQueue<string> Copied = new();
    internal readonly ConcurrentQueue<string> Settings = new();
    internal RepoHostUIRegistration? RepoHost;
    internal PluginDocumentRegistration? Documents;
    internal SettingsSectionRegistration? Section;

    private sealed class Watch(Action end) : IDisposable { public void Dispose() => end(); }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method?.Name)
        {
            case "get_Id": return PluginId;
            case "Settings": return Activator.CreateInstance(method.GetGenericArguments()[0]);
            case "RevealLabel": return Local ? "Show in file manager" : null;
            case "OpenSettings": Settings.Enqueue((string)args![0]!); return null;
            case "CopyText": Copied.Enqueue((string)args![0]!); return null;
            case "RepoHostUI": RepoHost = (RepoHostUIRegistration)args![0]!; return null;
            case "Document": Documents = (PluginDocumentRegistration)args![0]!; return null;
            case "SettingsSection": Section = (SettingsSectionRegistration)args![0]!; return null;
            case "Subscribe":
                var name = ((PluginChannelSpec)args![0]!).Name;
                var handler = (Delegate)args[1]!;
                void Heard(string channel, object payload) { if (channel == name) Dispatcher.UIThread.Post(() => handler.DynamicInvoke(payload)); }
                Host.Published += Heard;
                return new Watch(() => Host.Published -= Heard);
            case "RequestAsync":
                return typeof(SignInUiContext).GetMethod(nameof(AskAsync), BindingFlags.Instance | BindingFlags.NonPublic)!.MakeGenericMethod(method.ReturnType.GetGenericArguments()[0])
                    .Invoke(this, [((PluginMethodSpec)args![0]!).Name, args[1]!, args[2]!]);
        }
        return method is { ReturnType.IsValueType: true } && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
    }

    private async ValueTask<T> AskAsync<T>(string name, object request, CancellationToken ct)
    {
        if (!Host.Handlers.TryGetValue(name, out var handler)) throw new InvalidOperationException("No method " + name);
        var answer = Cross(await (ValueTask<T>)handler.DynamicInvoke(Cross(request), null, ct)!);
        Answers.Enqueue(answer!.ToString() + " " + (ForgeSignInJson.Default.GetTypeInfo(typeof(T)) is { } info ? JsonSerializer.Serialize(answer, info) : ""));
        return answer;
    }

    private static T Cross<T>(T value) => value is not null && ForgeSignInJson.Default.GetTypeInfo(value.GetType()) is { } info ? (T)JsonSerializer.Deserialize(JsonSerializer.Serialize(value, info), info)! : value;
}