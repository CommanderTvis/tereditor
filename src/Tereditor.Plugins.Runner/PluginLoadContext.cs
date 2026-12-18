using System.Reflection;
using System.Runtime.Loader;

using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Runner;

/// <summary>
/// The one external plugin this runner serves. Shared assemblies (the framework and everything the runner itself ships:
/// the API, the kit, the chat contract, Avalonia) come from the default context, so the plugin's module is the runner's
/// type; anything else loads from the plugin's directory and nowhere else.
/// </summary>
internal sealed class PluginLoadContext(string directory) : AssemblyLoadContext("plugin:" + Path.GetFileName(directory))
{
    private static readonly HashSet<string> Shared = new(
        ((AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string) ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(Path.GetFileNameWithoutExtension).OfType<string>(), StringComparer.OrdinalIgnoreCase);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Assembly> loaded = new(StringComparer.Ordinal);

    protected override Assembly? Load(AssemblyName name)
    {
        if (name.Name is not { } simple || Shared.Contains(simple)) return null;
        var candidate = Path.Combine(directory, simple + ".dll");
        return File.Exists(candidate) ? LoadFromAssemblyPath(candidate) : null;
    }

    /// <summary>
    /// Loads a half's entry assembly (relative to the plugin directory and inside it) into this context and makes its
    /// single public concrete <typeparamref name="TModule"/>; anything else throws with a reason the roster shows. Both
    /// halves load into the one context, so the types they share (the plugin's own contract) are the same types.
    /// </summary>
    public TModule Load<TModule>(string entry, string half) where TModule : class
    {
        var root = Path.GetFullPath(directory);
        var path = Path.GetFullPath(Path.Combine(root, entry));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException($"The {half} assembly {entry} is outside the plugin directory.");
        if (!File.Exists(path)) throw new FileNotFoundException($"The {half} assembly {entry} does not exist.");
        // A plugin may put both halves in one assembly; it loads once.
        var assembly = loaded.GetOrAdd(path, LoadFromAssemblyPath);
        Type[] types;
        try { types = assembly.GetExportedTypes(); }
        catch (Exception error) when (error is ReflectionTypeLoadException or FileNotFoundException or FileLoadException or TypeLoadException)
        {
            throw new InvalidOperationException($"{entry} could not be inspected: {error.Message}");
        }
        var modules = types.Where(type => type is { IsClass: true, IsAbstract: false } && typeof(TModule).IsAssignableFrom(type)).ToArray();
        if (modules.Length != 1) throw new InvalidOperationException($"{entry} must expose exactly one public concrete {typeof(TModule).Name}, found {modules.Length}.");
        if (modules[0].GetConstructor(Type.EmptyTypes) is null) throw new InvalidOperationException($"{modules[0].FullName} has no public parameterless constructor.");
        try { return (TModule)Activator.CreateInstance(modules[0])!; }
        catch (TargetInvocationException error) when (error.InnerException is { } inner)
        {
            throw new InvalidOperationException($"{modules[0].FullName} threw when it was made: {inner.Message}");
        }
    }

    /// <summary>
    /// Copies the plugin's folder, without its assets, into <paramref name="temporary"/> and answers the copy, which the
    /// plugin's code then loads from: the folder is often a build output, and loading from it in place would lock its
    /// files (Windows) or map files a rebuild then overwrites (Unix). The host empties the temporary directory before each
    /// start, so a restart loads the files as they are then.
    /// </summary>
    public static string ShadowCopy(string directory, string? assets, string temporary)
    {
        var source = Path.GetFullPath(directory);
        var skip = assets is { Length: > 0 } ? Path.GetFullPath(Path.Combine(source, assets)) + Path.DirectorySeparatorChar : null;
        var copy = Path.Combine(temporary, "code");
        foreach (var file in Directory.EnumerateFiles(source, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            if (skip is not null && file.StartsWith(skip, StringComparison.Ordinal)) continue;
            var target = Path.Combine(copy, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
        Directory.CreateDirectory(copy);
        return copy;
    }

    /// <summary>Loads the UI half (<see cref="Load{TModule}"/>) into a context of its own.</summary>
    public static PluginUIModule LoadUI(string directory, string entry) => new PluginLoadContext(Path.GetFullPath(directory)).Load<PluginUIModule>(entry, "UI");
}