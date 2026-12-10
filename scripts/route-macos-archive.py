"""Rewrite reviewed pathname imports in a copy of a Mach-O archive.

Apple nm -u prints bare symbols, and Intel uses INODE64 variants of several
libc functions. Never rename definitions, host references or libc itself.
"""
import argparse
from pathlib import Path
import subprocess

PREFIX = "_pginline_darwin_redirect_"
PATH_NAMES = {
    "access", "chdir", "chmod", "chown", "fopen", "freopen", "getcwd",
    "lstat", "mkdir", "open", "opendir", "readlink", "realpath", "rename",
    "rmdir", "stat", "symlink", "truncate", "unlink", "utime",
}
# Resource creators and destructive operations in both #62 inventories.
RESOURCE_NAMES = {
    "close", "closedir", "fclose", "readdir", "dup", "dup2", "pipe",
    "kqueue", "socket", "socketpair", "accept", "shm_open", "fcntl", "fflush", "setvbuf",
}
# The actual #63 inventories contain these environment and parser imports.
# Plain data symbols are redirected too; never use TLS replacements for
# the existing Mach-O ordinary data relocations.
ENV_NAMES = {
    "environ", "getenv", "setenv", "unsetenv", "setlocale", "localeconv",
    "localtime", "strftime", "getopt", "optarg", "optind", "opterr",
    "optreset", "_NSGetArgv",
}
OTHER_ENV_NAMES = {"putenv", "clearenv", "setproctitle", "setproctitle_fast", "tzset"}
SIGNAL_NAMES = {"sigaction", "sigprocmask", "kill", "raise", "setitimer", "kevent"}
OTHER_SIGNAL_NAMES = {"signal", "pthread_kill", "alarm", "ualarm", "sigqueue", "sigwait", "sigsuspend", "timer_create", "timer_settime", "getitimer"}
# Both verified #65 architectures import mmap, umask and these process APIs.
# The native pgl_munmap patch introduces the previously missing real munmap.
MEMORY_PROCESS_NAMES = {"mmap", "munmap", "shm_unlink", "umask", "fork", "waitpid", "setsid", "srandom"}
# Actual #66 residual imports on both architectures. _exit in C has
# Mach-O spelling __exit; exit is the native trampoline's fatal fallback.
IPC_PROCESS_NAMES = {"semget", "semctl", "semop", "openlog", "closelog", "syslog", "popen", "pclose", "_exit"}
# Exact remaining descriptor, stream, network and loader calls in #67.
IO_NAMES = {
    "read", "write", "pread", "pwrite", "preadv", "pwritev", "lseek",
    "fstat", "fsync", "fdatasync", "ftruncate", "isatty", "fileno",
    "backtrace_symbols_fd", "poll", "select", "clearerr", "feof", "ferror",
    "fgetc", "getc", "fgets", "fread", "fseek", "fseeko", "ftell",
    "fputc", "fputs", "fwrite", "fprintf", "fscanf",
}
NETWORK_NAMES = {
    "bind", "connect", "listen", "recv", "send", "recvfrom", "sendto",
    "getsockname", "getsockopt", "setsockopt", "getpeereid",
    "getaddrinfo", "freeaddrinfo", "getnameinfo",
}
LOADER_NAMES = {"dlopen", "dlsym", "dlclose", "dlerror"}
OTHER_IO_NAMES = {"readv", "writev", "fgetpos", "fsetpos", "rewind",
                  "fchmod", "fchown", "flock", "ioctl", "shutdown",
                  "getpeername", "dladdr", "dlopen_preflight", "dlopen_from"}
OTHER_IPC_PROCESS_NAMES = {"semtimedop", "sem_open", "sem_close", "sem_unlink", "sem_wait", "sem_post", "sem_init", "sem_destroy", "vsyslog", "setlogmask"}
OTHER_MEMORY_PROCESS_NAMES = {"mprotect", "mremap", "madvise", "msync", "vfork", "posix_spawn", "posix_spawnp", "execve", "execv", "execvp", "wait", "wait4", "setpgid", "random", "srandomdev"}
# A new creator/ownership-transfer API must be reviewed before it can
# bypass the registry. Dynamic modules remain a separate boundary.
OTHER_RESOURCE_NAMES = {
    "fdopen", "fdopendir", "accept4", "pipe2", "dup3",
    "closefrom", "close_range", "fcloseall", "kqueue1", "freopen64",
}
# Unexpected additions fail instead of silently using process cwd.
OTHER_PATH_NAMES = {
    "fchdir", "chroot", "openat", "faccessat", "fstatat", "mkdirat",
    "renameat", "renameatx_np", "unlinkat", "readlinkat", "symlinkat",
    "link", "linkat", "lchmod", "lchown", "remove", "mkfifo",
    "mkstemp", "mkdtemp", "utimes", "lutimes", "getwd", "glob",
    "scandir", "fts_open", "pathconf", "statfs", "realpathat",
}
VARIANTS = {
    "stat": {"INODE64"}, "lstat": {"INODE64"}, "opendir": {"INODE64"},
    "realpath": {"DARWIN_EXTSN"}, "readdir": {"INODE64"}, "syslog": {"DARWIN_EXTSN"}, "fstat": {"INODE64"}, "select": {"1050"},
}


