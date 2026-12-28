/* tereditor-confine: starts the plugin runner inside the Linux sandbox (Landlock and seccomp).

     tereditor-confine [--network] [--programs] [--watch] [--read PATH] [--write PATH] ... -- PROGRAM [ARGUMENT ...]

   It confines itself, gives up every capability and then executes PROGRAM in the same process, so everything PROGRAM loads or starts is confined too and
   nothing can lift it. Landlock lists what may be opened: the system's own files below, PATH for reading (--read) or for
   reading and writing (--write), and with --programs for executing too. seccomp closes what Landlock does not cover: sockets, signals on older
   kernels, other processes' memory, namespaces, mounts, the key ring and changes to a path's mode or owner.
   If any step fails it prints "tereditor-confine: <why>" and exits with 125, before PROGRAM runs. There is no other way through.

   Namespaces (bubblewrap) are not used: Ubuntu 24.04 restricts unprivileged user namespaces.

   What this cannot stop, by kernel design: learning that a path exists and its size and times (stat); with --network, connecting to
   any address, this computer's own included; with --programs, seeing the command lines of the user's other processes in /proc. */
#define _GNU_SOURCE
#include <elf.h>
#include <errno.h>
#include <fcntl.h>
#include <stdarg.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/prctl.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <unistd.h>

#include <linux/audit.h>
#include <linux/capability.h>
#include <linux/filter.h>
#include <linux/seccomp.h>

#if defined(__x86_64__)
#define ARCHITECTURE AUDIT_ARCH_X86_64
#elif defined(__aarch64__)
#define ARCHITECTURE AUDIT_ARCH_AARCH64
#else
#error "tereditor-confine knows x86_64 and aarch64 only"
#endif

/* Numbers shared by both architectures that older headers lack. */
#ifndef __NR_io_uring_setup
#define __NR_io_uring_setup 425
#define __NR_io_uring_enter 426
#define __NR_io_uring_register 427
#endif
#define NR_OPEN_TREE 428
#define NR_MOVE_MOUNT 429
#define NR_FSOPEN 430
#define NR_FSCONFIG 431
#define NR_FSMOUNT 432
#define NR_FSPICK 433
#define NR_CLONE3 435
#define NR_OPENAT2 437
#define NR_PIDFD_GETFD 438
#define NR_MOUNT_SETATTR 442
#define NR_LANDLOCK_CREATE_RULESET 444
#define NR_LANDLOCK_ADD_RULE 445
#define NR_LANDLOCK_RESTRICT_SELF 446
#define NR_FCHMODAT2 452
#define NR_SETXATTRAT 463
#define NR_REMOVEXATTRAT 466
#define NR_OPEN_TREE_ATTR 467
#define NR_FILE_SETATTR 469

/* linux/landlock.h, spelled out so that an old header does not decide what a new kernel enforces. */
struct ruleset_attributes { uint64_t fs, net, scoped; };
struct path_rule { uint64_t access; int32_t parent; } __attribute__((packed));
#define RULESET_VERSION 1u
#define RULE_PATH 1

#define FS_EXECUTE (1ull << 0)
#define FS_WRITE_FILE (1ull << 1)
#define FS_READ_FILE (1ull << 2)
#define FS_READ_DIR (1ull << 3)
#define FS_REMOVE_DIR (1ull << 4)
#define FS_REMOVE_FILE (1ull << 5)
#define FS_MAKE_CHAR (1ull << 6)
#define FS_MAKE_DIR (1ull << 7)
#define FS_MAKE_REG (1ull << 8)
#define FS_MAKE_SOCK (1ull << 9)
#define FS_MAKE_FIFO (1ull << 10)
#define FS_MAKE_BLOCK (1ull << 11)
#define FS_MAKE_SYM (1ull << 12)
#define FS_REFER (1ull << 13)     /* ABI 2 */
#define FS_TRUNCATE (1ull << 14)  /* ABI 3 */
#define FS_IOCTL_DEV (1ull << 15) /* ABI 5 */
#define FS_OF_FILES (FS_EXECUTE | FS_WRITE_FILE | FS_READ_FILE | FS_TRUNCATE | FS_IOCTL_DEV)

