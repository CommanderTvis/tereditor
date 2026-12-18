using System.Globalization;

namespace Tereditor.Host.Core.Plugins.Isolation;

/// <summary>What an external plugin's folder holds, as a stamp that changes when a file in it is added, removed or rewritten.</summary>
internal static class PluginFiles
{
    // A plugin folder is a build output, not a project: a few hundred files at most. Past this the stamp stops looking.
    private const int MostFiles = 4096;

    public static string Stamp(string directory)
    {
        try
        {
            long count = 0, bytes = 0, latest = 0;
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                if (++count > MostFiles) break;
                bytes += file.Length;
                latest = Math.Max(latest, file.LastWriteTimeUtc.Ticks);
            }
            return string.Create(CultureInfo.InvariantCulture, $"{count}:{bytes}:{latest}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return "unreadable"; }
    }
}