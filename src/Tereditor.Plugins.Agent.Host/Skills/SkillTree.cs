using System.Text;

namespace Tereditor.Plugins.Agent.Host.Skills;

/// <summary>How much a source may hold. A repository is not trusted, so everything read from one is bounded.</summary>
internal sealed record SkillLimits
{
    /// <summary>The largest single file of a skill.</summary>
    public long FileBytes { get; init; } = 1 << 20;
    /// <summary>The largest skill.</summary>
    public long SkillBytes { get; init; } = 10 << 20;
    /// <summary>The most files of a skill.</summary>
    public int SkillFiles { get; init; } = 500;
    /// <summary>The most files a repository or folder may list.</summary>
    public int Entries { get; init; } = 100_000;
    /// <summary>The most skills that are listed.</summary>
    public int Skills { get; init; } = 300;
    /// <summary>The most a download may put on the disk.</summary>
    public long DownloadBytes { get; init; } = 256 << 20;
    /// <summary>How long a download may take.</summary>
    public TimeSpan DownloadTime { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>What an entry is. Only a file is ever copied; <see cref="Skipped"/> is a folder that is not looked into.</summary>
internal enum SkillEntryKind { File, Link, Module, Skipped }

/// <summary>One entry of a source: its path with forward slashes, what it is, and where its content is found.</summary>
/// <param name="Key">The Git object's id, or the file's full path in a local folder.</param>
internal sealed record SkillEntry(string Path, SkillEntryKind Kind, bool Program, string Key);

/// <summary>The files of a source. Nothing is checked out: a repository's files stay Git objects until an approved skill is written.</summary>
internal interface ISkillTree
{
    /// <summary>The commit; empty for a local folder.</summary>
    string Commit { get; }

    IReadOnlyList<SkillEntry> Entries { get; }

    /// <summary>The size of each file; a file that was too large to download is missing from the answer.</summary>
    Task<IReadOnlyDictionary<string, long>> SizesAsync(IReadOnlyCollection<SkillEntry> files, CancellationToken cancellationToken);

    /// <summary>The content of each file by its <see cref="SkillEntry.Path"/>. Ask for sizes first: this reads whatever it is given.</summary>
    Task<IReadOnlyDictionary<string, byte[]>> ReadAsync(IReadOnlyCollection<SkillEntry> files, CancellationToken cancellationToken);
}

/// <summary>A local folder, read as it is. Links are listed and never followed.</summary>
internal sealed class FolderSkillTree : ISkillTree
{
    // Deeper than any layout the search looks at.
    private const int MaxDepth = 12;
    private static readonly string[] Silent = [".git", "__pycache__"];

    public string Commit => "";
    public IReadOnlyList<SkillEntry> Entries { get; }

    private FolderSkillTree(IReadOnlyList<SkillEntry> entries) => Entries = entries;

    /// <summary>Lists the folder; blocking, so call it off the UI thread.</summary>
    public static FolderSkillTree Open(string folder, SkillLimits limits, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(folder)) throw new InvalidOperationException($"There is no folder {folder} on the computer the project is on.");
        var entries = new List<SkillEntry>();
        var pending = new Stack<(DirectoryInfo Folder, string Prefix, int Depth)>([(new DirectoryInfo(folder), "", 0)]);
        while (pending.TryPop(out var next))
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileSystemInfo[] children;
            try { children = [.. next.Folder.EnumerateFileSystemInfos()]; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException && next.Depth > 0) { continue; }
            foreach (var child in children)
            {
                if (entries.Count >= limits.Entries) throw new InvalidOperationException("This folder holds too many files. Type the folder that holds the skills.");
                var path = next.Prefix + child.Name;
                if (child.LinkTarget is not null) entries.Add(new(path, SkillEntryKind.Link, false, child.FullName));
                else if (child is DirectoryInfo directory)
                {
                    if (Silent.Contains(child.Name)) continue;
                    if (child.Name == "node_modules" || next.Depth >= MaxDepth) entries.Add(new(path, SkillEntryKind.Skipped, false, child.FullName));
                    else pending.Push((directory, path + "/", next.Depth + 1));
                }
                else if (child is FileInfo file)
                    entries.Add(new(path, SkillEntryKind.File, !OperatingSystem.IsWindows() && (file.UnixFileMode & UnixFileMode.UserExecute) != 0, child.FullName));
            }
        }
        return new([.. entries.OrderBy(entry => entry.Path, StringComparer.Ordinal)]);
    }

