using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.EnvJvm.Host;

/// <summary>
/// Points <c>JAVA_HOME</c> and PATH at the JDK a workspace chooses, so Gradle, Maven and agents in a worktree's terminals
/// build with the JDK the project pins and not whichever one the host happens to have. Language servers do not get this environment. A <c>.sdkmanrc</c>
/// (<c>java=21.0.2-tem</c>) names an sdkman candidate; a <c>.java-version</c> names a jenv version, or failing that an
/// sdkman candidate by version prefix. A choice an earlier step made (direnv, mise) is kept. Nothing is installed.
/// </summary>
public sealed class EnvJvmHost : PluginHostModule
{
    public override PluginContract Contract => EnvJvmContract.Contract;

    public override ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context)
    {
        context.WorkspaceEnvironmentStep(EnvJvmContract.StepId, Apply);
        return ValueTask.FromResult<PluginDisposer?>(null);
    }

    internal static ValueTask Apply(IWorkspaceEnvironmentEdit edit, CancellationToken cancellationToken)
    {
        if (edit.Edited("JAVA_HOME")) return ValueTask.CompletedTask;
        var home = edit.Get("HOME") ?? edit.Get("USERPROFILE") ?? "";
        var sdkman = Sdkman(edit, home);
        string? chosen = null;
        if (Value(Path.Combine(edit.Directory, ".sdkmanrc"), "java") is { } candidate)
        {
            chosen = Valid(Path.Combine(sdkman, candidate));
            if (chosen is null) edit.Log.Warn($".sdkmanrc asks for java {candidate}, which sdkman has not installed. Run `sdk env install` in {edit.Directory}.");
        }
        else if (FirstToken(Path.Combine(edit.Directory, ".java-version")) is { } version)
        {
            chosen = Valid(Resolve(Path.Combine(edit.Get("JENV_ROOT") ?? Path.Combine(home, ".jenv"), "versions", version))) ?? Newest(sdkman, version);
            if (chosen is null) edit.Log.Warn($".java-version asks for java {version}, which neither jenv nor sdkman has installed.");
        }
        if (chosen is null) return ValueTask.CompletedTask;
        edit.Set("JAVA_HOME", chosen);
        edit.PrependPath(Path.Combine(chosen, "bin"));
        edit.Report("JDK " + Path.GetFileName(chosen.TrimEnd(Path.DirectorySeparatorChar, '/')), chosen);
        return ValueTask.CompletedTask;
    }

    /// <summary>Homebrew prefixes, whose <c>opt/sdkman-cli/libexec</c> is where Homebrew's sdkman keeps its candidates.</summary>
    internal static string[] BrewPrefixes { get; set; } = ["/opt/homebrew", "/usr/local", "/home/linuxbrew/.linuxbrew"];

    // $SDKMAN_DIR, then ~/.sdkman, then Homebrew's sdkman; an app started from the dock has no SDKMAN_DIR.
    private static string Sdkman(IWorkspaceEnvironmentEdit edit, string home)
    {
        var roots = new List<string>();
        if (edit.Get("SDKMAN_DIR") is { Length: > 0 } configured) roots.Add(configured);
        if (home.Length > 0) roots.Add(Path.Combine(home, ".sdkman"));
        roots.AddRange(BrewPrefixes.Select(prefix => Path.Combine(prefix, "opt", "sdkman-cli", "libexec")));
        var candidates = roots.Select(root => Path.Combine(root, "candidates", "java")).ToArray();
        return candidates.FirstOrDefault(Directory.Exists) ?? candidates[0];
    }

    // jenv's version entries are links to the JDK's home.
    private static string Resolve(string path)
    {
        try { return Directory.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path; }
        catch (IOException) { return path; }
    }

    private static string? Valid(string home) =>
        File.Exists(Path.Combine(home, "bin", OperatingSystem.IsWindows() ? "java.exe" : "java")) ? home : null;

    // "21" selects the highest installed 21.x.y-vendor candidate.
    private static string? Newest(string sdkman, string version) =>
        !Directory.Exists(sdkman) ? null : Directory.EnumerateDirectories(sdkman)
            .Where(directory => Path.GetFileName(directory) is var name && (name == version || name.StartsWith(version + ".", StringComparison.Ordinal) || name.StartsWith(version + "-", StringComparison.Ordinal)))
            .OrderByDescending(Path.GetFileName, CandidateOrder.Instance).Select(Valid).FirstOrDefault(home => home is not null);

    /// <summary>
    /// sdkman candidate names in version order: <c>21.0.10-tem</c> after <c>21.0.5-tem</c>. Runs of digits compare as numbers and anything else
    /// ordinally, so ids that are not plain versions (<c>22.3.r19-grl</c>, <c>21.0.2.fx-zulu</c>) still sort; equal versions fall back to the whole name.
    /// </summary>
    internal sealed class CandidateOrder : IComparer<string?>
    {
        public static readonly CandidateOrder Instance = new();

        public int Compare(string? x, string? y)
        {
            if (x is null || y is null) return x is null ? y is null ? 0 : -1 : 1;
            var (i, j) = (0, 0);
            while (i < x.Length && j < y.Length)
            {
                if (char.IsAsciiDigit(x[i]) && char.IsAsciiDigit(y[j]))
                {
                    var (startX, startY) = (i, j);
                    while (i < x.Length && char.IsAsciiDigit(x[i])) i++;
                    while (j < y.Length && char.IsAsciiDigit(y[j])) j++;
                    var a = x.AsSpan(startX, i - startX).TrimStart('0');
                    var b = y.AsSpan(startY, j - startY).TrimStart('0');
                    var order = a.Length != b.Length ? a.Length.CompareTo(b.Length) : a.SequenceCompareTo(b);
                    if (order != 0) return order;
                    continue;
                }
                if (x[i] != y[j]) return x[i].CompareTo(y[j]);
                i++; j++;
            }
            var rest = (x.Length - i).CompareTo(y.Length - j);
            return rest != 0 ? rest : string.CompareOrdinal(x, y);
        }
    }

    private static string? Value(string file, string key)
    {
        if (!File.Exists(file)) return null;
        foreach (var line in File.ReadLines(file))
        {
            var text = line.Split('#')[0].Trim();
            var at = text.IndexOf('=');
            if (at > 0 && text[..at].Trim() == key && text[(at + 1)..].Trim() is { Length: > 0 } value) return value;
        }
        return null;
    }

    private static string? FirstToken(string file) =>
        File.Exists(file) ? File.ReadLines(file).Select(line => line.Split('#')[0].Trim()).FirstOrDefault(line => line.Length > 0) : null;
}