def symbols(path, undefined=False):
    flags = ["-g", "-u"] if undefined else ["-g", "-U"]
    output = subprocess.check_output(["nm", *flags, str(path)], text=True)
    result = set()
    for line in output.splitlines():
        fields = line.split()
        if not fields or line.endswith(":"):
            continue
        name = fields[-1]
        if name.startswith("_"):
            result.add(name)
    return result


def mapping_for(external, adapter):
    mapping = {}
    for name in sorted(external):
        base, sep, variant = name.removeprefix("_").partition("$")
        if base in OTHER_PATH_NAMES | OTHER_RESOURCE_NAMES | OTHER_ENV_NAMES | OTHER_SIGNAL_NAMES | OTHER_MEMORY_PROCESS_NAMES | OTHER_IPC_PROCESS_NAMES | OTHER_IO_NAMES:
            raise SystemExit(f"Unreviewed pathname reference: {name}")
        if base not in PATH_NAMES | RESOURCE_NAMES | ENV_NAMES | SIGNAL_NAMES | MEMORY_PROCESS_NAMES | IPC_PROCESS_NAMES | IO_NAMES | NETWORK_NAMES | LOADER_NAMES:
            continue
        if sep and variant not in VARIANTS.get(base, set()):
            raise SystemExit(f"Unreviewed Darwin pathname ABI: {name}")
        target = PREFIX + base
        if target not in adapter:
            raise SystemExit(f"Missing private pathname adapter: {target}")
        mapping[name] = target
    present = {target.removeprefix(PREFIX) for target in mapping.values()}
    missing = (PATH_NAMES | RESOURCE_NAMES | ENV_NAMES | SIGNAL_NAMES | MEMORY_PROCESS_NAMES | IPC_PROCESS_NAMES | IO_NAMES | NETWORK_NAMES | LOADER_NAMES) - present
    if missing:
        raise SystemExit(f"Expected pathname/resource/environment references absent: {sorted(missing)}")
    return mapping


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("archive", type=Path)
    parser.add_argument("adapter", type=Path)
    parser.add_argument("destination", type=Path)
    parser.add_argument("mapping", type=Path)
    parser.add_argument("--objcopy", required=True)
    parser.add_argument("--extra-adapter", action="append", type=Path, default=[])
    args = parser.parse_args()
    defined = symbols(args.archive)
    before = symbols(args.archive, undefined=True)
    external = before - defined
    adapter_symbols = symbols(args.adapter)
    for adapter in args.extra_adapter:
        adapter_symbols |= symbols(adapter)
    mapping = mapping_for(external, adapter_symbols)
    args.mapping.write_text("".join(f"{old} {new}\n" for old, new in mapping.items()))
    subprocess.run([args.objcopy, f"--redefine-syms={args.mapping}",
                    str(args.archive), str(args.destination)], check=True)
    subprocess.run(["ranlib", str(args.destination)], check=True)
    after = symbols(args.destination, undefined=True)
    if set(mapping) & after or not set(mapping.values()) <= after:
        raise SystemExit("Darwin archive pathname redirect audit failed")
    if symbols(args.destination) != defined:
        raise SystemExit("Darwin archive defined symbols changed")
    if after != (before - set(mapping)) | set(mapping.values()):
        raise SystemExit("Unexpected change in Darwin archive undefined symbols")
    args.mapping.with_name("archive-external-symbols.log").write_text(
        "".join(name + "\n" for name in sorted(external)))
    args.mapping.with_name("remaining-external-symbols.log").write_text(
        "".join(name + "\n" for name in sorted(external - set(mapping))))
    print(f"Routed {len(mapping)} actual Mach-O pathname imports.")
    print("PASS: macos-archive-path-routing")


if __name__ == "__main__":
    main()
