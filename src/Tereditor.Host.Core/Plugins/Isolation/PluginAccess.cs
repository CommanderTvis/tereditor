using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Isolation;

namespace Tereditor.Host.Core.Plugins.Isolation;

/// <summary>What the user's grants mean for one external plugin: the folders and rights its process gets, and the calls it may make.</summary>
internal static class PluginAccess
{
    private static readonly StringComparison Paths = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>What <paramref name="manifest"/> asks for and <paramref name="grant"/> does not hold. A grant for another folder holds nothing.</summary>
    public static IReadOnlyList<string> Ungranted(PluginManifest manifest, string? directory, PluginGrant? grant)
    {
        var held = Holds(grant, directory) ? grant!.Permissions : [];
        return [.. PluginPermissions.Normalize(manifest.Permissions).Where(permission => !PluginPermissions.Allows([.. held], permission))];
    }

    /// <summary>What the plugin gets: everything it asks for once the user agreed, and nothing it does not ask for, whatever the grant holds.</summary>
    public static IReadOnlyList<string> Granted(PluginManifest manifest, string? directory, PluginGrant? grant)
    {
        var missing = Ungranted(manifest, directory, grant);
        return [.. PluginPermissions.Normalize(manifest.Permissions).Where(permission => !missing.Contains(permission))];
    }

    /// <summary>Why a plugin with <paramref name="granted"/> may not call <paramref name="member"/>, or null when it may. A member not in <paramref name="members"/> is refused.</summary>
    public static IsoCallException? Refusal(IReadOnlyDictionary<int, string> members, int member, IReadOnlyCollection<string> granted)
    {
        if (!members.TryGetValue(member, out var needed)) return new(IsoError.Unknown, $"External plugins cannot call the member {member}.");
        if (needed.Length == 0) return null;
        if (PluginPermissions.Covering(needed) is not { } permission) return new(IsoError.Denied, $"This needs {needed}, which external plugins cannot have.");
        return PluginPermissions.Allows(granted, permission) ? null : new(IsoError.Denied, $"This needs the permission \"{permission}\", which the plugin does not have.");
    }

    private static bool Holds(PluginGrant? grant, string? directory) => grant is not null && (grant.Folder.Length == 0 || directory is not null && string.Equals(grant.Folder, directory, Paths));

    /// <summary>
    /// The folders that "your open projects" means now, as the state names them: each open project, tereditor's own folder for its
    /// worktrees and any workspace elsewhere. A folder inside another one is left out. That keeps the list the same when a worktree
    /// comes or goes in tereditor's folder, so the plugin need not restart, and a plugin that may write a project cannot swap a folder in it
    /// for a link and get what the link names at its next start.
    /// </summary>
    public static IReadOnlyList<string> ProjectRoots(HostState state, string stateDirectory)
    {
        var all = state.Projects.SelectMany(project => new[] { project, WorktreePaths.ProjectDirectory(project, stateDirectory) }
            .Concat(state.WorkspacesOf(project).Select(workspace => workspace.Path))).Select(Trim).Distinct().OrderBy(path => path.Length).ThenBy(path => path, StringComparer.Ordinal);
        var roots = new List<string>();
        foreach (var path in all)
            if (!roots.Any(root => Within(path, root))) roots.Add(path);
        return roots;
    }

