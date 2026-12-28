using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Tereditor.Plugins.Isolation;

/// <summary>
/// The Windows sandbox of one runner: an AppContainer, whose token opens only what names it. Windows lets every AppContainer read its
/// own folders and those of installed programs. For any other folder, an entry is added to the folder's access list, for a capability
/// made from the folder's path and the kind of access, and the runner's token holds the capabilities of the folders it was allowed.
/// So the entry a folder keeps afterwards helps no process that tereditor does not start with it, and a permission the user takes
/// back is gone at the next start. An AppContainer cannot connect to this computer's own ports, whatever its capabilities.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class AppContainer : IDisposable
{
    private const string AllPackages = "S-1-15-2-1";
    // internetClient, internetClientServer and privateNetworkClientServer.
    private static readonly string[] NetworkCapabilities = ["S-1-15-3-1", "S-1-15-3-2", "S-1-15-3-3"];
    private const uint Enabled = 4;
    private const int AlreadyExists = unchecked((int)0x800700B7);

    private readonly List<nint> memory = [];
    private nint package;

    /// <summary>The SECURITY_CAPABILITIES a process is created with.</summary>
    internal nint Capabilities { get; private set; }
    internal static int CapabilitiesSize => sizeof(SecurityCapabilities);

    [StructLayout(LayoutKind.Sequential)] private struct SecurityCapabilities { internal nint Package, Capabilities; internal uint Count, Reserved; }
    [StructLayout(LayoutKind.Sequential)] private struct SidAndAttributes { internal nint Sid; internal uint Attributes; }

    /// <summary>Makes the container and lets it into its folders. The first time it opens a folder to a plugin, Windows walks everything in it.</summary>
    internal static AppContainer Open(PluginSandbox sandbox)
    {
        var container = new AppContainer();
        try
        {
            var name = "tereditor.plugin." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sandbox.Identity)))[..32].ToLowerInvariant();
            var result = CreateAppContainerProfile(name, "tereditor plugin", "Confines one of tereditor's external plugins.", 0, 0, out container.package);
            if (result == AlreadyExists) result = DeriveAppContainerSidFromAppContainerName(name, out container.package);
            if (result != 0) throw new IOException("Windows could not make the plugin's sandbox (AppContainer): " + new Win32Exception(result).Message);
            var capabilities = new List<string>();
            foreach (var folder in sandbox.Read)
                if (Allow(folder, write: false) is { } capability) capabilities.Add(capability);
            foreach (var folder in sandbox.Write)
                if (Allow(folder, write: true) is { } capability) capabilities.Add(capability);
            if (sandbox.Network) capabilities.AddRange(NetworkCapabilities);
            var list = (SidAndAttributes*)container.Allocate(sizeof(SidAndAttributes) * Math.Max(1, capabilities.Count));
            for (var index = 0; index < capabilities.Count; index++)
            {
                var sid = new SecurityIdentifier(capabilities[index]);
                var bytes = new byte[sid.BinaryLength];
                sid.GetBinaryForm(bytes, 0);
                var copy = container.Allocate(bytes.Length);
                Marshal.Copy(bytes, 0, copy, bytes.Length);
                list[index] = new() { Sid = copy, Attributes = Enabled };
            }
            var all = (SecurityCapabilities*)container.Allocate(sizeof(SecurityCapabilities));
            *all = new() { Package = container.package, Capabilities = (nint)list, Count = (uint)capabilities.Count };
            container.Capabilities = (nint)all;
            return container;
        }
        catch
        {
            container.Dispose();
            throw;
        }
    }

    /// <summary>The capability that opens a folder for reading (and running what is in it), or for writing too.</summary>
    internal static string Capability(string folder, bool write)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes((write ? "tereditor write " : "tereditor read ") + folder.TrimEnd('\\').ToUpperInvariant()));
        var parts = Enumerable.Range(0, 8).Select(index => BinaryPrimitives.ReadUInt32LittleEndian(hash.AsSpan(index * 4)));
        // Windows keeps S-1-15-3-1024 and eight numbers for capabilities that a name's hash makes.
        return "S-1-15-3-1024-" + string.Join('-', parts);
    }

    // Answers the capability the folder needs, or null when every AppContainer reads it already (Program Files, Windows).
    private static string? Allow(string folder, bool write)
    {
        var sid = Capability(folder, write);
        var rights = write ? FileSystemRights.Modify : FileSystemRights.ReadAndExecute;
        const InheritanceFlags everything = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        try
        {
            var directory = new DirectoryInfo(folder);
            var security = directory.GetAccessControl(AccessControlSections.Access);
            var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
                .Where(rule => rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & rights) == rights && (rule.InheritanceFlags & everything) == everything).ToArray();
            if (!write && rules.Any(rule => rule.IdentityReference.Value == AllPackages)) return null;
            if (rules.Any(rule => rule.IdentityReference.Value == sid)) return sid;
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid), rights, everything, PropagationFlags.None, AccessControlType.Allow));
            directory.SetAccessControl(security);
            return sid;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or InvalidOperationException or PrivilegeNotHeldException)
        {
            throw new IOException($"Windows did not let tereditor open {folder} to the plugin's sandbox: {error.Message}", error);
        }
    }

    private nint Allocate(int bytes)
    {
        var block = Marshal.AllocHGlobal(bytes);
        memory.Add(block);
        return block;
    }

    public void Dispose()
    {
        foreach (var block in memory) Marshal.FreeHGlobal(block);
        memory.Clear();
        if (package != 0) FreeSid(package);
        package = 0;
    }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int CreateAppContainerProfile(string name, string display, string description, nint capabilities, uint count, out nint sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)] private static extern int DeriveAppContainerSidFromAppContainerName(string name, out nint sid);
    [DllImport("advapi32.dll")] private static extern nint FreeSid(nint sid);
}