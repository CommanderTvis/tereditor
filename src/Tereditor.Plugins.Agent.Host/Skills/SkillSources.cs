using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Agent.Host.Skills;

/// <summary>Where an installed skill came from.</summary>
/// <param name="Path">The skill's folder.</param>
/// <param name="Source">The repository or folder, as the user reads it.</param>
/// <param name="Url">The address it was downloaded from; empty for a local folder.</param>
/// <param name="Ref">The branch or tag the user named; empty for the default branch.</param>
/// <param name="Folder">The skill's folder in the repository.</param>
/// <param name="Commit">The commit; empty for a local folder.</param>
/// <param name="Hash">The SHA-256 of the <c>SKILL.md</c> that was written.</param>
/// <param name="Added">When it was written.</param>
internal sealed record SkillOrigin(string Path, string Source, string Url, string Ref, string Folder, string Commit, string Hash, DateTimeOffset Added);

internal sealed record SkillOrigins(IReadOnlyList<SkillOrigin> Skills);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(SkillOrigins))]
internal sealed partial class SkillOriginsJson : JsonSerializerContext;

/// <summary>
/// Remembers where each added skill came from, in <c>skill-sources.json</c> in tereditor's state directory and not in the skill, whose files stay as the
/// repository has them. All agent plugins share the file, so it is read again before each write, under one lock, and replaced whole.
/// </summary>
internal static class SkillSources
{
    private const int Most = 2000;
    private static readonly Lock Gate = new();

    private static string FilePath => Path.Combine(GeneratedInstructions.StateDirectory(), "skill-sources.json");

    private static IReadOnlyList<SkillOrigin> Read()
    {
        try { return JsonSerializer.Deserialize(File.ReadAllText(FilePath), SkillOriginsJson.Default.SkillOrigins)?.Skills ?? []; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    public static void Remember(IReadOnlyList<SkillOrigin> added) => Change(all => [.. all.Where(origin => !added.Any(other => Same(other.Path, origin.Path))), .. added]);

    /// <summary>Forgets a skill that was deleted, so another one at its place is not taken for it.</summary>
    public static void Forget(string folder)
    {
        if (Read().Any(origin => Same(origin.Path, folder))) Change(all => [.. all.Where(origin => !Same(origin.Path, folder))]);
    }

    private static void Change(Func<IReadOnlyList<SkillOrigin>, IReadOnlyList<SkillOrigin>> change)
    {
        lock (Gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temporary = FilePath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(new SkillOrigins([.. change(Read()).TakeLast(Most)]), SkillOriginsJson.Default.SkillOrigins));
            File.Move(temporary, FilePath, overwrite: true);
        }
    }

    /// <summary>
    /// Where the skills in these folders came from, in words for their cards; a folder tereditor did not add is missing. A skill that was moved, or that
    /// a worktree brought along, is known by its name and an unchanged <c>SKILL.md</c>. It reads the disk.
    /// </summary>
    public static IReadOnlyDictionary<string, string> From(IEnumerable<string> folders)
    {
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        var all = Read();
        if (all.Count == 0) return texts;
        foreach (var folder in folders)
        {
            var name = Path.GetFileName(folder);
            var named = all.Where(origin => Path.GetFileName(origin.Path) == name).ToArray();
            if (named.Length == 0 || HashOf(Path.Combine(folder, "SKILL.md")) is not { } hash) continue;
            if ((named.LastOrDefault(origin => Same(origin.Path, folder)) ?? named.LastOrDefault(origin => origin.Hash == hash)) is { } found) texts[folder] = Text(found, found.Hash != hash);
        }
        return texts;
    }

    public static string Text(SkillOrigin origin, bool changed) =>
        $"From {origin.Source}" + (origin.Commit.Length >= 7 ? $", commit {origin.Commit[..7]}" : "") + (changed ? ", changed since" : "");

    private static string? HashOf(string file)
    {
        try { return new FileInfo(file) is { Exists: true, Length: <= 1 << 20 } ? Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file))) : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool Same(string one, string other) => Path.TrimEndingDirectorySeparator(one) == Path.TrimEndingDirectorySeparator(other);
}