#define NET_TCP ((1ull << 0) | (1ull << 1)) /* bind and connect, ABI 4 */
#define SCOPES ((1ull << 0) | (1ull << 1))  /* abstract Unix sockets and signals, ABI 6 */

#define READ (FS_READ_FILE | FS_READ_DIR)
#define WRITE (READ | FS_WRITE_FILE | FS_TRUNCATE | FS_REMOVE_DIR | FS_REMOVE_FILE | FS_MAKE_DIR | FS_MAKE_REG | FS_MAKE_FIFO | FS_MAKE_SYM | FS_REFER)

/* What .NET, Skia and fontconfig need from the system. None of it is the user's: libraries, fonts, time zones, certificates. */
static const char *const system_files[] = {
    "/usr", "/lib", "/lib64", "/lib32", "/nix/store", "/run/current-system/sw",
    "/etc/ld.so.cache", "/etc/ld.so.conf", "/etc/ld.so.conf.d", "/etc/ld.so.preload",
    "/etc/localtime", "/etc/timezone", "/etc/locale.alias", "/etc/locale.conf", "/etc/os-release", "/etc/debian_version",
    "/etc/fonts", "/etc/alternatives", "/etc/nsswitch.conf", "/etc/passwd", "/etc/group", "/etc/mime.types",
    "/etc/ssl/certs", "/etc/ssl/openssl.cnf", "/etc/ca-certificates", "/etc/pki/tls", "/etc/pki/ca-trust", "/etc/crypto-policies",
    "/proc/meminfo", "/proc/cpuinfo", "/proc/stat", "/proc/uptime", "/proc/loadavg", "/proc/version", "/proc/filesystems", "/proc/sys",
    "/sys/fs/cgroup", "/sys/devices/system", "/sys/kernel/mm/transparent_hugepage",
    "/dev/random", "/dev/urandom", "/dev/zero", "/dev/full",
};
static const char *const network_files[] = { "/etc/resolv.conf", "/etc/hosts", "/etc/host.conf", "/etc/gai.conf", "/etc/services", "/etc/protocols" };
/* A program needs its own /proc/<pid>, which no rule can name in advance, so all of /proc is readable. The kernel still refuses
   another process's environment, memory and open files there, as it would refuse to trace it. */
static const char *const program_files[] = { "/bin", "/sbin", "/opt", "/snap", "/proc", "/etc/gitconfig", "/etc/inputrc", "/etc/terminfo", "/etc/java", "/etc/python3" };

static int abi;
static uint64_t handled;

static void fail(const char *format, ...)
{
    va_list arguments;
    va_start(arguments, format);
    fputs("tereditor-confine: ", stderr);
    vfprintf(stderr, format, arguments);
    fputc('\n', stderr);
    va_end(arguments);
    exit(125);
}

static void allow(int ruleset, int file, uint64_t access, const char *path)
{
    struct stat status;
    if (fstat(file, &status) != 0) fail("could not look at %s: %s", path, strerror(errno));
    if (!S_ISDIR(status.st_mode)) access &= FS_OF_FILES;
    struct path_rule rule = { access & handled, file };
    if (rule.access != 0 && syscall(NR_LANDLOCK_ADD_RULE, ruleset, RULE_PATH, &rule, 0) != 0)
        fail("could not allow %s: %s", path, strerror(errno));
}

/* A system path may be a link (/lib64, /etc/resolv.conf); what it leads to is the system's. One that is missing is left out. */
static void allow_system(int ruleset, const char *const *paths, size_t count, uint64_t access)
{
    for (size_t index = 0; index < count; index++) {
        int file = open(paths[index], O_PATH | O_CLOEXEC);
        if (file < 0) continue;
        allow(ruleset, file, access, paths[index]);
        close(file);
    }
}

