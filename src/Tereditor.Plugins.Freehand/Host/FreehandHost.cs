using System.Collections.Concurrent;

using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Freehand.Host;

/// <summary>
/// The Freehand plugin's host half. It registers the ACP child profile, keeps tereditor's Freehand folder and the ACP agent that runs
/// <c>freehand acp</c> up to date, answers ACP's asks for the pane, finds Freehand and downloads the pinned copy on a click. ACP is its dependency,
/// so it activates after ACP and stops before it.
/// </summary>
public sealed class FreehandHost : PluginHostModule
{
    /// <summary>tereditor's state directory; a check sets its own.</summary>
    internal string? State { get; init; }
    /// <summary>Whether this host is Windows; a check sets its own.</summary>
    internal bool? Windows { get; init; }

    public override PluginContract Contract => FreehandContract.Contract;

    // By id only, with no AgentNames: a custom agent the user made for `freehand acp` runs in Freehand's own home, which has no tereditor server.
    internal static readonly AcpChildProfile Profile = new(FreehandManifest.Id, "Freehand")
    {
        AgentIds = [FreehandLaunch.AgentId],
        McpVariable = FreehandLaunch.McpVariable,
        InstructionsVariable = FreehandLaunch.InstructionsVariable
    };

    private const string Header = """
        # You are running inside tereditor

        This is a tereditor workspace terminal or chat, not a bare shell; the user sees your files, editor, diff and terminals.
        tereditor's tools are the MCP server `tereditor`. The session's first message says how to list and call an MCP server's tools from bash.

        """;

