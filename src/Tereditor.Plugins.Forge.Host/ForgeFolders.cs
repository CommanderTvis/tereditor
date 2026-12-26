using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Forge.Host;

/// <summary>The folders a workspace's repositories live in: its own and its submodules'.</summary>
public static class ForgeFolders
{
    /// <summary>
    /// Splits an answer of <see cref="ForgeMethods.Remotes"/> by folder, so what a forge remembers per folder and remote is renewed for each repository
    /// apart. A repository whose remotes the forge no longer serves is there with an empty list.
    /// </summary>
    /// <param name="directory">The workspace's folder.</param>
    /// <param name="routed">Every remote the host listed, of the workspace and its submodules.</param>
    /// <param name="served">The ones this forge serves.</param>
    public static IEnumerable<(string Folder, IReadOnlyList<ForgeRemote> Remotes)> Listed(string directory, IReadOnlyList<RepoHostRemote> routed, IReadOnlyList<ForgeRemote> served) =>
        routed.Where(remote => remote.Submodule.Length > 0).Select(remote => (remote.Submodule, Folder: remote.Directory)).Distinct().Prepend(("", directory))
            .Select(at => (at.Item2, (IReadOnlyList<ForgeRemote>)[.. served.Where(remote => remote.Submodule == at.Item1)]));
}