/* A path the host named, which it resolved already. A link in it now was put there since, maybe by a plugin that may write beside
   it, and would lead the grant elsewhere: refuse to start. */
static void allow_named(int ruleset, const char *path, uint64_t access)
{
    struct { uint64_t flags, mode, resolve; } how = { O_PATH | O_CLOEXEC, 0, 0x04 /* RESOLVE_NO_SYMLINKS */ };
    int file = (int)syscall(NR_OPENAT2, AT_FDCWD, path, &how, sizeof how);
    if (file < 0) fail("could not open %s: %s", path, strerror(errno));
    allow(ruleset, file, access, path);
    close(file);
}

/* The program and its ELF interpreter are the only files that may be executed when no program may be started. */
static void allow_program(int ruleset, const char *path)
{
    int file = open(path, O_RDONLY | O_CLOEXEC);
    if (file < 0) fail("could not open %s: %s", path, strerror(errno));
    allow(ruleset, file, FS_EXECUTE | FS_READ_FILE, path);
    Elf64_Ehdr header;
    if (pread(file, &header, sizeof header, 0) != sizeof header || memcmp(header.e_ident, ELFMAG, SELFMAG) != 0 || header.e_ident[EI_CLASS] != ELFCLASS64)
        fail("%s is not a 64-bit program", path);
    for (int index = 0; index < header.e_phnum; index++) {
        Elf64_Phdr segment;
        if (pread(file, &segment, sizeof segment, (off_t)(header.e_phoff + (uint64_t)index * sizeof segment)) != sizeof segment) break;
        if (segment.p_type != PT_INTERP) continue;
        char interpreter[4096];
        if (segment.p_filesz == 0 || segment.p_filesz >= sizeof interpreter || pread(file, interpreter, segment.p_filesz, (off_t)segment.p_offset) != (ssize_t)segment.p_filesz) break;
        interpreter[segment.p_filesz] = 0;
        int loader = open(interpreter, O_PATH | O_CLOEXEC);
        if (loader < 0) fail("could not open %s: %s", interpreter, strerror(errno));
        allow(ruleset, loader, FS_EXECUTE | FS_READ_FILE, interpreter);
        close(loader);
        break;
    }
    close(file);
}

/* The seccomp program. */
static struct sock_filter filter[1024];
static unsigned short length;

static void add(uint16_t code, uint32_t value, uint8_t yes, uint8_t no)
{
    if (length == sizeof filter / sizeof *filter) fail("the seccomp filter is too long");
    filter[length++] = (struct sock_filter){ code, yes, no, value };
}

#define LOAD(field) add(BPF_LD | BPF_W | BPF_ABS, (uint32_t)offsetof(struct seccomp_data, field), 0, 0)
/* The low half of an argument: the kernel reads the arguments compared here as 32-bit values. */
#define LOAD_ARGUMENT(index) LOAD(args[index])
#define EQUALS(value, yes, no) add(BPF_JMP | BPF_JEQ | BPF_K, (uint32_t)(value), yes, no)
#define ANY_BIT(value, yes, no) add(BPF_JMP | BPF_JSET | BPF_K, (uint32_t)(value), yes, no)
#define AND(value) add(BPF_ALU | BPF_AND | BPF_K, (uint32_t)(value), 0, 0)
#define ANSWER(error) add(BPF_RET | BPF_K, SECCOMP_RET_ERRNO | (error), 0, 0)
#define PERMIT() add(BPF_RET | BPF_K, SECCOMP_RET_ALLOW, 0, 0)

static void refuse(int number, int error)
{
    EQUALS(number, 0, 1);
    ANSWER(error);
}

