using System.Security.Cryptography;
using System.Text;

namespace Tereditor.Plugins.A2ui.Host;

/// <summary>
/// The text of each surface a user selected in, kept as a real file in a private directory under the host's state directory, so
/// the selection can be reported to agents as a selection in a file they can read. One stable name per workspace, tab and
/// surface; written atomically and only when the text changed; removed with the surface or its tab. Files a crashed run left
/// behind are swept when they are a week old.
/// </summary>
internal sealed class A2uiTranscriptFiles(string directory)
{
    private readonly Lock gate = new();
    private readonly Dictionary<(string Workspace, string Tab, string Surface), (string Path, string Digest)> written = [];

    /// <summary>The state directory's folder for these files, by the host's rule: <c>TEREDITOR_STATE_DIR</c>, else <c>~/.tereditor</c>.</summary>
    internal static string DefaultDirectory() => Path.Combine(
        Environment.GetEnvironmentVariable("TEREDITOR_STATE_DIR") is { Length: > 0 } configured ? configured
            : Path.Combine(Environment.GetEnvironmentVariable("HOME") is { Length: > 0 } home ? home : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tereditor"),
        "a2ui");

    private string PathOf(string workspaceId, string tabKey, string surfaceId) =>
        Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(workspaceId + "\0" + tabKey + "\0" + surfaceId)))[..24].ToLowerInvariant() + ".txt");

    /// <summary>Makes the file hold exactly the text and returns its absolute path; null when it cannot be written.</summary>
    internal string? Write(string workspaceId, string tabKey, string surfaceId, string text)
    {
        lock (gate)
        {
            try
            {
                var path = PathOf(workspaceId, tabKey, surfaceId);
                var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
                if (written.TryGetValue((workspaceId, tabKey, surfaceId), out var last) && last.Digest == digest && File.Exists(path)) return path;
                if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
                else
                {
                    var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                    Directory.CreateDirectory(directory, mode);
                    File.SetUnixFileMode(directory, mode);
                }
                var temporary = path + ".tmp";
                File.Delete(temporary);
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (var stream = new FileStream(temporary, options)) stream.Write(new UTF8Encoding(false).GetBytes(text));
                File.Move(temporary, path, true);
                written[(workspaceId, tabKey, surfaceId)] = (path, digest);
                return path;
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                written.Remove((workspaceId, tabKey, surfaceId));
                return null;
            }
        }
    }

    /// <summary>Removes the file of a surface, or of every surface of a tab when <paramref name="surfaceId"/> is null.</summary>
    internal void Delete(string workspaceId, string tabKey, string? surfaceId = null)
    {
        lock (gate)
            foreach (var key in written.Keys.Where(key => key.Workspace == workspaceId && key.Tab == tabKey && (surfaceId is null || key.Surface == surfaceId)).ToArray())
            {
                TryDelete(written[key].Path);
                written.Remove(key);
            }
    }

    /// <summary>Removes files a run that ended without cleaning up left, once they are a week old.</summary>
    internal void Sweep()
    {
        lock (gate)
        {
            try
            {
                if (!Directory.Exists(directory)) return;
                foreach (var file in Directory.EnumerateFiles(directory, "*.txt"))
                    if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-7)) TryDelete(file);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
    }
}
