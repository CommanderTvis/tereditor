namespace Tereditor.Checks.E2E;

/// <summary>
/// A disposable clone with two commits and a remote. It clones the repository that TEREDITOR_TEST_GIT_SOURCE names, or a small
/// generated one, so the checks that use it run everywhere. Every case makes its own: cases of one run may be in different processes.
/// </summary>
internal static class GitCloneFixture
{
    /// <summary>A name Git quotes, which the checks leave untracked in the clone.</summary>
    internal const string UnusualFile = "space ü\tfile.txt";

    internal static void Clone(string root)
    {
        var source = ChangesFixture.Source ?? Generate(root + "-source");
        // Only the files at the top are checked out: a real source can be large.
        IsolatedGit.Run(Path.GetDirectoryName(root)!, "clone", "--no-local", "--depth=2", "--no-checkout", new Uri(Path.GetFullPath(source)).AbsoluteUri, root);
        IsolatedGit.Run(root, "sparse-checkout", "init", "--cone");
        IsolatedGit.Run(root, "sparse-checkout", "set", ".tereditor-test-only");
        IsolatedGit.Run(root, "checkout", "HEAD");
    }

    /// <summary>A local and a remote branch with the same nested name, on a remote whose own name has a slash.</summary>
    internal static void AddNestedBranches(string root, string commit)
    {
        IsolatedGit.Run(root, "branch", "feature/tree/local", commit);
        IsolatedGit.Run(root, "remote", "add", "tree/remote", root);
        IsolatedGit.Run(root, "update-ref", "refs/remotes/tree/remote/feature/tree/local", commit);
        IsolatedGit.Run(root, "symbolic-ref", "refs/remotes/tree/remote/HEAD", "refs/remotes/tree/remote/feature/tree/local");
    }

    private static string Generate(string path)
    {
        IsolatedGit.Repository(path, ("notes.txt", "first\n"));
        File.WriteAllText(Path.Combine(path, "notes.txt"), "first\nsecond\n");
        IsolatedGit.Run(path, "commit", "-am", "second commit");
        return path;
    }
}