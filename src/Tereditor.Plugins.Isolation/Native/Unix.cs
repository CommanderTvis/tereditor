using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Tereditor.Plugins.Isolation.Native;

/// <summary>
/// libc entry points of the channel and the runner process on macOS and Linux (64-bit only). Layouts and constants
/// come from the macOS SDK headers and glibc's (bits/socket.h, spawn.h): msghdr, cmsghdr and the spawn flags differ.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal static unsafe class Unix
{
    private const string Libc = "libc";
    internal static readonly bool Mac = OperatingSystem.IsMacOS();

    internal const int Eintr = 4, Echild = 10, Esrch = 3;
    internal const int Sigkill = 9;
    internal const int ScmRights = 1, ShutRdwr = 2;
    internal const int AfUnix = 1, SockStream = 1;
    internal const int PPid = 1, Wnohang = 1, Wexited = 4;

    internal static int SolSocket => Mac ? 0xffff : 1;
    internal static int MsgCtrunc => Mac ? 0x20 : 0x08;
    // MSG_CMSG_CLOEXEC on receive and MSG_NOSIGNAL on send exist only on Linux; macOS marks received descriptors itself.
    internal static int ReceiveFlags => Mac ? 0 : 0x40000000;
    internal static int SendFlags => Mac ? 0 : 0x4000;
    internal static int SockCloexec => Mac ? 0 : 0x80000;
    internal static int Wnowait => Mac ? 0x20 : 0x01000000;
    // POSIX_SPAWN_SETSIGDEF | POSIX_SPAWN_SETSIGMASK | POSIX_SPAWN_SETSID (| POSIX_SPAWN_CLOEXEC_DEFAULT on macOS).
    internal static short SpawnFlags => (short)(0x04 | 0x08 | (Mac ? 0x0400 | 0x4000 : 0x80));
    private static ulong Fioclex => Mac ? 0x20006601UL : 0x5451UL;

    // struct cmsghdr: socklen_t len, int level, int type on macOS (data aligned to 4); size_t len on Linux (aligned to 8).
    internal static int CmsgHeader => Mac ? 12 : 16;
    internal static int CmsgAlign(int length) => Mac ? (length + 3) & ~3 : (length + 7) & ~7;
    internal static int CmsgSpace(int length) => CmsgHeader + CmsgAlign(length);
    // struct msghdr: msg_iovlen is int and msg_controllen socklen_t on macOS, size_t on Linux.
    internal static int MsgHeaderSize => Mac ? 48 : 56;

    static Unix()
    {
        NativeLibrary.SetDllImportResolver(typeof(Unix).Assembly, (name, _, _) => name == Libc
            ? NativeLibrary.Load(Mac ? "/usr/lib/libSystem.B.dylib" : "libc.so.6")
            : 0);
    }

    internal static void WriteMsgHeader(byte* header, void* iov, int iovCount, void* control, int controlLength)
    {
        new Span<byte>(header, MsgHeaderSize).Clear();
        *(void**)(header + 16) = iov;
        if (Mac) *(int*)(header + 24) = iovCount; else *(ulong*)(header + 24) = (ulong)iovCount;
        *(void**)(header + 32) = control;
        if (Mac) *(uint*)(header + 40) = (uint)controlLength; else *(ulong*)(header + 40) = (ulong)controlLength;
    }

    internal static int MsgFlags(byte* header) => *(int*)(header + (Mac ? 44 : 48));
    internal static int MsgControlLength(byte* header) => Mac ? (int)*(uint*)(header + 40) : (int)*(ulong*)(header + 40);

    internal static void WriteCmsg(byte* cmsg, int level, int type, int dataLength)
    {
        var length = CmsgHeader + dataLength;
        if (Mac) { *(uint*)cmsg = (uint)length; *(int*)(cmsg + 4) = level; *(int*)(cmsg + 8) = type; }
        else { *(ulong*)cmsg = (ulong)length; *(int*)(cmsg + 8) = level; *(int*)(cmsg + 12) = type; }
    }

    internal static (int Length, int Level, int Type) ReadCmsg(byte* cmsg) => Mac
        ? ((int)*(uint*)cmsg, *(int*)(cmsg + 4), *(int*)(cmsg + 8))
        : ((int)*(ulong*)cmsg, *(int*)(cmsg + 8), *(int*)(cmsg + 12));

    /// <summary>
    /// Marks a descriptor close-on-exec: ioctl FIOCLEX takes no third argument, so the variadic call is safe, where
    /// fcntl F_SETFD would pass its flag where Apple's arm64 ABI does not read variadic arguments.
    /// </summary>
    internal static void CloseOnExec(int fd)
    {
        if (Ioctl(fd, Fioclex) != 0) throw new IOException("Could not mark a descriptor close-on-exec: " + LastError());
    }

    [DllImport(Libc, EntryPoint = "socketpair", SetLastError = true)] internal static extern int SocketPair(int domain, int type, int protocol, int* fds);
    [DllImport(Libc, EntryPoint = "sendmsg", SetLastError = true)] internal static extern nint SendMsg(int fd, byte* message, int flags);
    [DllImport(Libc, EntryPoint = "recvmsg", SetLastError = true)] internal static extern nint ReceiveMsg(int fd, byte* message, int flags);
    [DllImport(Libc, EntryPoint = "shutdown", SetLastError = true)] internal static extern int Shutdown(int fd, int how);
    [DllImport(Libc, EntryPoint = "close")] internal static extern int Close(int fd);
    [DllImport(Libc, EntryPoint = "ioctl", SetLastError = true)] private static extern int Ioctl(int fd, ulong request);
    [DllImport(Libc, EntryPoint = "pipe", SetLastError = true)] private static extern int Pipe(int* fds);
    [DllImport(Libc, EntryPoint = "pipe2", SetLastError = true)] private static extern int Pipe2(int* fds, int flags);
    [DllImport(Libc, EntryPoint = "waitid", SetLastError = true)] internal static extern int WaitId(int idType, uint id, byte* info, int options);
    [DllImport(Libc, EntryPoint = "waitpid", SetLastError = true)] internal static extern int WaitPid(int pid, out int status, int options);
    [DllImport(Libc, EntryPoint = "kill", SetLastError = true)] internal static extern int Kill(int pid, int signal);
    [DllImport(Libc, EntryPoint = "strerror")] private static extern nint StrError(int error);

    [DllImport(Libc, EntryPoint = "sigemptyset")] internal static extern int SigEmptySet(nint set);
    [DllImport(Libc, EntryPoint = "sigfillset")] internal static extern int SigFillSet(nint set);
    [DllImport(Libc, EntryPoint = "posix_spawnattr_init")] internal static extern int SpawnAttrInit(nint attributes);
    [DllImport(Libc, EntryPoint = "posix_spawnattr_destroy")] internal static extern int SpawnAttrDestroy(nint attributes);
    [DllImport(Libc, EntryPoint = "posix_spawnattr_setflags")] internal static extern int SpawnAttrSetFlags(nint attributes, short flags);
    [DllImport(Libc, EntryPoint = "posix_spawnattr_setsigmask")] internal static extern int SpawnAttrSetMask(nint attributes, nint set);
    [DllImport(Libc, EntryPoint = "posix_spawnattr_setsigdefault")] internal static extern int SpawnAttrSetDefault(nint attributes, nint set);
    [DllImport(Libc, EntryPoint = "posix_spawn_file_actions_init")] internal static extern int FileActionsInit(nint actions);
    [DllImport(Libc, EntryPoint = "posix_spawn_file_actions_destroy")] internal static extern int FileActionsDestroy(nint actions);
    [DllImport(Libc, EntryPoint = "posix_spawn_file_actions_addopen")]
    internal static extern int FileActionsOpen(nint actions, int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, int mode);
    [DllImport(Libc, EntryPoint = "posix_spawn_file_actions_adddup2")] internal static extern int FileActionsDup(nint actions, int fd, int target);
    [DllImport(Libc, EntryPoint = "posix_spawn_file_actions_addchdir_np")]
    internal static extern int FileActionsChdir(nint actions, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    // glibc 2.34 and later; the packages' glibc 2.35 baseline has it.
    [DllImport(Libc, EntryPoint = "posix_spawn_file_actions_addclosefrom_np")] private static extern int FileActionsCloseFrom(nint actions, int from);
    [DllImport(Libc, EntryPoint = "posix_spawn")]
    internal static extern int Spawn(out int pid, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, nint actions, nint attributes,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)] string?[] argv,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)] string?[] envp);

    /// <summary>Closes every descriptor from <paramref name="from"/> in the child, where glibc offers it; false otherwise.</summary>
    internal static bool TryCloseFrom(nint actions, int from)
    {
        if (Mac) return false;
        try { return FileActionsCloseFrom(actions, from) == 0; }
        catch (EntryPointNotFoundException) { return false; }
    }

    /// <summary>A pipe whose ends no other child inherits.</summary>
    internal static (int Read, int Write) OpenPipe()
    {
        var fds = stackalloc int[2];
        if ((Mac ? Pipe(fds) : Pipe2(fds, 0x80000)) != 0) throw new IOException("Could not open a pipe: " + LastError());
        if (Mac) { CloseOnExec(fds[0]); CloseOnExec(fds[1]); }
        return (fds[0], fds[1]);
    }

    /// <summary>
    /// A connected stream socket pair whose ends no other child inherits, but for one gap: macOS cannot create it close-on-exec,
    /// so a <c>Process.Start</c> on another thread before the ends are marked can inherit them.
    /// </summary>
    internal static (int First, int Second) OpenSocketPair()
    {
        var fds = stackalloc int[2];
        if (SocketPair(AfUnix, SockStream | SockCloexec, 0, fds) != 0) throw new IOException("Could not open a socket pair: " + LastError());
        if (Mac) { CloseOnExec(fds[0]); CloseOnExec(fds[1]); }
        return (fds[0], fds[1]);
    }

    [DllImport(Libc, EntryPoint = "realpath", SetLastError = true)] private static extern nint ResolvePath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, nint buffer);
    [DllImport(Libc, EntryPoint = "free")] private static extern void Free(nint memory);
    // Variadic in C. Linux passes these like any other arguments on x64 and arm64; macOS would not, and never calls it.
    [DllImport(Libc, EntryPoint = "syscall", SetLastError = true)] private static extern nint SystemCall(nint number, nint first, nint second, nint third, nint fourth = 0, nint fifth = 0);

    /// <summary>The path with every link followed, or null when it does not exist or cannot be reached.</summary>
    internal static string? RealPath(string path)
    {
        var found = ResolvePath(path, 0);
        if (found == 0) return null;
        try { return Marshal.PtrToStringUTF8(found); }
        finally { Free(found); }
    }

    private static readonly bool Arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
    private static nint SeccompCall => Arm ? 277 : 317;

    /// <summary>The kernel's Landlock version; below 1 when it has none.</summary>
    internal static int LandlockVersion() => (int)SystemCall(444, 0, 0, 1);

    /// <summary>Whether the kernel takes seccomp filters that answer a call with an error (SECCOMP_GET_ACTION_AVAIL of SECCOMP_RET_ERRNO).</summary>
    internal static bool HasSeccomp()
    {
        var action = 0x00050000u;
        return SystemCall(SeccompCall, 2, 0, (nint)(&action)) == 0;
    }

    [StructLayout(LayoutKind.Sequential)] private struct FilterStep(ushort code, uint value, byte yes, byte no) { internal ushort Code = code; internal byte Yes = yes, No = no; internal uint Value = value; }
    [StructLayout(LayoutKind.Sequential)] private struct FilterProgram { internal ushort Length; internal FilterStep* Steps; }

    /// <summary>Adds a filter to every thread of this process that refuses to start another process or program. Threads still start.</summary>
    internal static void DenyPrograms()
    {
        const ushort load = 0x20, equal = 0x15, any = 0x45, answer = 0x06;
        const uint refused = 0x00050000 | 13 /* EACCES */, missing = 0x00050000 | 38 /* ENOSYS */, allowed = 0x7fff0000;
        var steps = new List<FilterStep>
        {
            new(load, 4, 0, 0), // The architecture, which gives the numbers below their meaning.
            new(equal, Arm ? 0xC00000B7 : 0xC000003E, 1, 0),
            new(answer, 0x80000000, 0, 0),
            new(load, 0, 0, 0), // The call's number.
        };
        foreach (var number in Arm ? new uint[] { 221, 281 } : [59, 322, 57, 58]) // execve, execveat; fork and vfork on x64
        {
            steps.Add(new(equal, number, 0, 1));
            steps.Add(new(answer, refused, 0, 0));
        }
        steps.Add(new(equal, 435, 0, 1)); // clone3 hides its flags from a filter; without it, libraries use clone.
        steps.Add(new(answer, missing, 0, 0));
        steps.Add(new(equal, Arm ? 220u : 56, 0, 3)); // clone
        steps.Add(new(load, 16, 0, 0));
        steps.Add(new(any, 0x00010000 /* CLONE_THREAD */, 1, 0));
        steps.Add(new(answer, refused, 0, 0));
        steps.Add(new(answer, allowed, 0, 0));
        fixed (FilterStep* first = steps.ToArray())
        {
            // prctl(PR_SET_NO_NEW_PRIVS), which a filter needs and the sandbox set already.
            if (SystemCall(Arm ? 167 : 157, 38, 1, 0) != 0) throw new IOException("The sandbox could not deny starting programs: " + LastError());
            var program = new FilterProgram { Length = (ushort)steps.Count, Steps = first };
            // SECCOMP_SET_MODE_FILTER with SECCOMP_FILTER_FLAG_TSYNC: .NET has several threads by now, and all of them get it or none.
            var result = SystemCall(SeccompCall, 1, 1, (nint)(&program));
            if (result != 0) throw new IOException("The sandbox could not deny starting programs: " + (result < 0 ? LastError() : "a thread did not take the filter"));
        }
    }

    internal static string Error(int error) => Marshal.PtrToStringUTF8(StrError(error)) ?? "error " + error;
    internal static string LastError() => Error(Marshal.GetLastPInvokeError());
}