/* Each block below starts with the call's number loaded and ends every path through it, so the next block finds it loaded too. */
static void refuse_unless_argument(int number, int argument, uint32_t value, int error)
{
    EQUALS(number, 0, 4);
    LOAD_ARGUMENT(argument);
    EQUALS(value, 0, 1);
    PERMIT();
    ANSWER(error);
}

static void build_filter(int network, int programs, int watch)
{
    LOAD(arch);
    EQUALS(ARCHITECTURE, 1, 0);
    add(BPF_RET | BPF_K, SECCOMP_RET_KILL_PROCESS, 0, 0);
    LOAD(nr);
#if defined(__x86_64__)
    /* The x32 calls have numbers of their own, which nothing below names. */
    add(BPF_JMP | BPF_JGE | BPF_K, 0x40000000u, 0, 1);
    ANSWER(ENOSYS);
#endif

    /* Sockets. Without the network, none. With it, IP only: a Unix socket reaches agents, containers and tereditor itself. */
    if (network) {
        EQUALS(__NR_socket, 0, 5);
        LOAD_ARGUMENT(0);
        EQUALS(AF_INET, 1, 0);
        EQUALS(AF_INET6, 0, 1);
        PERMIT();
        ANSWER(EACCES);
    } else refuse(__NR_socket, EACCES);
    /* A connected pair reaches nobody else. A datagram pair can be connected again to another socket. */
    EQUALS(__NR_socketpair, 0, 7);
    LOAD_ARGUMENT(0);
    EQUALS(AF_UNIX, 0, 4);
    LOAD_ARGUMENT(1);
    AND(0xf);
    EQUALS(SOCK_STREAM, 0, 1);
    PERMIT();
    ANSWER(EACCES);
    /* io_uring opens sockets and files without a system call that this filter sees. */
    refuse(__NR_io_uring_setup, ENOSYS);
    refuse(__NR_io_uring_enter, ENOSYS);
    refuse(__NR_io_uring_register, ENOSYS);

    /* Namespaces. clone3 passes its flags in memory, where a filter cannot look: without it, libraries use clone. */
    refuse(NR_CLONE3, ENOSYS);
    EQUALS(__NR_clone, 0, 4);
    LOAD_ARGUMENT(0);
    ANY_BIT(0x7e020080u /* every CLONE_NEW* */, 0, 1);
    ANSWER(EPERM);
    PERMIT();

    static const int never[] = {
        __NR_unshare, __NR_setns,
        /* Other processes. */
        __NR_ptrace, __NR_process_vm_readv, __NR_process_vm_writev, __NR_kcmp, NR_PIDFD_GETFD,
        /* A new session or group would outlive the kill of the plugin's group. */
        __NR_setsid, __NR_setpgid,
        /* The kernel's key ring. */
        __NR_add_key, __NR_request_key, __NR_keyctl,
        /* Mounts and what only an administrator does. */
        __NR_mount, __NR_umount2, __NR_pivot_root, __NR_chroot, NR_OPEN_TREE, NR_OPEN_TREE_ATTR, NR_MOVE_MOUNT, NR_FSOPEN, NR_FSCONFIG, NR_FSMOUNT, NR_FSPICK,
        NR_MOUNT_SETATTR, __NR_open_by_handle_at, __NR_init_module, __NR_finit_module, __NR_delete_module, __NR_kexec_load, __NR_reboot, __NR_swapon, __NR_swapoff,
        __NR_acct, __NR_quotactl, __NR_syslog, __NR_personality,
        /* Large attack surface that no plugin needs. */
        __NR_bpf, __NR_perf_event_open, __NR_userfaultfd, __NR_fanotify_init,
    };
    for (size_t index = 0; index < sizeof never / sizeof *never; index++) refuse(never[index], EPERM);

    /* Typing into a terminal. */
    EQUALS(__NR_ioctl, 0, 5);
    LOAD_ARGUMENT(1);
    EQUALS(0x5412 /* TIOCSTI */, 1, 0);
    EQUALS(0x541c /* TIOCLINUX */, 0, 1);
    ANSWER(EPERM);
    PERMIT();

    /* The limits of another process of the user's. */
    refuse_unless_argument(__NR_prlimit64, 0, 0, EPERM);

    /* File names can be watched where they cannot be read, so only a plugin that reads projects may watch. */
    if (!watch) refuse(__NR_inotify_add_watch, EACCES);

    /* Landlock has no right for a path's mode, owner, times and attributes. Compilers and archivers set modes by path, so a plugin
       that may start programs keeps these calls. */
    if (!programs) {
        static const int metadata[] = {
#if defined(__x86_64__)
            __NR_chmod, __NR_chown, __NR_lchown, __NR_utime, __NR_utimes, __NR_futimesat,
#endif
            __NR_fchmodat, NR_FCHMODAT2, __NR_fchownat, __NR_setxattr, __NR_lsetxattr, __NR_removexattr, __NR_lremovexattr, NR_SETXATTRAT, NR_REMOVEXATTRAT,
            NR_FILE_SETATTR,
        };
        for (size_t index = 0; index < sizeof metadata / sizeof *metadata; index++) refuse(metadata[index], EPERM);
        /* With no path (futimens) it acts on an open file, which Landlock allowed. Both halves of the pointer are compared. */
        EQUALS(__NR_utimensat, 0, 6);
        LOAD_ARGUMENT(1);
        EQUALS(0, 0, 3);
        add(BPF_LD | BPF_W | BPF_ABS, (uint32_t)offsetof(struct seccomp_data, args[1]) + 4, 0, 0);
        EQUALS(0, 0, 1);
        PERMIT();
        ANSWER(EPERM);
    }

    /* Before ABI 6 Landlock does not hold signals back. The process id stays the same across the exec below. A plugin that may start
       programs has to be able to end them, so it can signal the user's other processes on such a kernel. */
    if (abi < 6 && !programs) {
        refuse_unless_argument(__NR_kill, 0, (uint32_t)getpid(), EPERM);
        refuse_unless_argument(__NR_tgkill, 0, (uint32_t)getpid(), EPERM);
        refuse(__NR_tkill, EPERM);
        refuse(__NR_rt_sigqueueinfo, EPERM);
        refuse(__NR_rt_tgsigqueueinfo, EPERM);
        refuse(424 /* pidfd_send_signal */, EPERM);
    }

    /* Before ABI 3 Landlock lets a file be emptied without the right to write it. */
    if (abi < 3) {
        refuse(__NR_truncate, EACCES);
        refuse(NR_OPENAT2, ENOSYS);
        for (int kind = 0; kind < 2; kind++) {
#if defined(__x86_64__)
            int number = kind == 0 ? __NR_openat : __NR_open;
#else
            int number = __NR_openat;
            if (kind == 1) break;
#endif
            EQUALS(number, 0, 5);
            LOAD_ARGUMENT(kind == 0 ? 2 : 1);
            AND(O_TRUNC | O_ACCMODE);
            EQUALS(O_TRUNC | O_RDONLY, 0, 1);
            ANSWER(EACCES);
            PERMIT();
        }
    }
    PERMIT();
}

