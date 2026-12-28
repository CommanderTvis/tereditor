namespace Tereditor.Plugins.Isolation;

/// <summary>What a Windows folder's access list gives, apart from the calls that read it, so that every system can check it.</summary>
internal static class FolderAccess
{
    /// <summary>One entry that allows something: its access mask, and whether it holds for the folder itself, the folders in it and the files in it.</summary>
    internal readonly record struct Entry(uint Mask, bool Here, bool Folders, bool Files);

    private const uint Read = 0x120089, Write = 0x120116, Execute = 0x1200A0, All = 0x1F01FF;

    /// <summary>
    /// Whether the entries of one identity together give <paramref name="rights"/> to the folder and to all that inherits from it. Windows
    /// writes the usual pair for its own folders: one entry for the folder alone, and one only to be inherited, in generic rights.
    /// </summary>
    internal static bool Opens(IEnumerable<Entry> entries, uint rights)
    {
        uint here = 0, folders = 0, files = 0;
        foreach (var entry in entries)
        {
            var mask = Specific(entry.Mask);
            if (entry.Here) here |= mask;
            if (entry.Folders) folders |= mask;
            if (entry.Files) files |= mask;
        }
        return (here & folders & files & rights) == rights;
    }

    // Windows maps generic rights to a file's own when it checks an access, and leaves them as they are in an entry to be inherited.
    private static uint Specific(uint mask) =>
        mask | ((mask & 0x80000000) != 0 ? Read : 0) | ((mask & 0x40000000) != 0 ? Write : 0) | ((mask & 0x20000000) != 0 ? Execute : 0) | ((mask & 0x10000000) != 0 ? All : 0);

    /// <summary>Whether <paramref name="folder"/> is one of <paramref name="roots"/> or inside one.</summary>
    internal static bool Within(string folder, IEnumerable<string> roots) =>
        roots.Any(root => root.Length > 0 && (folder.TrimEnd('\\') + "\\").StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
}