    /// <summary>
    /// The sandbox of a plugin's process. It reads the disk. <paramref name="log"/> hears of each folder that was left out. A plugin whose
    /// own folder cannot be given to it throws with the reason.
    /// </summary>
    public static PluginSandbox Sandbox(string runner, string? dotnet, string? path, string directory, string stateDirectory, string storage,
        IReadOnlyCollection<string> granted, IReadOnlyList<string> projects, Action<string> log)
    {
        var state = PluginSandbox.Resolve(stateDirectory) ?? throw new DirectoryNotFoundException($"{stateDirectory} does not exist.");
        var secrets = Secrets(state);
        var own = PluginSandbox.Resolve(directory) ?? throw new DirectoryNotFoundException($"{directory} does not exist.");
        // A plugin installed in tereditor's own plugins folder lies inside the state directory, which is a secret as a whole.
        if (!Within(own, Path.Combine(state, "plugins"), strictly: true) && Exposes(own, secrets) is { } why)
            throw new InvalidOperationException($"The plugin's folder {directory} {why}, so the plugin cannot get it. Move the plugin to a folder of its own.");
        var read = new List<string> { Resolved(Path.GetDirectoryName(runner)!), own };
        if (dotnet is not null) read.Add(Resolved(dotnet));
        var write = new List<string> { Resolved(storage) };
        var tools = new List<string>();
        var programs = granted.Contains(PluginPermissions.Programs);
        var reads = PluginPermissions.Allows(granted, PluginPermissions.ProjectsRead);
        // projects.write covers each open project folder whole, .git/hooks included, on purpose: the user accepted that when they
        // granted it. A hook written there runs outside this sandbox when Git runs it, so the grant also allows code to run later.
        if (reads)
            foreach (var project in projects)
            {
                var worktrees = Path.Combine(stateDirectory, "worktrees");
                if (Within(project, worktrees)) Directory.CreateDirectory(project);
                if (!Directory.Exists(project)) continue;
                var found = PluginSandbox.Resolve(project);
                var refusal = found is null || new DirectoryInfo(project).LinkTarget is not null ? "is a link"
                    : Within(found, Path.Combine(state, "worktrees"), strictly: true) ? null : Exposes(found, secrets);
                if (refusal is not null) log($"The plugin does not get {project}: the folder {refusal}.");
                else (granted.Contains(PluginPermissions.ProjectsWrite) ? write : read).Add(found!);
            }
        if (programs)
            foreach (var folder in (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Where(Path.IsPathFullyQualified))
                if (Directory.Exists(folder) && PluginSandbox.Resolve(folder) is { } found && Exposes(found, secrets) is null && !read.Concat(write).Concat(tools).Any(known => Within(found, known)))
                    tools.Add(found);
        return new()
        {
            Identity = write[0],
            Read = [.. read.Distinct()],
            Write = [.. write.Distinct()],
            ProgramFolders = tools,
            Denied = [.. secrets.Where(secret => File.Exists(secret) || Directory.Exists(secret))],
            Network = granted.Contains(PluginPermissions.Network),
            Programs = programs,
            Watch = reads,
        };
    }

    private static string Resolved(string path) => PluginSandbox.Resolve(path) ?? throw new DirectoryNotFoundException($"{path} does not exist.");

    // Keys, sign-ins and what runs when the user signs in, by their usual places. No grant reaches them: a folder that is one of these,
    // or holds one, is never given to a plugin. Tereditor's state directory has the hosts' sockets and tokens and every plugin's storage.
    private static readonly string[] InHome =
    [
        ".ssh", ".gnupg", ".aws", ".azure", ".kube", ".docker", ".netrc", ".npmrc", ".pypirc", ".git-credentials", ".password-store", ".claude", ".codex", ".pi",
        ".config/gcloud", ".config/gh", ".config/git", ".config/op", ".config/google-chrome", ".config/chromium", ".config/autostart", ".config/systemd",
        ".mozilla", ".thunderbird", ".local/share/keyrings", ".local/share/kwalletd",
        ".bashrc", ".bash_profile", ".bash_history", ".profile", ".zshrc", ".zshenv", ".zprofile", ".zsh_history", ".config/fish",
        "Library/Keychains", "Library/Application Support", "Library/Cookies", "Library/Mail", "Library/Messages", "Library/Safari", "Library/LaunchAgents", "Library/Containers",
        "AppData/Roaming", "AppData/Local/Google", "AppData/Local/Microsoft", "AppData/Local/Mozilla",
    ];

    private static IReadOnlyList<string> Secrets(string state)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var usual = home.Length == 0 ? [] : InHome.Select(name => Path.Combine(PluginSandbox.Resolve(home) ?? home, name.Replace('/', Path.DirectorySeparatorChar)));
        // A key folder that is a link is a secret at both ends.
        return [.. new[] { state }.Concat(usual).SelectMany(path => new[] { path, PluginSandbox.Resolve(path) ?? path }).Distinct()];
    }

    // Why a folder cannot be given away, or null.
    private static string? Exposes(string folder, IReadOnlyList<string> secrets)
    {
        if (Path.GetPathRoot(folder) == folder) return "is the whole disk";
        if (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } home && Within(PluginSandbox.Resolve(home) ?? home, folder)) return "holds your home folder";
        return secrets.FirstOrDefault(secret => Within(secret, folder) || Within(folder, secret)) is { } found ? $"holds, or is part of, {found}, which tereditor never gives to a plugin" : null;
    }

    private static bool Within(string path, string folder, bool strictly = false) =>
        !strictly && string.Equals(Trim(path), Trim(folder), Paths) || Trim(path).StartsWith(Trim(folder) + Path.DirectorySeparatorChar, Paths);

    private static string Trim(string path) => Path.TrimEndingDirectorySeparator(path);
}