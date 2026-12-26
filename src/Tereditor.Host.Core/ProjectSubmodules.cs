using Tereditor.Host.Abstractions;

namespace Tereditor.Host.Core;

public sealed partial class ProjectServices
{
    public async ValueTask<IReadOnlyList<Submodule>> ListSubmodulesAsync(CancellationToken cancellationToken = default)
    {
        var read = await Submodules.ReadAsync(root, cancellationToken);
        return await Task.WhenAll(read.Select(async reading => reading.Submodule.CheckedOutCommit.Length == 0 && reading.Submodule.Branch.Length == 0
            ? reading.Submodule : reading.Submodule with { Remotes = await RemotesOfAsync(reading.Root, cancellationToken) }));
    }

    private static async Task<IReadOnlyList<SubmoduleRemote>> RemotesOfAsync(string folder, CancellationToken cancellationToken)
    {
        if (await GitRepository.TryRunAsync(folder, cancellationToken, "config", "-z", "--get-regexp", @"^remote\..*\.url$") is not { } listing) return [];
        return [.. listing.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(row => row.Split('\n', 2)).Where(row => row.Length == 2)
            .Select(row => new SubmoduleRemote(GitRepository.DisplayText(row[0]["remote.".Length..^".url".Length]), Submodules.ShownUrl(row[1]))).DistinctBy(remote => remote.Name)];
    }

    public async ValueTask ApplySubmoduleActionAsync(SubmoduleAction action, CancellationToken cancellationToken = default)
    {
        var currentRoot = Existing(root);
        switch (action.Kind)
        {
            case "check-out":
                foreach (var path in action.Paths)
                {
                    Resolve(currentRoot, path);
                    if ((await Submodules.OwnerAsync(currentRoot, path, cancellationToken)).Pointer is null) throw new ArgumentException($"{path} is not a submodule.");
                }
                if (!SubmoduleCheckouts.StartNetwork(currentRoot, action.Paths) && SubmoduleCheckouts.Status(currentRoot) is not { Running: true })
                    throw new InvalidOperationException("This project has no submodules.");
                break;
            case "cancel":
                await SubmoduleCheckouts.StopAsync(currentRoot);
                break;
            default: throw new ArgumentException("Unknown submodule action.");
        }
    }
}