    public override async ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context)
    {
        var acp = context.Dependency(AcpContract.Contract);
        var state = State ?? context.StateDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tereditor");
        var windows = Windows ?? OperatingSystem.IsWindows();
        var home = new FreehandHome(state);
        var managed = new FreehandManaged(FreehandLaunch.ManagedPath(state), (folder, token) => FreehandManaged.ResolveUvAsync(context, folder, token), context.TrackRuntimeProcess);
        var listed = new ConcurrentDictionary<string, IReadOnlyList<string>>();
        context.ExternalFiles(workspaceId => listed.GetValueOrDefault(workspaceId, []));
        if (!windows)
            context.AgentSkillFolders(root =>
            {
                AgentSkillFolder At(string scope, bool own, params string[] path) => new(FreehandManifest.Id, "Freehand", scope, Path.Combine(path)) { Own = own };
                return
                [
                    At(AgentSkillFolder.User, true, home.Home, "skills"),
                    .. root.Length > 0 ? [At(AgentSkillFolder.Project, true, root, ".freehand", "skills"), At(AgentSkillFolder.Project, false, root, ".agents", "skills")] : Array.Empty<AgentSkillFolder>()
                ];
            });
        // tereditor rewrites its instruction file, so it opens for reading only.
        context.ReadOnlyExternalFiles(_ => [home.Instructions]);
        var prepare = new SemaphoreSlim(1, 1);
        // Ends with the plugin: ACP still takes calls from a stopped plugin, so a write left running would bring back an agent the user removed.
        var stop = new CancellationTokenSource();
        // What ACP was last told about the program (AcpChildProfile.Missing).
        var told = "";

        // The real program in use (not tereditor's script), or null with the reason.
        async Task<(string? Program, string Detail, string Version)> FindAsync(FreehandSettings settings, CancellationToken token)
        {
            if (FreehandLaunch.Unsupported(windows) is { } unsupported) return (null, unsupported, "");
            if (settings.Source == FreehandSources.Managed)
                return managed.InstalledVersion() is { Length: > 0 } version ? (managed.ProgramPath, "", version)
                    : (null, "Freehand is not downloaded yet. Open Settings, choose Freehand and press Download.", "");
            // At startup the user's PATH may still be resolving: a miss before then is not one.
            await ExecutableSearch.WhenResolvedAsync(token);
            var command = settings.Command.Trim() is { Length: > 0 } typed ? typed : FreehandLaunch.Executable;
            var read = await FreehandProcess.RunAsync(command, ["--version"], new Dictionary<string, string>(), TimeSpan.FromSeconds(10), token, 400);
            return read is { ExitCode: 0 } ? (command, "", read.Output.Trim().Split('\n')[0].Replace("freehand ", "", StringComparison.Ordinal).Trim())
                : (null, $"Freehand is not installed. Install it ({FreehandLaunch.InstallUrl}) or choose the pinned copy in Settings › Freehand.", "");
        }

        string Instructions()
        {
            try { return Header + Compose(context.PromptTexts(FreehandManifest.Id, PromptPlacement.ToolList), context.PromptTexts(FreehandManifest.Id, PromptPlacement.Section)); }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                context.Log.Warn("Freehand gets no tereditor instructions: " + problem.Message);
                return "";
            }
        }

        // Writes the folder and the ACP agent from the settings and the Model source as they are now. Runs off every UI thread; one at a time.
        async Task<FreehandStatus> PrepareAsync(CancellationToken caller)
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(caller, stop.Token);
            var token = either.Token;
            await prepare.WaitAsync(token);
            try
            {
                var settings = context.Settings<FreehandSettings>();
                var (program, detail, version) = await FindAsync(settings, token);
                var (installing, progress, error) = managed.State();
                var status = new FreehandStatus(program is not null, detail)
                {
                    Source = settings.Source == FreehandSources.Managed ? FreehandSources.Managed : FreehandSources.System,
                    Version = version,
                    ManagedVersion = managed.InstalledVersion(),
                    Installing = installing,
                    Progress = progress,
                    Error = error
                };
                // Told before the return: tereditor's script exists whether Freehand does or not, so ACP cannot see this itself.
                var missing = program is null ? detail : "";
                if (missing != told)
                {
                    await acp.RequestAsync(AcpContract.ChildRegister, Profile with { Missing = missing }, token);
                    told = missing;
                }
                if (windows) return status;
                var problem = await home.WriteAsync(program, detail, AcpMcpBridge.CurrentCommand(), Instructions(), token);
                if (problem is not null) context.Log.Warn(problem);
                await SyncAgentAsync(acp, home.Program, context.AgentLaunchContributions(FreehandManifest.Id), settings.Model, token);
                return status with { LaunchCommand = home.Program };
            }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or PluginCallException)
            {
                context.Log.Warn("could not prepare Freehand: " + problem.Message);
                return new(false, "tereditor could not write its Freehand folder: " + problem.Message);
            }
            finally { prepare.Release(); }
        }

        // A download that ends with Settings closed still reaches ACP.
        managed.Finished = () => _ = Task.Run(() => PrepareAsync(CancellationToken.None));
        context.Method(FreehandContract.Status, async (_, _, token) => await PrepareAsync(token));
        context.Method(FreehandContract.Install, async (_, _, token) =>
        {
            if (!windows) managed.Start();
            return await PrepareAsync(token);
        });
        context.Method(FreehandContract.CancelInstall, async (_, _, token) => { managed.Cancel(); return await PrepareAsync(token); });
        context.Method(FreehandContract.Remove, async (_, _, token) => { managed.Remove(); return await PrepareAsync(token); });
        // Turning the plugin off deletes the pinned copy, as Pi and omp do. The home (sign-in, sessions) stays: it is the user's. The ACP agent
        // stays too: a stop is also a shutdown, which must not delete it.
        context.OnUserDisabled(() =>
        {
            managed.Remove();
            return ValueTask.CompletedTask;
        });
        context.OnSettings<FreehandSettings>(changed => _ = Task.Run(() => PrepareAsync(CancellationToken.None)));

        // ACP publishes on its own thread: hop off it before reading any file or running Freehand.
        acp.Subscribe(AcpContract.ChildAsk, ask =>
        {
            if (ask.PluginId != FreehandManifest.Id) return;
            _ = Task.Run(async () =>
            {
                AcpChildAnswer answer;
                try
                {
                    var settings = context.Settings<FreehandSettings>();
                    var (program, detail, _) = await FindAsync(settings, CancellationToken.None);
                    var account = await AccountAsync(program, detail, home.Home, context.AgentLaunchContributions(FreehandManifest.Id));
                    answer = FreehandFiles.Answer(ask, home.Home, home.Instructions, home.Hook, account);
                }
                catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    context.Log.Warn("could not read Freehand's files: " + problem.Message);
                    answer = new(ask.QueryId) { Notes = [new("context", "Freehand's files could not be read: " + problem.Message)] };
                }
                IReadOnlyList<string> paths = [.. answer.Files.Select(file => file.Path).Concat(answer.Items.Select(item => item.Path))
                    .Concat(answer.Values.Where(value => value.Open && value.Path.Length > 0 && File.Exists(value.Path)).Select(value => value.Path)).Where(path => path != home.Instructions).Distinct()];
                listed[ask.WorkspaceId] = paths;
                if (ask.WorkspaceRoot.Length > 0) listed[ask.WorkspaceRoot] = paths;
                try { await acp.RequestAsync(AcpContract.ChildAnswer, answer); }
                catch (PluginCallException problem) { context.Log.Debug("ACP did not take the answer: " + problem.Message); }
            });
        });
        await prepare.WaitAsync();
        try { await acp.RequestAsync(AcpContract.ChildRegister, Profile with { Missing = told }); }
        finally { prepare.Release(); }
        // The folder and the ACP agent are written in the background, so activation never waits on Freehand. The Model source can change at any time
        // and nothing tells this plugin, so the contributions (in memory) are compared every few seconds and the ACP agent follows a change.
        _ = Task.Run(async () =>
        {
            var seen = "";
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            do
            {
                var now = Fingerprint(context.AgentLaunchContributions(FreehandManifest.Id));
                if (now != seen)
                {
                    seen = now;
                    await PrepareAsync(stop.Token);
                }
            }
            while (await timer.WaitForNextTickAsync(stop.Token));
        }, CancellationToken.None).ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        return async () =>
        {
            await stop.CancelAsync();
            // The write that was running lets go once it ended.
            await prepare.WaitAsync();
            prepare.Release();
            managed.Cancel();
            try { await acp.RequestAsync(AcpContract.ChildWithdraw, new AcpChildWithdraw(FreehandManifest.Id)); }
            catch (PluginCallException) { }
        };
    }

    private static string Fingerprint(IReadOnlyList<AgentLaunchContribution> contributions) =>
        string.Join("\n", contributions.Select(contribution => string.Join("\u0001", contribution.Arguments) + "\u0002" + string.Join("\u0001", contribution.Environment.Select(pair => pair.Key + "=" + pair.Value)) + "\u0002" + contribution.BlockedReason + "\u0002" + contribution.Provider));

    internal static string Compose(IReadOnlyList<string> tools, IReadOnlyList<string> sections) =>
        (tools.Count == 0 ? "" : "Prefer available tereditor MCP tools; disabled plugins may hide tools:\n\n" + string.Concat(tools.Select(item => "- " + item + "\n")))
        + string.Concat(sections.Select(section => "\n" + section.TrimEnd('\n') + "\n"));

    /// <summary>
    /// Keeps ACP's Freehand agent (<see cref="FreehandLaunch.AgentId"/>) running tereditor's program with the Model source's flags. What the user set on
    /// the agent (on or off, mode, folder, their own variables) stays; only the program, the arguments and tereditor's variables change, and only when
    /// they differ.
    /// </summary>
    internal static async Task SyncAgentAsync(IPluginDependencyHandle acp, string program, IReadOnlyList<AgentLaunchContribution> contributions, string model, CancellationToken token)
    {
        var list = await acp.RequestAsync(AcpContract.Agents, new AcpNoParams(), token);
        var existing = list.Agents.FirstOrDefault(agent => agent.Id == FreehandLaunch.AgentId);
        var args = FreehandLaunch.AcpArguments(contributions, model);
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in existing?.Env ?? new Dictionary<string, string>()) if (!FreehandLaunch.OwnedVariables.Contains(name)) env[name] = value;
        foreach (var (name, value) in FreehandLaunch.AcpEnvironment(contributions, model.Length > 0)) env[name] = value;
        if (existing is not null && existing.Command == program && existing.CommandOverride.Length == 0 && existing.Args.SequenceEqual(args)
            && existing.Env.Count == env.Count && existing.Env.All(pair => env.TryGetValue(pair.Key, out var value) && value == pair.Value)) return;
        var entry = (existing ?? new AcpAgentEntry(FreehandLaunch.AgentId, "Freehand", program) { Description = "Freehand over ACP, set up by the Freehand plugin. It runs commands without asking." })
            with
        { Command = program, CommandOverride = "", Origin = "custom" };
        entry.Args = args;
        entry.Env = env;
        // Not canceled halfway: the caller's stop waits for it, and then nothing is written any more.
        token.ThrowIfCancellationRequested();
        await acp.RequestAsync(AcpContract.AddAgent, entry, CancellationToken.None);
    }

    /// <summary>
    /// The Account tab: the sign-ins and keys <c>freehand status</c> reports for tereditor's home (names and kinds only: the e-mail address and every
    /// other word of the output are dropped, never logged), and the model provider Freehand runs under.
    /// </summary>
    internal static async Task<IReadOnlyList<AcpChildValue>> AccountAsync(string? program, string detail, string home, IReadOnlyList<AgentLaunchContribution> contributions)
    {
        var values = new List<AcpChildValue>();
        FreehandRun? read = null;
        if (program is not null)
        {
            try { read = await FreehandProcess.RunAsync(program, ["status"], new Dictionary<string, string> { [FreehandLaunch.HomeVariable] = home }, TimeSpan.FromSeconds(10), CancellationToken.None, 4000); }
            catch (OperationCanceledException) { }
        }
        var (signedIn, keys, copilot, provider) = ParseStatus(read?.Output ?? "");
        values.Add(new("account", "ChatGPT", program is null ? "Not known: " + detail : read is null ? "Not known: freehand status did not answer." : signedIn ? "Signed in" : "Not signed in")
        { SignIn = program is null || read is null ? AcpSignInState.Unknown : signedIn ? AcpSignInState.SignedIn : AcpSignInState.Absent });
        foreach (var (name, where) in keys) values.Add(new("account", name, where == "environment" ? "Set in the environment" : "Saved in Freehand") { SignIn = AcpSignInState.SignedIn });
        if (copilot) values.Add(new("account", "GitHub Copilot", "Set up") { SignIn = AcpSignInState.SignedIn });
        // First, as on every agent's Account tab.
        values.Insert(0, new("account", "Provider", AgentLaunchComposition.ProviderName(contributions) is { } source ? source + " (Model source)"
            : provider.Length > 0 ? provider + " (Freehand's own)" : "Freehand's own")
        {
            Note = "Choose another in Settings › Freehand › Model source."
        });
        return values;
    }

    /// <summary>Reads <c>freehand status</c> (0.1.5): whether ChatGPT is signed in, the key names and where each is, Copilot, and the provider of new sessions.</summary>
    internal static (bool SignedIn, IReadOnlyList<(string Name, string Where)> Keys, bool Copilot, string Provider) ParseStatus(string output)
    {
        var keys = new List<(string, string)>();
        bool signedIn = false, copilot = false;
        var provider = "";
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("Signed in with ChatGPT", StringComparison.Ordinal)) signedIn = true;
            else if (line.StartsWith("API key ", StringComparison.Ordinal) && line.LastIndexOf(':') is var colon and > 8)
            {
                var name = line[8..colon].Trim();
                var where = line[(colon + 1)..].Trim();
                if (name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') && where is "environment" or "saved") keys.Add((name, where));
            }
            else if (line.StartsWith("GitHub Copilot: configured", StringComparison.Ordinal)) copilot = true;
            else if (line.StartsWith("Provider of new sessions: ", StringComparison.Ordinal))
                provider = new string([.. line["Provider of new sessions: ".Length..].TakeWhile(c => char.IsAsciiLetterOrDigit(c) || c == '-')]);
        }
        return (signedIn, keys, copilot, provider);
    }
}