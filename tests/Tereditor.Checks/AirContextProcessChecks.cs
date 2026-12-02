using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;

using Tereditor.Plugins.AirContext;
using Tereditor.Plugins.AirContext.Host;

namespace Tereditor.Checks;

internal static partial class AirContextChecks
{
    private static async Task NativeWorkflowAsync(string root)
    {
        if (OperatingSystem.IsWindows()) { Console.WriteLine("SKIP Context native-command fixtures: the pinned integration has no Windows artifact."); return; }
        var workspace = Path.Combine(root, "native-workflow"); Directory.CreateDirectory(workspace);
        // The fake jbcontext is this checks binary itself (FakeJbContext below) behind a shell launcher, so the check needs no JavaScript runtime.
        var executable = Path.Combine(workspace, "context-fixture");
        static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
        var process = Environment.ProcessPath!;
        var command = Quote(process) + (Path.GetFileNameWithoutExtension(process) == "dotnet" ? " " + Quote(typeof(AirContextChecks).Assembly.Location) : "");
        await File.WriteAllTextAsync(executable, "#!/bin/sh\nexec " + command + " " + FakeJbContextArgument + " \"$@\"\n");
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var logs = new ConcurrentQueue<string>(); var authorizations = 0;
        await using var runtime = new ContextRuntime(executable, workspace, logs.Enqueue, token => { token.ThrowIfCancellationRequested(); Interlocked.Increment(ref authorizations); return Task.CompletedTask; });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await runtime.IndexAsync(deadline.Token);
        Require((await runtime.StatusAsync(deadline.Token)).Contains("indexed", StringComparison.Ordinal), "Context status command was not usable.");
        Require((await runtime.PrepareLoginAsync(deadline.Token)).EndsWith(" '" + executable.Replace("'", "'\\''", StringComparison.Ordinal) + "'", StringComparison.Ordinal), "Sign-in command did not preserve the pinned executable.");
        var data = JsonNode.Parse(await runtime.SearchAsync("locate behavior", "src", 7, deadline.Token))!;
        Require(data["text"]!.ToString() == "locate behavior" && data["pathFilter"]!.ToString() == "src" && data["limit"]!.GetValue<int>() == 7 &&
            data["root"]!.AsArray().Count == 1 && data["root"]![0]!["uri"]!.ToString() == new Uri(workspace + Path.DirectorySeparatorChar).AbsoluteUri,
            "Native MCP schema adaptation or single-root initialization failed.");
        await runtime.SearchAsync("same warm session", ".", 2, deadline.Token);
        Require(authorizations == 4, "A warm search unnecessarily reprovisioned/restarted the server or a fresh execution skipped authorization.");
        Require((await runtime.SearchAsync("large", ".", 2, deadline.Token)).Length < 31_000, "Context result output was not bounded.");
        using (var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
        {
            try { await runtime.SearchAsync("cancel", ".", 2, cancelled.Token); throw new InvalidOperationException("Context MCP ignored cancellation."); }
            catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
        }
        await runtime.SearchAsync("reconnect", ".", 2, deadline.Token);
        Require(authorizations == 5, "MCP cancellation failed to restart only its owned connection through the terms guard.");
        try { await runtime.SearchAsync("needs-auth", ".", 2, deadline.Token); throw new InvalidOperationException("A warm MCP authentication failure appeared successful."); }
        catch (ContextLoginRequiredException) { }
        await File.WriteAllTextAsync(Path.Combine(workspace, "hold-index"), "");
        using (var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
        {
            try { await runtime.IndexAsync(cancelled.Token); throw new InvalidOperationException("Context index ignored cancellation."); }
            catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
        }
        File.Delete(Path.Combine(workspace, "hold-index"));
        await Task.Delay(50, deadline.Token);
        Require(logs.Any(line => line.Contains("progress", StringComparison.Ordinal)) && logs.All(line => !line.Contains("fixture-native-private", StringComparison.Ordinal) && !line.Contains("fixture-mcp-private", StringComparison.Ordinal)),
            "Native Context progress was lost or credentials entered logs.");
        var calls = (await File.ReadAllLinesAsync(Path.Combine(workspace, "invocations.jsonl"))).Select(line => JsonNode.Parse(line)!.AsArray()).ToArray();
        Require(calls.All(call => call[0]!.ToString() is "index" or "status" or "mcp") && calls.Where(call => call[0]!.ToString() != "mcp").All(call => call.Any(arg => arg?.ToString() == "--project-path=" + workspace)),
            "Context changed global setup/watch state or omitted its fixed workspace argument.");
        File.Delete(Path.Combine(workspace, "search-entered"));
        var disposing = new ContextRuntime(executable, workspace, logs.Enqueue, _ => Task.CompletedTask);
        var waiting = disposing.SearchAsync("cancel", ".", 2, default);
        while (!File.Exists(Path.Combine(workspace, "search-entered"))) await Task.Delay(10, deadline.Token);
        await disposing.DisposeAsync().AsTask().WaitAsync(deadline.Token);
        await disposing.DisposeAsync();
        try { await waiting; throw new InvalidOperationException("Runtime disposal did not cancel a caller without a deadline."); }
        catch (OperationCanceledException) { }
        await File.WriteAllTextAsync(Path.Combine(workspace, "requires-login"), "");
        await using var signedOut = new ContextRuntime(executable, workspace, logs.Enqueue, _ => Task.CompletedTask);
        try { await signedOut.SearchAsync("query", ".", 2, deadline.Token); throw new InvalidOperationException("Signed-out native MCP appeared ready."); }
        catch (ContextLoginRequiredException) { }
        File.Delete(Path.Combine(workspace, "requires-login"));
        await ExpiredSignInAsync(executable, workspace, logs, deadline.Token);
        await SignInFixturesAsync(executable, workspace, logs, deadline.Token);
        await SelfUpdateSwitchAsync(root, await File.ReadAllTextAsync(executable));
        Console.WriteLine("PASS Context native-command fixtures: pinned launch, fresh-execution authorization, warm MCP schema/roots, progress, redaction, bounded results, cancellation, reconnect, login state, an expired sign-in, the sign-in started from Air Context (success, failure, timeout, cancel, not found) and the self-update switch on every launch path");
    }

    // Every CLI launch carries the self-update switch, and a value the host environment already has wins.
    private static async Task SelfUpdateSwitchAsync(string root, string launcher)
    {
        if (OperatingSystem.IsWindows()) return;
        // The space and the quote exercise the quoting of the sign-in command, which runs through a shell here as in a terminal.
        var workspace = Path.Combine(root, "self-update's switch"); Directory.CreateDirectory(workspace);
        var executable = Path.Combine(workspace, "context-fixture");
        await File.WriteAllTextAsync(executable, launcher);
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var record = Path.Combine(workspace, "self-update.jsonl");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        foreach (var (own, expected) in new (string?, string)[] { (null, "false"), ("true", "true"), ("0", "0") })
        {
            // Stands in for the host's environment, whatever the one running the checks holds.
            void HostEnvironment(IDictionary<string, string?> environment)
            {
                if (own is null) environment.Remove(ContextRuntime.AutoUpdateVariable);
                else environment[ContextRuntime.AutoUpdateVariable] = own;
            }
            File.Delete(record);
            await using var runtime = new ContextRuntime(executable, workspace, _ => { }, _ => Task.CompletedTask, HostEnvironment);
            await runtime.IndexAsync(deadline.Token);
            await runtime.StatusAsync(deadline.Token);
            await runtime.SearchAsync("query", ".", 2, deadline.Token);
            await runtime.LogoutAsync(deadline.Token);
            var shell = new ProcessStartInfo("/bin/sh") { WorkingDirectory = workspace, ArgumentList = { "-c", await runtime.PrepareLoginAsync(deadline.Token) } };
            HostEnvironment(shell.Environment);
            using (var signIn = Process.Start(shell)!)
            {
                await signIn.WaitForExitAsync(deadline.Token);
                Require(signIn.ExitCode == 0, "The sign-in command did not run the CLI.");
            }
            var seen = (await File.ReadAllLinesAsync(record, deadline.Token)).Select(line => JsonNode.Parse(line)!.AsArray())
                .Select(entry => entry[0]!.ToString() + "=" + entry[1]).ToArray();
            string[] wanted = [.. new[] { "index", "status", "mcp", "logout", "login" }.Select(mode => mode + "=" + expected)];
            Require(seen.SequenceEqual(wanted), $"The self-update switch was wrong with a host value of {own ?? "(none)"}: {string.Join(", ", seen)}.");
        }
    }

    // The sign-in started from Air Context: the CLI's login runs without a shell, bounded and cancelable, and its outcome is a reply or a plain error.
    private static async Task SignInFixturesAsync(string executable, string workspace, ConcurrentQueue<string> logs, CancellationToken token)
    {
        async Task Scenario(string name) => await File.WriteAllTextAsync(Path.Combine(workspace, "scenario"), name, token);
        static async Task<Exception?> Caught(Func<Task<string>> action)
        {
            try { await action(); return null; } catch (Exception error) { return error; }
        }
        await using var runtime = new ContextRuntime(executable, workspace, logs.Enqueue, _ => Task.CompletedTask);
        try
        {
            await Scenario("login-success");
            var reply = await runtime.SignInAsync(token);
            Require(reply == "Signed in as fixture.", "A successful sign-in did not reply with the CLI's last line: " + reply);

            await Scenario("login-failure");
            var failed = await Caught(() => runtime.SignInAsync(token));
            Require(failed is IOException and not ContextLoginRequiredException && failed.Message.Contains("exited with code 2", StringComparison.Ordinal) && failed.Message.Contains("canceled by the user", StringComparison.Ordinal),
                "A failed sign-in did not show the CLI's error: " + failed?.Message);

            ContextRuntime.SignInTimeout = TimeSpan.FromSeconds(2);
            await Scenario("login-hang");
            var clock = Stopwatch.StartNew();
            var timedOut = await Caught(() => runtime.SignInAsync(token));
            Require(timedOut is IOException and not ContextLoginRequiredException && timedOut.Message.Contains("did not finish in time", StringComparison.Ordinal) && clock.Elapsed < TimeSpan.FromSeconds(15),
                "A sign-in that never finished was not ended by the timeout: " + timedOut?.Message);

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            stop.CancelAfter(TimeSpan.FromMilliseconds(500));
            clock.Restart();
            var canceled = await Caught(() => runtime.SignInAsync(stop.Token));
            Require(canceled is OperationCanceledException && clock.Elapsed < TimeSpan.FromSeconds(15), "A cancelled sign-in did not stop at once: " + canceled?.GetType().Name);

            await using var missing = new ContextRuntime(Path.Combine(workspace, "no-such-jbcontext"), workspace, logs.Enqueue, _ => Task.CompletedTask);
            var notFound = await Caught(() => missing.SignInAsync(token));
            Require(notFound is IOException and not ContextLoginRequiredException && notFound.Message.Contains("could not be found", StringComparison.Ordinal), "A missing CLI was not reported as not found: " + notFound?.Message);
        }
        finally
        {
            ContextRuntime.SignInTimeout = TimeSpan.FromMinutes(2);
            File.Delete(Path.Combine(workspace, "scenario"));
        }
    }

    // The vendor sign-in expiring: every place the CLI can say so must end as an expired-login state, unknown output must stay bounded and
    // redacted, and a working CLI must recover on the next call without a new runtime.
    private static async Task ExpiredSignInAsync(string executable, string workspace, ConcurrentQueue<string> logs, CancellationToken token)
    {
        async Task Scenario(string name) => await File.WriteAllTextAsync(Path.Combine(workspace, "scenario"), name, token);
        async Task<Exception?> Fail(Func<ContextRuntime, Task> action)
        {
            await using var runtime = new ContextRuntime(executable, workspace, logs.Enqueue, _ => Task.CompletedTask);
            try { await action(runtime); return null; } catch (Exception error) { return error; }
        }
        static void Expired(Exception? error, string what) =>
            Require(error is ContextLoginRequiredException { Expired: true } && error.Message.Contains("expired", StringComparison.Ordinal) && error.Message.Contains("Sign in again", StringComparison.Ordinal),
                what + " did not report an expired sign-in: " + (error?.GetType().Name ?? "no error") + " " + error?.Message);
        // The workspace answer reads as the same plain expired sign-in, with no JSON and no workspace id.
        static void ExpiredSaid(Exception? error, string what) =>
            Require(error is ContextLoginRequiredException { Expired: true } && error.Message.StartsWith("Your JetBrains sign-in has expired. Sign in again", StringComparison.Ordinal)
                && !error.Message.Contains("4b3c54e8", StringComparison.Ordinal) && !error.Message.Contains('{', StringComparison.Ordinal),
                what + " did not read as the expired sign-in: " + (error?.GetType().Name ?? "no error") + " " + error?.Message);
        ContextMcpConnection.AuthGrace = TimeSpan.FromMilliseconds(300);
        try
        {
            await Scenario("expired-exit");
            Expired(await Fail(r => r.StatusAsync(token)), "status with a 401 on stderr");
            Expired(await Fail(r => r.IndexAsync(token)), "index with a 401 on stderr");
            await Scenario("plain-expired");
            Expired(await Fail(r => r.SearchAsync("q", ".", 2, token)), "a plain-text expired line on the MCP output");
            await Scenario("exit-stderr");
            Expired(await Fail(r => r.SearchAsync("q", ".", 2, token)), "an MCP exit after an auth refresh failure");
            await Scenario("stderr-401-hang");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Expired(await Fail(r => r.SearchAsync("q", ".", 2, token)), "an MCP that hangs after repeating 401 on stderr");
            Require(clock.Elapsed < TimeSpan.FromSeconds(15), "The expired sign-in waited for the full request deadline.");
            await Scenario("garbage");
            var unknown = await Fail(async r => { using var short_ = CancellationTokenSource.CreateLinkedTokenSource(token); short_.CancelAfter(TimeSpan.FromSeconds(10)); await r.SearchAsync("q", ".", 2, short_.Token); });
            Require(unknown is IOException and not ContextLoginRequiredException && unknown.Message.Contains("not return valid MCP JSON", StringComparison.Ordinal) && unknown.Message.Contains("banner", StringComparison.Ordinal)
                && !unknown.Message.Contains("fixture-garbage-private", StringComparison.Ordinal) && unknown.Message.Length < 400, "Unknown MCP output was not shown as a bounded, redacted excerpt: " + unknown?.Message);
            await Scenario("unknown-exit");
            var failed = await Fail(r => r.StatusAsync(token));
            Require(failed is IOException and not ContextLoginRequiredException && failed.Message.Contains("exited with code 3", StringComparison.Ordinal) && failed.Message.Contains("boom", StringComparison.Ordinal)
                && !failed.Message.Contains("fixture-unknown-private", StringComparison.Ordinal) && !failed.Message.Contains('\t') && failed.Message.Length < 400, "A failing exit did not show a bounded, redacted excerpt: " + failed?.Message);
            Require(logs.All(line => !line.Contains("fixture-unknown-private", StringComparison.Ordinal) && !line.Contains("fixture-garbage-private", StringComparison.Ordinal)), "The sign-in failure logs leaked a secret.");
            await Scenario("json-401");
            Expired(await Fail(r => r.SearchAsync("q", ".", 2, token)), "a JSON-RPC error with code 401");
            // The workspace's answer when its sign-in is gone (the wording the user saw), whole and cut off, on a failing exit and on MCP output.
            await Scenario("workspace-unauthenticated-exit");
            ExpiredSaid(await Fail(r => r.StatusAsync(token)), "status with the workspace answer on stderr");
            ExpiredSaid(await Fail(r => r.IndexAsync(token)), "index with the workspace answer on stderr");
            await Scenario("workspace-unauthenticated-cut-exit");
            ExpiredSaid(await Fail(r => r.StatusAsync(token)), "status with the cut-off workspace answer on stderr");
            await Scenario("workspace-unauthenticated-mcp");
            ExpiredSaid(await Fail(r => r.SearchAsync("q", ".", 2, token)), "an MCP line with the workspace answer");
            // The same runtime must work after the sign-in is fixed: the failed connection is dropped and the next call starts a new one.
            await using var recovered = new ContextRuntime(executable, workspace, logs.Enqueue, _ => Task.CompletedTask);
            await Scenario("plain-expired");
            try { await recovered.SearchAsync("q", ".", 2, token); throw new InvalidOperationException("An expired sign-in appeared to work."); } catch (ContextLoginRequiredException) { }
            await Scenario("");
            Require((await recovered.SearchAsync("after sign-in", ".", 2, token)).Contains("after sign-in", StringComparison.Ordinal) && (await recovered.StatusAsync(token)).Contains("indexed", StringComparison.Ordinal),
                "A runtime did not work again after the sign-in was fixed.");
        }
        finally { ContextMcpConnection.AuthGrace = TimeSpan.FromSeconds(10); File.Delete(Path.Combine(workspace, "scenario")); }
    }

    internal const string FakeJbContextArgument = "--fake-jbcontext";

    // The workspace answer as the CLI prints it, one JSON line; the cut copy stops where the Settings text was cut in the user's screenshot.
    private static string WorkspaceUnauthenticated(bool cut)
    {
        const string whole = """{"type":"error","message":"The selected workspace could not be authenticated: no session would issue a token for workspace 4b3c54e8-1f2a-4d6e-9b7c-2a5e8f1d0c3b. Run `jbcontext login`, or choose another workspace."}""";
        const string cutAt = """{"type":"error","message":"The selected workspace could not be authenticated: no session would issue a token for workspace 4b3c54e8-""";
        return cut ? cutAt + "…" : whole;
    }

    // A fake jbcontext for the native workflow: logs each argv to invocations.jsonl and its self-update switch to self-update.jsonl in
    // the working directory, then serves the index, status, logout, login and mcp modes. hold-index makes index never finish,
    // requires-login makes mcp refuse to start, and the code_search queries "cancel" (never answered, writes search-entered),
    // "needs-auth" and "large" are special. Any other mode exits with 22.
    internal static int FakeJbContext(string[] args)
    {
        static void Write(TextWriter writer, string line)
        {
            writer.Write(line + "\n");
            writer.Flush();
        }
        static void Send(JsonObject message)
        {
            var framed = new JsonObject { ["jsonrpc"] = "2.0" };
            foreach (var (key, value) in message) framed[key] = value?.DeepClone();
            Write(Console.Out, framed.ToJsonString());
        }
        var mode = args.Length > 0 ? args[0] : null;
        File.AppendAllText("invocations.jsonl", new JsonArray(args.Select(arg => (JsonNode?)arg).ToArray()).ToJsonString() + "\n");
        File.AppendAllText("self-update.jsonl", new JsonArray(mode, Environment.GetEnvironmentVariable(ContextRuntime.AutoUpdateVariable)).ToJsonString() + "\n");
        var scenario = File.Exists("scenario") ? File.ReadAllText("scenario").Trim() : "";
        if (mode is "index" or "status" && scenario == "expired-exit")
        {
            Write(Console.Error, "OverlayWatchLoop - Overlay refresh failed HTTPStatusException$Unauthorized: Exception during request with code 401: Token is expired");
            return 1;
        }
        if (mode is "index" or "status" && scenario == "unknown-exit")
        {
            Write(Console.Error, "boom Authorization: Bearer fixture-unknown-private\twith\ttabs " + new string('z', 400));
            return 3;
        }
        if (mode is "index" or "status" && scenario is "workspace-unauthenticated-exit" or "workspace-unauthenticated-cut-exit")
        {
            Write(Console.Error, WorkspaceUnauthenticated(scenario == "workspace-unauthenticated-cut-exit"));
            return 1;
        }
        if (mode == "mcp" && scenario == "workspace-unauthenticated-mcp") { Write(Console.Out, WorkspaceUnauthenticated(false)); return 1; }
        if (mode == "mcp" && scenario == "plain-expired") { Write(Console.Out, "Error: Token is expired (401)"); return 1; }
        if (mode == "mcp" && scenario == "json-401")
        {
            while (Console.In.ReadLine() is { } first)
            {
                var id = JsonNode.Parse(first)!["id"];
                if (id is not null) { Send(new JsonObject { ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = 401, ["message"] = "Request failed" } }); break; }
            }
            return 1;
        }
        if (mode == "mcp" && scenario == "garbage") { Write(Console.Out, "Starting server api_key=fixture-garbage-private banner " + new string('g', 400)); Thread.Sleep(Timeout.Infinite); }
        if (mode == "mcp" && scenario == "exit-stderr") { Write(Console.Error, "McpAuthRetry - watch-catalog auth refresh did not produce a client"); return 1; }
        if (mode == "mcp" && scenario == "stderr-401-hang")
        {
            for (var i = 0; i < 3; i++) Write(Console.Error, "McpAuthRetry - watch-catalog hit 401; invalidating auth token and refreshing MCP auth\nOverlayWatchLoop - Overlay refresh failed ... HTTPStatusException$Unauthorized: Exception during request with code 401: Token is expired");
            Thread.Sleep(Timeout.Infinite);
        }
        if (mode == "index")
        {
            Write(Console.Out, new JsonObject { ["progress"] = 50, ["token"] = "fixture-native-private" }.ToJsonString());
            if (File.Exists("hold-index")) Thread.Sleep(Timeout.Infinite);
            Write(Console.Out, """{"indexed":true}""");
            return 0;
        }
        if (mode == "status") { Write(Console.Out, """{"indexed":true}"""); return 0; }
        if (mode == "login" && scenario == "login-success") { Write(Console.Out, "Signed in as fixture."); return 0; }
        if (mode == "login" && scenario == "login-failure") { Write(Console.Error, "Browser sign-in was canceled by the user."); return 2; }
        if (mode == "login" && scenario == "login-hang") { Thread.Sleep(Timeout.Infinite); }
        if (mode is "login" or "logout") return 0;
        if (mode != "mcp") return 22;
        if (File.Exists("requires-login")) { Write(Console.Out, "You need to log in to JetBrains AI Platform first"); return 1; }
        JsonNode? initialize = null, root = null;
        while (Console.In.ReadLine() is { } line)
        {
            var message = JsonNode.Parse(line)!.AsObject();
            var method = message["method"]?.GetValue<string>();
            var id = message["id"];
            if (method == "initialize")
            {
                initialize = id?.DeepClone();
                Send(new JsonObject { ["id"] = 100, ["method"] = "roots/list" });
            }
            else if (id is JsonValue number && number.GetValueKind() == System.Text.Json.JsonValueKind.Number && number.GetValue<double>() == 100)
            {
                root = message["result"]!["roots"]?.DeepClone();
                Send(new JsonObject { ["id"] = initialize?.DeepClone(), ["result"] = new JsonObject { ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() } } });
            }
            else if (method == "tools/list")
            {
                var schema = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject { ["text"] = new JsonObject { ["type"] = "string" }, ["pathFilter"] = new JsonObject { ["type"] = "string" }, ["limit"] = new JsonObject { ["type"] = "integer" } },
                    ["required"] = new JsonArray("text"),
                };
                Send(new JsonObject { ["id"] = id?.DeepClone(), ["result"] = new JsonObject { ["tools"] = new JsonArray(new JsonObject { ["name"] = "code_search", ["inputSchema"] = schema }) } });
            }
            else if (method == "tools/call")
            {
                var arguments = message["params"]!["arguments"]!.AsObject();
                var text = arguments["text"] is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String ? value.GetValue<string>() : null;
                if (text == "cancel") { File.WriteAllText("search-entered", ""); continue; }
                if (text == "needs-auth")
                {
                    Send(new JsonObject { ["id"] = id?.DeepClone(), ["result"] = new JsonObject { ["isError"] = true, ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "You need to log in to JetBrains AI Platform first" }) } });
                    continue;
                }
                if (text == "large")
                {
                    Send(new JsonObject { ["id"] = id?.DeepClone(), ["result"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = new string('x', 50_000) }) } });
                    continue;
                }
                Write(Console.Error, "Authorization: Bearer fixture-mcp-private");
                var echo = new JsonObject();
                if (root is not null) echo["root"] = root.DeepClone();
                foreach (var (key, item) in arguments) echo[key] = item?.DeepClone();
                Send(new JsonObject { ["id"] = id?.DeepClone(), ["result"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = echo.ToJsonString() }) } });
            }
        }
        return 0;
    }
}