/* A host that runs as root has the kernel's capabilities, and those pass checks that Landlock is not asked about: CAP_PERFMON alone
   opens any process's environment and memory in /proc. So the program has none, and with no_new_privs an exec cannot bring one back. */
static void drop_capabilities(void) {
    /* Only a process that has CAP_SETPCAP may lower the bounding set, and only that one needs to. */
    for (int capability = 0; prctl(PR_CAPBSET_READ, capability, 0, 0, 0) >= 0; capability++) (void)prctl(PR_CAPBSET_DROP, capability, 0, 0, 0);
    struct __user_cap_header_struct header = { _LINUX_CAPABILITY_VERSION_3, 0 };
    struct __user_cap_data_struct none[_LINUX_CAPABILITY_U32S_3];
    memset(none, 0, sizeof none);
    if (syscall(SYS_capset, &header, none) != 0) fail("could not give up capabilities: %s", strerror(errno));
}

int main(int count, char **arguments)
{
    int network = 0, programs = 0, watch = 0, index = 1;
    for (; index < count && strcmp(arguments[index], "--") != 0; index++) {
        const char *word = arguments[index];
        if (strcmp(word, "--network") == 0) network = 1;
        else if (strcmp(word, "--programs") == 0) programs = 1;
        else if (strcmp(word, "--watch") == 0) watch = 1;
        else if ((strcmp(word, "--read") == 0 || strcmp(word, "--write") == 0) && index + 1 < count) index++;
        else fail("unknown argument %s", word);
    }
    if (index + 1 >= count) fail("no program to start");
    char **program = arguments + index + 1;

    abi = (int)syscall(NR_LANDLOCK_CREATE_RULESET, NULL, 0, RULESET_VERSION);
    if (abi < 1) fail("this Linux kernel has no Landlock, or it is turned off (%s)", strerror(errno));
    handled = (FS_MAKE_SYM << 1) - 1;
    if (abi >= 2) handled |= FS_REFER;
    if (abi >= 3) handled |= FS_TRUNCATE;
    if (abi >= 5) handled |= FS_IOCTL_DEV;
    struct ruleset_attributes attributes = { handled, abi >= 4 && !network ? NET_TCP : 0, abi >= 6 ? SCOPES : 0 };
    /* An older kernel accepts the longer structure while the fields it does not know are zero. */
    int ruleset = (int)syscall(NR_LANDLOCK_CREATE_RULESET, &attributes, sizeof attributes, 0);
    if (ruleset < 0) fail("could not make the Landlock rules: %s", strerror(errno));

    uint64_t run = programs ? FS_EXECUTE : 0;
#define SYSTEM(paths, access) allow_system(ruleset, paths, sizeof paths / sizeof *paths, access)
    SYSTEM(system_files, READ | run);
    if (network) SYSTEM(network_files, READ);
    if (programs) SYSTEM(program_files, READ | run);
    static const char *const null_device[] = { "/dev/null" };
    SYSTEM(null_device, FS_READ_FILE | FS_WRITE_FILE | FS_TRUNCATE | FS_IOCTL_DEV);

    /* This process's own /proc directory, which is the program's after the exec. The rule holds only as long as the kernel keeps this
       entry in memory, so the descriptor stays open in the program (no O_CLOEXEC). It opens nothing that the rules do not. */
    int self = open("/proc/self", O_PATH | O_DIRECTORY);
    if (self < 0) fail("could not open /proc/self: %s", strerror(errno));
    allow(ruleset, self, READ, "/proc/self");

    for (int at = 1; at < index; at++) {
        if (strcmp(arguments[at], "--read") == 0) allow_named(ruleset, arguments[++at], READ | run);
        else if (strcmp(arguments[at], "--write") == 0) allow_named(ruleset, arguments[++at], WRITE | run);
    }
    allow_program(ruleset, program[0]);

    drop_capabilities();
    if (prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) != 0) fail("could not give up new privileges: %s", strerror(errno));
    if (syscall(NR_LANDLOCK_RESTRICT_SELF, ruleset, 0) != 0) fail("could not apply the Landlock rules: %s", strerror(errno));
    close(ruleset);
    build_filter(network, programs, watch);
    struct sock_fprog compiled = { length, filter };
    if (prctl(PR_SET_SECCOMP, SECCOMP_MODE_FILTER, &compiled, 0, 0) != 0) fail("could not apply the seccomp filter: %s", strerror(errno));

    execv(program[0], program);
    fail("could not start %s: %s", program[0], strerror(errno));
    return 125;
}
