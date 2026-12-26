// Trusted one-shot verifier only. Install on every JVM thread before reading input.
#define _GNU_SOURCE
#include <dirent.h>
#include <limits.h>
#include <string.h>
#include <sys/stat.h>
#include <errno.h>
#include <fcntl.h>
#include <jni.h>
#include <linux/audit.h>
#include <linux/filter.h>
#include <linux/seccomp.h>
#include <stddef.h>
#include <sys/prctl.h>
#include <sys/resource.h>
#include <sys/mman.h>
#include <sys/socket.h>
#include <sys/syscall.h>
#include <unistd.h>

#if defined(__x86_64__)
#define ARCH AUDIT_ARCH_X86_64
#elif defined(__aarch64__)
#define ARCH AUDIT_ARCH_AARCH64
#else
#error Unsupported architecture
#endif

#define ALLOW(n) BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_##n, 0, 1), \
                 BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW)
#define DENY BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ERRNO | EPERM)

static struct sock_filter rules[] = {
    BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, arch)),
    BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, ARCH, 1, 0),
    BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_KILL_PROCESS),
    BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, nr)),
    ALLOW(read), ALLOW(pread64), ALLOW(lseek), ALLOW(close), ALLOW(fstat),
    ALLOW(brk), ALLOW(mmap), ALLOW(mremap), ALLOW(mprotect), ALLOW(munmap), ALLOW(madvise),
    ALLOW(futex), ALLOW(sched_yield), ALLOW(sched_getaffinity),
    ALLOW(getpid), ALLOW(gettid), ALLOW(getuid), ALLOW(geteuid), ALLOW(getrandom),
    ALLOW(clock_gettime), ALLOW(clock_nanosleep), ALLOW(nanosleep), ALLOW(gettimeofday),
    ALLOW(rt_sigaction), ALLOW(rt_sigprocmask), ALLOW(rt_sigreturn), ALLOW(sigaltstack),
    ALLOW(exit), ALLOW(exit_group), ALLOW(restart_syscall),
    BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_write, 1, 0),
    DENY,
    BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, args[0])),
    BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, STDOUT_FILENO, 1, 0),
    BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, STDERR_FILENO, 0, 1),
    BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW),
    DENY
};

// Nothing inherited from the server except its three redirected pipes.
// Inspect after warm-up and before input. Reject extra files, directories and sockets.
static int check_descriptors(void)
{
    struct stat st, allowed[4];
    const char *paths[] = {"runtime/lib/modules", "apksig.jar", "/dev/random", "/dev/urandom"};
    for (int i = 0; i < 4; ++i)
        if (stat(paths[i], &allowed[i]) != 0) return 0;
    for (int fd = 0; fd < 3; ++fd)
        if (fstat(fd, &st) != 0 || !S_ISFIFO(st.st_mode) ||
            (fcntl(fd, F_GETFL) & O_ACCMODE) != (fd == 0 ? O_RDONLY : O_WRONLY)) return 0;
    DIR *dir = opendir("/proc/self/fd");
    if (!dir) return 0;
    int ok = 0;
    for (;;) {
        errno = 0;
        struct dirent *entry = readdir(dir);
        if (!entry) { ok = !errno; break; }
        if (entry->d_name[0] == '.') continue;
        int fd = 0;
        for (const char *digit = entry->d_name; *digit; ++digit) {
            if (*digit < '0' || *digit > '9' || fd > (INT_MAX - 9) / 10) {
                closedir(dir);
                return 0;
            }
            fd = fd * 10 + (*digit - '0');
        }
        if (fd < 3 || fd == dirfd(dir)) continue;
        if (fstat(fd, &st) != 0 || (fcntl(fd, F_GETFL) & O_ACCMODE) != O_RDONLY) break;
        int matched = 0;
        for (int i = 0; i < 4; ++i)
            if (st.st_dev == allowed[i].st_dev && st.st_ino == allowed[i].st_ino) matched = 1;
        if (!matched) break;
    }
    return closedir(dir) == 0 && ok;
}

static int tighten(int resource, rlim_t ceiling)
{
    struct rlimit current;
    if (getrlimit(resource, &current)) return 0;
    if (current.rlim_cur > ceiling) current.rlim_cur = ceiling;
    current.rlim_max = current.rlim_cur;
    return setrlimit(resource, &current) == 0;
}

static int limit_resources(void)
{
    const rlim_t bytes = 512ULL * 1024 * 1024;
    if (!tighten(RLIMIT_CORE, 0) || !tighten(RLIMIT_CPU, 20) || !tighten(RLIMIT_AS, bytes))
        return 0;
    // RLIMIT_AS prevents growth but does not revoke existing reservations.
    FILE *stats = fopen("/proc/self/statm", "r");
    if (!stats) return 0;
    // Avoid the C23 scanf ABI on older glibc container images.
    unsigned long pages = 0;
    int c;
    while ((c = fgetc(stats)) >= '0' && c <= '9') {
        if (pages > (ULONG_MAX - 9) / 10) { fclose(stats); return 0; }
        pages = pages * 10 + (unsigned long)(c - '0');
    }
    fclose(stats);
    long size = sysconf(_SC_PAGESIZE);
    if (c != ' ' || !pages || size <= 0 || pages >= bytes / (unsigned long)size) return 0;
    // Check denial without committing or touching any memory.
    return mmap(NULL, bytes + 1, PROT_NONE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0) == MAP_FAILED &&
           errno == ENOMEM;
}

JNIEXPORT jboolean JNICALL Java_VerifyPackage_restrictLinux(JNIEnv *env, jclass type)
{
    struct sock_fprog program = { sizeof(rules) / sizeof(rules[0]), rules };
    if (!limit_resources() || !check_descriptors() || prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) != 0 ||
        syscall(SYS_seccomp, SECCOMP_SET_MODE_FILTER, SECCOMP_FILTER_FLAG_TSYNC, &program) != 0)
        return JNI_FALSE;
    // Check harmless operations that would normally succeed even with --network none.
    return open("/dev/null", O_RDONLY) == -1 && errno == EPERM &&
           open("/dev/null", O_WRONLY) == -1 && errno == EPERM &&
           socket(AF_INET, SOCK_STREAM, 0) == -1 && errno == EPERM &&
           socket(AF_INET6, SOCK_DGRAM, 0) == -1 && errno == EPERM &&
           socket(AF_UNIX, SOCK_STREAM, 0) == -1 && errno == EPERM;
}
