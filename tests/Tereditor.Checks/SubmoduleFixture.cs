using Tereditor.Checks.E2E;

namespace Tereditor.Checks;

/// <summary>
/// Real repositories with submodules, all on this disk: one of each kind the host has to handle. Fixtures alone allow the
/// file transport for submodules, through the private Git configuration every check runs with.
/// </summary>
internal sealed class SubmoduleFixture : IDisposable
{
    internal const string Spaces = "libs/spä ce";
    private readonly string? configured = Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL");
    private readonly string? noSystem = Environment.GetEnvironmentVariable("GIT_CONFIG_NOSYSTEM");

    internal string Root { get; }
    internal string Super { get; }
    internal string Lib => Path.Combine(Root, "lib.git");
    internal string Tool => Path.Combine(Root, "tool.git");

    internal SubmoduleFixture(string root)
    {
        Root = Posix(root);
        if (Directory.Exists(Root)) IsolatedGit.DeleteFixture(Root);
        Directory.CreateDirectory(Root);
        var config = Path.Combine(Root, "gitconfig");
        File.WriteAllText(config, "[user]\n\tname = tereditor Checks\n\temail = checks@tereditor.invalid\n[commit]\n\tgpgsign = false\n[init]\n\tdefaultBranch = main\n[protocol \"file\"]\n\tallow = always\n");
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", config);
        Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
        foreach (var name in new[] { "lib", "inner", "spä ce" }) Remote(name);
        // tool holds a submodule of its own, with a relative URL.
        var tool = Path.Combine(Root, "tool.work");
        Git(Root, "clone", "-q", Lib, tool);
        Git(tool, "submodule", "--quiet", "add", "../inner.git", "vendor/inner");
        Git(tool, "commit", "-qm", "Add inner");
        Git(Root, "clone", "-q", "--bare", tool, Tool);
        Super = Path.Combine(Root, "super");
        Create(Super);
    }

    private static string Posix(string path) => Tereditor.Host.Core.Posix.RealPath(Directory.CreateDirectory(path).FullName) ?? path;

    private void Remote(string name)
    {
        var work = Path.Combine(Root, name + ".work");
        Directory.CreateDirectory(Path.Combine(work, "src"));
        Git(work, "init", "-q");
        File.WriteAllText(Path.Combine(work, "src", "a.txt"), "one\n");
        File.WriteAllText(Path.Combine(work, ".gitignore"), "*.log\n");
        Git(work, "add", ".");
        Git(work, "commit", "-qm", "First " + name);
        File.AppendAllText(Path.Combine(work, "src", "a.txt"), "two\n");
        Git(work, "commit", "-qam", "Second " + name);
        Git(Root, "clone", "-q", "--bare", work, Path.Combine(Root, name + ".git"));
    }

    // Every submodule clean and checked out, committed and pushed.
    private void Create(string super)
    {
        Directory.CreateDirectory(super);
        Git(super, "init", "-q");
        File.WriteAllText(Path.Combine(super, "top.txt"), "top\n");
        Git(super, "add", ".");
        Git(super, "commit", "-qm", "Top");
        Git(Root, "clone", "-q", "--bare", super, Path.Combine(Root, "super.git"));
        Git(super, "remote", "add", "origin", Path.Combine(Root, "super.git"));
        Git(super, "submodule", "--quiet", "add", Lib, "libs/one");
        Git(super, "submodule", "--quiet", "add", "../lib.git", "libs/relative");
        Git(super, "submodule", "--quiet", "add", Tool, "libs/tool");
        Git(super, "submodule", "--quiet", "add", Path.Combine(Root, "spä ce.git"), Spaces);
        Git(super, "submodule", "--quiet", "update", "--init", "--recursive");
        Git(super, "commit", "-qm", "Add submodules");
        Git(super, "push", "-q", "-u", "origin", "main");
    }

    internal static string Git(string directory, params string[] arguments) => IsolatedGit.Run(directory, arguments).Trim();

    internal static string Raw(string directory, params string[] arguments) => IsolatedGit.Run(directory, arguments);

    internal string In(string path) => Path.Combine(Super, path);

    /// <summary>A commit made inside a submodule that no remote has.</summary>
    internal string CommitIn(string path, string text = "ahead\n", string message = "Local work")
    {
        File.AppendAllText(Path.Combine(In(path), "src", "a.txt"), text);
        Git(In(path), "commit", "-qam", message);
        return Git(In(path), "rev-parse", "HEAD");
    }

    /// <summary>A commit only the remote has.</summary>
    internal string RemoteCommit(string name)
    {
        var work = Path.Combine(Root, name + ".work");
        Git(work, "commit", "-q", "--allow-empty", "-m", "Remote only");
        Git(work, "push", "-q", Path.Combine(Root, name + ".git"), "HEAD:main");
        return Git(work, "rev-parse", "HEAD");
    }

    /// <summary>Gives the project its submodules back after their Git directories were deleted.</summary>
    internal void Rebuild()
    {
        foreach (var folder in Directory.EnumerateDirectories(In("libs"))) IsolatedGit.DeleteFixture(folder);
        foreach (var (at, from) in new[] { ("libs/tool", Path.Combine(Root, "tool.work")), ("libs/one", Path.Combine(Root, "lib.work")), (Spaces, Path.Combine(Root, "spä ce.work")) })
        {
            Git(Root, "clone", "-q", from, In(at));
            if (at == "libs/tool") Git(In(at), "-c", "protocol.file.allow=always", "submodule", "--quiet", "update", "--init");
        }
        Directory.CreateDirectory(In("libs/relative"));
    }

    /// <summary>A plain repository inside the project that is no submodule.</summary>
    internal string PlainNested(string path = "plain")
    {
        IsolatedGit.Repository(In(path));
        return In(path);
    }

    /// <summary>Leaves the project in a merge whose two sides record different commits of <c>libs/one</c>.</summary>
    internal void Conflict()
    {
        Git(Super, "checkout", "-qb", "side");
        Git(In("libs/one"), "checkout", "-q", "--detach", "HEAD~1");
        CommitIn("libs/one", "left\n", "Left");
        Git(Super, "commit", "-qam", "Left pointer");
        Git(Super, "checkout", "-q", "main");
        Git(In("libs/one"), "checkout", "-q", "main");
        CommitIn("libs/one", "right\n", "Right");
        Git(Super, "commit", "-qam", "Right pointer");
        try { Git(Super, "merge", "-q", "side"); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("The fixture merge must conflict.");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", configured);
        Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", noSystem);
    }
}