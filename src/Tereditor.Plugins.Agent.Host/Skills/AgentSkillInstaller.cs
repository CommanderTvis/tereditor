using System.Collections.Concurrent;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Agent.Host.Skills;

/// <summary>
/// Adds someone else's skills from a repository or a folder, for every agent plugin: downloads into a temporary folder on the user's click, lists the
/// skills, plans what a choice of them writes, and writes only the plan the user read. Nothing from the source ever runs. The folders come from every
/// agent plugin (<see cref="IPluginHostContext.ListAgentSkillFolders"/>), so one agent's pane can add a skill for the others.
/// </summary>
internal sealed class AgentSkillInstaller : IDisposable
{
    private const string Temporary = "tereditor-skills-";
    private const int MaxDownloads = 4;
    private const long MaxChosenBytes = 50 << 20;
    private static readonly TimeSpan Kept = TimeSpan.FromHours(1);

    // Plans of two panes could name the same folder.
    private static readonly SemaphoreSlim Writing = new(1, 1);

    private sealed class Download(string id)
    {
        public string Id => id;
        public CancellationTokenSource Stop { get; } = new();
        /// <summary>One request at a time reads the files; deleting them waits for it.</summary>
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public DateTime Used { get; set; } = DateTime.UtcNow;
        public string? Folder { get; set; }
        public SkillSource? Source { get; set; }
        public string Ref { get; set; } = "";
        public ISkillTree? Tree { get; set; }
        public IReadOnlyList<FoundSkill> Skills { get; set; } = [];
        public (string Hash, IReadOnlyList<PlannedSkill> Skills)? Plan { get; set; }
    }

    private readonly IPluginHostContext context;
    private readonly SkillLimits limits;
    private readonly string protocols;
    private readonly Lock gate = new();
    private readonly Dictionary<string, Download> downloads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlyList<string>> listed = new(StringComparer.Ordinal);
    private bool disposed;

    /// <param name="context">The plugin's host.</param>
    /// <param name="limits">The limits of a download; the checks make them small.</param>
    /// <param name="protocols">See <see cref="SkillGit"/>; the checks allow <c>file</c>.</param>
    public AgentSkillInstaller(IPluginHostContext context, SkillLimits? limits = null, string protocols = SkillGit.Protocols) =>
        (this.context, this.limits, this.protocols) = (context, limits ?? new(), protocols);

    /// <summary>
    /// Serves <see cref="AgentSkillsContract"/> for a plugin: the one registration every agent host makes. Every handler reads the disk or runs git, and the
    /// embedded host runs on the caller's thread, so each hops off it. Dispose the result with the plugin.
    /// </summary>
    public static AgentSkillInstaller Serve(IPluginHostContext context)
    {
        var installer = new AgentSkillInstaller(context);
        // A skill of the user is outside the workspace; its card opens it all the same. The host asks by workspace id and by root.
        context.ExternalFiles(workspace => installer.listed.GetValueOrDefault(workspace, []));
        context.Method(AgentSkillsContract.Folders, async (p, _, ct) => await Task.Run(() => installer.FoldersAsync(p, ct), ct));
        context.Method(AgentSkillsContract.Installed, async (p, _, ct) => await Task.Run(() => installer.InstalledAsync(p, ct), ct));
        context.Method(AgentSkillsContract.Fetch, async (p, call, ct) => await Task.Run(() => installer.FetchAsync(p, text => context.Publish(AgentSkillsContract.Progress, new(p.Id, text), call), ct), ct));
        context.Method(AgentSkillsContract.Plan, async (p, _, ct) => await Task.Run(() => installer.PlanAsync(p, ct), ct));
        context.Method(AgentSkillsContract.File, async (p, _, ct) => await Task.Run(() => installer.FileAsync(p, ct), ct));
        context.Method(AgentSkillsContract.Apply, async (p, _, ct) => await Task.Run(() => installer.ApplyAsync(p, ct), ct));
        context.Method(AgentSkillsContract.Discard, async (p, _, _) => { await Task.Run(() => installer.DiscardAsync(p.Id)); return p; });
        return installer;
    }

    private async Task<string> RootAsync(string workspaceId, CancellationToken cancellationToken) => (await context.WorkspaceAsync(workspaceId, cancellationToken))?.Path ?? "";