    public Task<IReadOnlyDictionary<string, long>> SizesAsync(IReadOnlyCollection<SkillEntry> files, CancellationToken cancellationToken)
    {
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (new FileInfo(file.Key) is { Exists: true } info) sizes[file.Path] = info.Length;
        }
        return Task.FromResult<IReadOnlyDictionary<string, long>>(sizes);
    }

    public async Task<IReadOnlyDictionary<string, byte[]>> ReadAsync(IReadOnlyCollection<SkillEntry> files, CancellationToken cancellationToken)
    {
        var contents = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        // .NET reports a pipe or a device as a file without a length, and opening one could wait forever, so an empty file is not opened.
        foreach (var file in files) contents[file.Path] = new FileInfo(file.Key).Length == 0 ? [] : await File.ReadAllBytesAsync(file.Key, cancellationToken);
        return contents;
    }
}

/// <summary>The files of one commit in a bare repository that <see cref="SkillGit"/> downloaded.</summary>
internal sealed class GitSkillTree : ISkillTree
{
    private readonly SkillGit git;
    private readonly string repository;

    public string Commit { get; }
    public IReadOnlyList<SkillEntry> Entries { get; }

    private GitSkillTree(SkillGit git, string repository, string commit, IReadOnlyList<SkillEntry> entries) => (this.git, this.repository, Commit, Entries) = (git, repository, commit, entries);

    public static async Task<GitSkillTree> OpenAsync(SkillGit git, string repository, string commit, SkillLimits limits, CancellationToken cancellationToken)
    {
        var listed = await git.RunAsync(repository, ["ls-tree", "-r", "-z", "--full-tree", commit], cancellationToken, limit: 64 << 20);
        if (!listed.Ok) throw new InvalidOperationException("The repository's files could not be listed.");
        var entries = new List<SkillEntry>();
        // <mode> <type> <id>\t<path>\0. A path that is not UTF-8 gets the replacement character, which the name check refuses.
        foreach (var record in Encoding.UTF8.GetString(listed.Output).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (entries.Count >= limits.Entries) throw new InvalidOperationException("This repository holds too many files.");
            var tab = record.IndexOf('\t');
            if (tab < 0 || record[..tab].Split(' ') is not [var mode, _, var id]) continue;
            entries.Add(new(record[(tab + 1)..], mode switch { "120000" => SkillEntryKind.Link, "160000" => SkillEntryKind.Module, _ => SkillEntryKind.File }, mode == "100755", id));
        }
        return new(git, repository, commit, entries);
    }

    public async Task<IReadOnlyDictionary<string, long>> SizesAsync(IReadOnlyCollection<SkillEntry> files, CancellationToken cancellationToken)
    {
        if (files.Count == 0) return new Dictionary<string, long>();
        var ids = files.Select(file => file.Key).Distinct().ToArray();
        var listed = await git.RunAsync(repository, ["cat-file", "--batch-check=%(objectname) %(objecttype) %(objectsize)"], cancellationToken, string.Join('\n', ids) + "\n");
        if (!listed.Ok) throw new InvalidOperationException("The repository's files could not be read.");
        // An object the download left out answers "<id> missing".
        var sizes = Encoding.ASCII.GetString(listed.Output).Split('\n').Select(line => line.Split(' ')).Where(parts => parts is [_, "blob", _])
            .GroupBy(parts => parts[0]).ToDictionary(group => group.Key, group => long.Parse(group.First()[2], System.Globalization.CultureInfo.InvariantCulture));
        return files.Where(file => sizes.ContainsKey(file.Key)).ToDictionary(file => file.Path, file => sizes[file.Key], StringComparer.Ordinal);
    }

    public async Task<IReadOnlyDictionary<string, byte[]>> ReadAsync(IReadOnlyCollection<SkillEntry> files, CancellationToken cancellationToken)
    {
        if (files.Count == 0) return new Dictionary<string, byte[]>();
        var read = await git.RunAsync(repository, ["cat-file", "--batch"], cancellationToken, string.Join('\n', files.Select(file => file.Key).Distinct()) + "\n", limit: 512 << 20);
        if (!read.Ok) throw new InvalidOperationException("The repository's files could not be read.");
        // "<id> blob <size>\n<content>\n" for each id, in order.
        var blobs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (var at = 0; at < read.Output.Length;)
        {
            var end = Array.IndexOf(read.Output, (byte)'\n', at);
            if (end < 0) break;
            var header = Encoding.ASCII.GetString(read.Output, at, end - at).Split(' ');
            at = end + 1;
            if (header is not [var id, "blob", var text] || !int.TryParse(text, out var size) || at + size > read.Output.Length) continue;
            blobs[id] = read.Output[at..(at + size)];
            at += size + 1;
        }
        return files.ToDictionary(file => file.Path, file => blobs.GetValueOrDefault(file.Key) ?? throw new InvalidOperationException($"{file.Path} could not be read."), StringComparer.Ordinal);
    }
}