    public async Task<AgentSkillFolderList> FoldersAsync(AgentSkillQuery query, CancellationToken cancellationToken) =>
        new([.. context.ListAgentSkillFolders(await RootAsync(query.WorkspaceId, cancellationToken)).Where(folder => query.AgentId.Length == 0 || folder.AgentId == query.AgentId)]);

    /// <summary>Lists what is in an agent's folders. A folder without a readable <c>SKILL.md</c> is not a skill.</summary>
    public async Task<AgentSkillInstalledList> InstalledAsync(AgentSkillQuery query, CancellationToken cancellationToken)
    {
        var found = new List<AgentSkillInstalled>();
        foreach (var folder in (await FoldersAsync(query, cancellationToken)).Folders.DistinctBy(folder => (folder.Scope, folder.Path)))
        {
            string[] skills;
            try { skills = Directory.Exists(folder.Path) ? [.. Directory.EnumerateDirectories(folder.Path).Where(path => Path.GetFileName(path)[0] != '.' && File.Exists(Path.Combine(path, "SKILL.md"))).Order(StringComparer.Ordinal).Take(500)] : []; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            var origins = SkillSources.From(skills);
            foreach (var path in skills)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = Path.Combine(path, "SKILL.md");
                string description;
                try { description = new FileInfo(file).Length <= 1 << 20 ? SkillText.Header(await File.ReadAllTextAsync(file, cancellationToken)).Description : ""; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
                found.Add(new(Path.GetFileName(path), description, file, folder.Scope, origins.GetValueOrDefault(path, "")));
            }
        }
        IReadOnlyList<string> files = [.. found.Select(skill => skill.Path)];
        listed[query.WorkspaceId] = files;
        if (await RootAsync(query.WorkspaceId, cancellationToken) is { Length: > 0 } root) listed[root] = files;
        return new(found);
    }

    public async Task<AgentSkillFetched> FetchAsync(AgentSkillFetch fetch, Action<string> progress, CancellationToken cancellationToken)
    {
        // The id only ever names an entry here, never a folder.
        if (!Guid.TryParseExact(fetch.Id, "N", out _)) throw new InvalidOperationException("The download has no valid id.");
        var root = await RootAsync(fetch.WorkspaceId, cancellationToken);
        var source = SkillSource.Parse(fetch.Source, root, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        await ExpireAsync();
        var download = new Download(fetch.Id) { Source = source };
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (downloads.Count >= MaxDownloads) throw new InvalidOperationException("Other downloads are open. Close them first.");
            if (!downloads.TryAdd(fetch.Id, download)) throw new InvalidOperationException("This download is running already.");
        }
        try
        {
            return await InsideAsync(download, async token =>
            {
                progress(source.Local.Length > 0 ? "Reading the folder…" : "Connecting…");
                string start;
                if (source.Local.Length > 0) (download.Tree, start) = (FolderSkillTree.Open(source.Local, limits, token), source.Folder);
                else
                {
                    Sweep();
                    // The folder is the user's alone (0700) and has a name nobody can guess.
                    download.Folder = Directory.CreateTempSubdirectory(Temporary).FullName;
                    var git = new SkillGit(limits, protocols);
                    (var commit, start) = await git.DownloadAsync(source, download.Folder, progress, token);
                    download.Ref = source.Attempts.First(attempt => attempt.Folder == start).Ref;
                    progress("Reading the skills…");
                    download.Tree = await GitSkillTree.OpenAsync(git, download.Folder, commit, limits, token);
                }
                (download.Skills, var notes) = await SkillScan.FindAsync(download.Tree, start, source.Skill, limits, token);
                return new AgentSkillFetched(source.Label, download.Tree.Commit,
                    [.. download.Skills.Select(skill => new AgentSkillFound(skill.Folder, skill.Name, skill.Description, skill.Files.Count, skill.Files.Sum(file => file.Bytes), skill.Problem))], notes);
            }, cancellationToken);
        }
        catch
        {
            await DiscardAsync(fetch.Id);
            throw;
        }
    }

    public async Task<AgentSkillPlan> PlanAsync(AgentSkillChoice choice, CancellationToken cancellationToken)
    {
        var download = Find(choice.Id);
        return await InsideAsync(download, async token =>
        {
            var (plan, skills) = await MakeAsync(download, choice, token);
            download.Plan = (plan.Hash, skills);
            return plan;
        }, cancellationToken);
    }

    private async Task<(AgentSkillPlan Plan, IReadOnlyList<PlannedSkill> Skills)> MakeAsync(Download download, AgentSkillChoice choice, CancellationToken cancellationToken)
    {
        var skills = download.Skills.Where(skill => choice.Skills.Contains(skill.Folder)).ToArray();
        if (skills.Length == 0 || skills.Length != choice.Skills.Distinct().Count()) throw new InvalidOperationException("Choose a skill.");
        if (skills.FirstOrDefault(skill => skill.Problem.Length > 0) is { } wrong) throw new InvalidOperationException($"{wrong.Name} cannot be added. {wrong.Problem}");
        if (skills.Sum(skill => skill.Files.Sum(file => file.Bytes)) > MaxChosenBytes) throw new InvalidOperationException($"These skills are larger than {MaxChosenBytes >> 20} MB together. Choose fewer.");
        if (choice.Scope is not (AgentSkillFolder.User or AgentSkillFolder.Project)) throw new InvalidOperationException("Choose where the skills go.");
        var root = await RootAsync(choice.WorkspaceId, cancellationToken);
        if (choice.Scope == AgentSkillFolder.Project && root.Length == 0) throw new InvalidOperationException("No project is open.");
        var made = await SkillPlan.MakeAsync(download.Tree!, skills, context.ListAgentSkillFolders(root), choice.Agents, choice.Scope, root, cancellationToken);
        return made.Skills.Count == 0 ? throw new InvalidOperationException("Choose an agent.") : made;
    }

    // More lines than anyone reads in a dialog; the note says so.
    private const int MaxLines = 5000;

    public async Task<AgentSkillFileText> FileAsync(AgentSkillFileQuery query, CancellationToken cancellationToken)
    {
        var download = Find(query.Id);
        return await InsideAsync(download, async token =>
        {
            if (download.Plan is not { } plan || plan.Hash != query.Hash) throw SkillPlan.Changed();
            var skill = plan.Skills.FirstOrDefault(skill => skill.Target.Path == query.Target) ?? throw new InvalidOperationException("This file is not in the review.");
            byte[]? now = null, was = null;
            if (skill.Skill.Files.FirstOrDefault(file => file.Path == query.Path) is { } file)
            {
                now = (await download.Tree!.ReadAsync([file.Entry], token))[file.Entry.Path];
                if (SkillPlan.Hash(now) != skill.New[file.Path]) throw SkillPlan.Changed();
            }
            if (skill.Old.Files.TryGetValue(query.Path, out var old))
            {
                if (old.Hash.StartsWith("link ", StringComparison.Ordinal)) { if (now is null) return new([], $"This is a link to {old.Hash[5..]}. The link is removed. What it leads to stays."); }
                else if (old.Bytes > 1 << 20) { if (now is null) return new([], "This file is too large to show. It is removed."); }
                else
                {
                    was = old.Bytes == 0 ? [] : await File.ReadAllBytesAsync(Path.Combine(skill.Target.Path, query.Path), token);
                    if (SkillPlan.Hash(was) != old.Hash) throw SkillPlan.Changed();
                }
            }
            else if (now is null) throw new InvalidOperationException("This file is not in the review.");
            return Show(was, now);
        }, cancellationToken);
    }

    internal static AgentSkillFileText Show(byte[]? was, byte[]? now)
    {
        var after = now is null ? "" : SkillText.Decode(now);
        if (after is null) return new([], "This file is not text, so it cannot be shown.");
        var before = was is null ? "" : SkillText.Decode(was);
        static string Plain(string text) => SkillText.Reveal(text.TrimStart('\uFEFF').ReplaceLineEndings("\n")) is var shown && shown.EndsWith('\n') ? shown[..^1] : shown;
        // A file without a change is shown whole: the reader opened it to read it.
        IEnumerable<(char Kind, string Text)> lines = was is not null && now is not null && was.AsSpan().SequenceEqual(now) ? Plain(after).Split('\n').Select(line => (AgentLineDiff.Same, line)) : AgentLineDiff.Lines(Plain(before ?? ""), Plain(after));
        // One very long line would hide what is far to the right of it.
        AgentSkillLine[] shown = [.. lines.SelectMany(line => line.Text.Length <= 1000 ? [line.Text] : line.Text.Chunk(1000).Select(part => new string(part)), (line, part) => new AgentSkillLine(line.Kind.ToString(), part))];
        var note = before is null ? "The file that is there now is not text." : shown.Length == 0 ? "This file is empty." : "";
        return shown.Length <= MaxLines ? new(shown, note) : new([.. shown.Take(MaxLines), new("~", $"{shown.Length - MaxLines} more lines")], $"Only the first {MaxLines} lines are shown. Read the rest at the source before you add this skill.");
    }

    public async Task<AgentSkillApplied> ApplyAsync(AgentSkillApply apply, CancellationToken cancellationToken)
    {
        var download = Find(apply.Choice.Id);
        return await InsideAsync(download, async token =>
        {
            await Writing.WaitAsync(token);
            try
            {
                if (download.Plan is not { } shown || shown.Hash != apply.Hash) throw SkillPlan.Changed();
                var (plan, skills) = await MakeAsync(download, apply.Choice, token);
                if (plan.Hash != apply.Hash) throw SkillPlan.Changed();
                if (!apply.Replace && plan.Targets.FirstOrDefault(target => target.Exists) is { } there) throw new InvalidOperationException($"There is a skill at {there.Path} already. Nothing was written.");
                await SkillPlan.WriteAsync(download.Tree!, skills, Warn, token);
                var source = download.Source!;
                try
                {
                    SkillSources.Remember([.. skills.Select(skill => new SkillOrigin(skill.Target.Path, source.Label, source.Url, download.Ref, skill.Skill.Folder, download.Tree!.Commit, skill.New["SKILL.md"], DateTimeOffset.UtcNow))]);
                }
                // The skills are in place; only their cards will not say where they came from.
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { context.Log.Warn("could not remember where a skill came from: " + error.Message); }
                return new AgentSkillApplied([.. plan.Targets.Select(target => target.Path)]);
            }
            finally { Writing.Release(); }
        }, cancellationToken);
    }

    private void Warn(string message) => context.Log.Warn(message);

    private Download Find(string id)
    {
        lock (gate) return downloads.GetValueOrDefault(id) ?? throw new InvalidOperationException("The download is gone. Start again.");
    }

    // Runs one request of a download: alone, and stopped when the caller cancels or the download is discarded.
    private static async Task<T> InsideAsync<T>(Download download, Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        using var both = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, download.Stop.Token);
        await download.Gate.WaitAsync(both.Token);
        try { download.Used = DateTime.UtcNow; return await work(both.Token); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { throw new InvalidOperationException(error.Message, error); }
        finally { download.Gate.Release(); }
    }

    /// <summary>Stops a download and deletes its files once nothing reads them. An unknown id is no error: the dialog discards on every close.</summary>
    public async Task DiscardAsync(string id)
    {
        Download? download;
        lock (gate) downloads.Remove(id, out download);
        if (download is null) return;
        await download.Stop.CancelAsync();
        await download.Gate.WaitAsync();
        if (download.Folder is { } folder) SkillPlan.Remove(folder, Warn);
        // The gate stays taken and undisposed: a request that still waits for it sees the cancellation.
    }

    // A client that vanished cannot discard.
    private async Task ExpireAsync()
    {
        string[] old;
        lock (gate) old = [.. downloads.Values.Where(download => DateTime.UtcNow - download.Used > Kept && download.Gate.CurrentCount > 0).Select(download => download.Id)];
        foreach (var id in old) await DiscardAsync(id);
    }

    // What a host that was killed left behind. A link with such a name is not followed.
    private void Sweep()
    {
        try
        {
            foreach (var folder in new DirectoryInfo(Path.GetTempPath()).EnumerateDirectories(Temporary + "*"))
                if (folder.LinkTarget is null && DateTime.UtcNow - folder.LastWriteTimeUtc > TimeSpan.FromDays(1)) SkillPlan.Remove(folder.FullName, Warn);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Stops every download. Deleting the files waits for the requests that read them, off the caller's thread.</summary>
    public void Dispose()
    {
        string[] all;
        lock (gate) { disposed = true; all = [.. downloads.Keys]; }
        if (all.Length > 0) _ = Task.Run(async () => { foreach (var id in all) await DiscardAsync(id); });
    }
}