/* Only external references in the private Mach-O PostgreSQL archive are
 * renamed to these functions. Ordinary host and libc calls are untouched.
 * Tracks reviewed file and mapping ownership and private creation modes.
 * This is not an access sandbox or complete dynamic-loader isolation.
 */
#include "darwin_paths.h"
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/types.h>
#include <unistd.h>
#include <utime.h>
#include <sys/event.h>
#include <signal.h>
#include <sys/socket.h>
#include <netdb.h>
#include <arpa/inet.h>
#include <netinet/in.h>
#include <sys/mman.h>
#include <sys/wait.h>
#include <sys/uio.h>
#include <sys/select.h>
#include <poll.h>
#include <execinfo.h>

static _Thread_local char cwd[PATH_MAX];
static _Thread_local bool active;
static _Thread_local pginline_darwin_path_counts counts;
typedef enum { OWN_FD, OWN_FILE, OWN_DIR, OWN_MAP } resource_kind;
typedef struct { resource_kind kind; uintptr_t value; size_t length; } resource;
static _Thread_local mode_t engine_mask;
static _Thread_local resource *owned;
static _Thread_local size_t used, capacity;

static size_t lookup(resource_kind kind, uintptr_t value)
{
    if (active)
        for (size_t i = 0; i < used; ++i)
            if (owned[i].kind == kind && owned[i].value == value) return i;
    return SIZE_MAX;
}

static bool reserve(size_t extra)
{
    if (!active) { errno = EPERM; return false; }
    if (extra <= capacity - used) return true;
    size_t next = capacity ? capacity * 2 : 64;
    if (next < capacity || next < used + extra || next > SIZE_MAX / sizeof(*owned)) {
        errno = ENOMEM; return false;
    }
    resource *p = realloc(owned, next * sizeof(*owned));
    if (!p) return false;
    owned = p; capacity = next;
    return true;
}

static void record(resource_kind kind, uintptr_t value)
{
    owned[used++] = (resource){kind, value, 0};
    ++counts.resources_opened;
}

static void retire(size_t i)
{
    if (owned[i].kind == OWN_MAP) ++counts.mappings_closed;
    owned[i] = owned[--used];
    ++counts.resources_closed;
}

static bool foreign(void)
{
    ++counts.foreign_rejected;
    errno = EBADF;
    return false;
}

static bool owns_fd(int fd)
{
    return fd >= 0 && lookup(OWN_FD, (uintptr_t)fd) != SIZE_MAX;
}

static bool owns_stream(FILE *stream)
{
    return stream && lookup(OWN_FILE, (uintptr_t)stream) != SIZE_MAX;
}

static bool owns_directory(DIR *directory)
{
    return directory && lookup(OWN_DIR, (uintptr_t)directory) != SIZE_MAX;
}

static int record_fd(int fd)
{
    if (fd >= 0) record(OWN_FD, (uintptr_t)fd);
    return fd;
}

/* Do not collapse .. lexically: symlink traversal has POSIX semantics.
 * Pass the constructed absolute path to the actual OS operation. */
static const char *resolve(const char *path, char buffer[PATH_MAX])
{
    if (!active) { errno = EPERM; return NULL; }
    if (!path) { errno = EFAULT; return NULL; }
    if (!*path) { errno = ENOENT; return NULL; }
    ++counts.path_calls;
    if (path[0] == '/') return path;
    ++counts.relative_paths;
    int n = snprintf(buffer, PATH_MAX, "%s%s%s", cwd,
                     !strcmp(cwd, "/") ? "" : "/", path);
    if (n < 0 || n >= PATH_MAX) { errno = ENAMETOOLONG; return NULL; }
    return buffer;
}

static int set_cwd(const char *path)
{
    char canonical[PATH_MAX];
    if (!realpath(path, canonical)) return -1;
    struct stat info;
    if (stat(canonical, &info)) return -1;
    if (!S_ISDIR(info.st_mode)) { errno = ENOTDIR; return -1; }
    if (access(canonical, X_OK)) return -1;
    memcpy(cwd, canonical, strlen(canonical) + 1);
    return 0;
}

int pginline_darwin_paths_begin(const char *absolute_root)
{
    if (active) { errno = EBUSY; return -1; }
    if (!absolute_root || absolute_root[0] != '/') { errno = EINVAL; return -1; }
    if (set_cwd(absolute_root)) return -1;
    memset(&counts, 0, sizeof(counts));
    engine_mask = 0077;
    active = true;
    return 0;
}

int pginline_darwin_paths_end(pginline_darwin_path_counts *out)
{
    if (!active) { errno = EPERM; return -1; }
    int first_error = 0;
    while (used) {
        resource item = owned[used - 1];
        int rc;
        switch (item.kind) {
            case OWN_FD: rc = close((int)item.value); break;
            case OWN_FILE: rc = fclose((FILE *)item.value); break;
            case OWN_DIR: rc = closedir((DIR *)item.value); break;
            case OWN_MAP: rc = munmap((void *)item.value, item.length); break;
            default: rc = -1; errno = EINVAL; break;
        }
        if (rc && !first_error) first_error = errno ? errno : EIO;
        retire(used - 1);
        ++counts.cleanup_closed;
    }
    free(owned);
    owned = NULL; capacity = 0;
    if (out) *out = counts;
    memset(&counts, 0, sizeof(counts));
    cwd[0] = 0;
    active = false;
    if (first_error) { errno = first_error; return -1; }
    return 0;
}

int pginline_darwin_redirect_chdir(const char *path)
{
    char buffer[PATH_MAX];
    const char *absolute = resolve(path, buffer);
    if (!absolute || set_cwd(absolute)) return -1;
    ++counts.cwd_changes;
    return 0;
}

char *pginline_darwin_redirect_getcwd(char *buffer, size_t size)
{
    if (!active) { errno = EPERM; return NULL; }
    size_t length = strlen(cwd) + 1;
    ++counts.cwd_reads;
    if (!buffer) {
        if (size && size < length) { errno = ERANGE; return NULL; }
        buffer = malloc(size ? size : length);
        if (!buffer) return NULL;
    } else if (size < length) {
        errno = size ? ERANGE : EINVAL;
        return NULL;
    }
    memcpy(buffer, cwd, length);
    return buffer;
}

#define PATH1(name, decl, args) \
    int pginline_darwin_redirect_##name decl { \
        char buffer[PATH_MAX]; const char *absolute = resolve(path, buffer); \
        return absolute ? name args : -1; \
    }
PATH1(access, (const char *path, int mode), (absolute, mode))
PATH1(chmod, (const char *path, mode_t mode), (absolute, mode))
PATH1(chown, (const char *path, uid_t uid, gid_t gid), (absolute, uid, gid))
PATH1(mkdir, (const char *path, mode_t mode), (absolute, mode & ~engine_mask))
PATH1(rmdir, (const char *path), (absolute))
PATH1(unlink, (const char *path), (absolute))
PATH1(stat, (const char *path, struct stat *info), (absolute, info))
PATH1(lstat, (const char *path, struct stat *info), (absolute, info))
PATH1(truncate, (const char *path, off_t length), (absolute, length))
PATH1(utime, (const char *path, const struct utimbuf *times), (absolute, times))

int pginline_darwin_redirect_open(const char *path, int flags, ...)
{
    char buffer[PATH_MAX];
    const char *absolute = resolve(path, buffer);
    if (!absolute || !reserve(1)) return -1;
    int fd;
    if (flags & O_CREAT) {
        va_list args;
        va_start(args, flags);
        mode_t mode = (mode_t)va_arg(args, int);
        va_end(args);
        fd = open(absolute, flags, mode & ~engine_mask);
    } else {
        fd = open(absolute, flags);
    }
    if (fd >= 0) ++counts.file_opens;
    return record_fd(fd);
}

/* fopen creation also has to respect the private umask. Do not use
 * chmod/fchmod after creation: that would affect existing files and
 * permit a transient over-broad mode. The real host umask may only
 * further restrict the requested permissions, never broaden them. */
static int parse_stream_mode(const char *mode, int *flags, char normalized[3])
{
    if (!mode || !*mode) { errno = EINVAL; return -1; }
    bool plus = false, binary = false, exclusive = false;
    switch (*mode) {
        case 'r': *flags = O_RDONLY; break;
        case 'w': *flags = O_WRONLY | O_CREAT | O_TRUNC; break;
        case 'a': *flags = O_WRONLY | O_CREAT | O_APPEND; break;
        default: errno = EINVAL; return -1;
    }
    for (const char *p = mode + 1; *p; ++p) {
        if (*p == '+' && !plus) plus = true;
        else if (*p == 'b' && !binary) binary = true;
        else if (*p == 'x' && !exclusive && *mode == 'w') exclusive = true;
        else { errno = EINVAL; return -1; }
    }
    if (plus) *flags = (*flags & ~O_ACCMODE) | O_RDWR;
    if (exclusive) *flags |= O_EXCL;
    normalized[0] = *mode;
    normalized[1] = plus ? '+' : '\0';
    normalized[2] = '\0';
    return 0;
}

FILE *pginline_darwin_redirect_fopen(const char *path, const char *mode)
{
    char buffer[PATH_MAX], normalized[3];
    const char *absolute = resolve(path, buffer);
    int flags;
    if (!absolute || parse_stream_mode(mode, &flags, normalized) || !reserve(1))
        return NULL;
    int fd = flags & O_CREAT ? open(absolute, flags, 0666 & ~engine_mask) :
                               open(absolute, flags);
    if (fd < 0) return NULL;
    /* The descriptor belongs to the FILE once fdopen succeeds. */
    FILE *file = fdopen(fd, normalized);
    if (!file) {
        int error = errno;
        (void)close(fd);
        errno = error;
        return NULL;
    }
    ++counts.file_opens;
    record(OWN_FILE, (uintptr_t)file);
    return file;
}

FILE *pginline_darwin_redirect_freopen(const char *path, const char *mode, FILE *stream)
{
    /* Do not redirect host stdio; the upstream standalone logger and
     * pgl_freopen helpers are not consumer APIs. */
    if (stream == stdin || stream == stdout || stream == stderr) {
        ++counts.rejected_stdio;
        errno = EPERM;
        return NULL;
    }
    if (!owns_stream(stream)) { foreign(); return NULL; }
    char buffer[PATH_MAX], normalized[3];
    const char *absolute = resolve(path, buffer);
    int flags;
    if (!absolute || parse_stream_mode(mode, &flags, normalized)) return NULL;
    /* No creating freopen: libc would use the process-global umask.
     * The reviewed embedded paths do not require it. */
    if (flags & O_CREAT) { errno = ENOTSUP; return NULL; }
    /* POSIX freopen closes the old stream even on failure. Retire first,
     * then record the returned stream if reopening succeeded. */
    retire(lookup(OWN_FILE, (uintptr_t)stream));
    FILE *file = freopen(absolute, normalized, stream);
    if (file) record(OWN_FILE, (uintptr_t)file);
    return file;
}

DIR *pginline_darwin_redirect_opendir(const char *path)
{
    char buffer[PATH_MAX];
    const char *absolute = resolve(path, buffer);
    DIR *directory = absolute && reserve(1) ? opendir(absolute) : NULL;
    if (directory) { ++counts.directory_opens; record(OWN_DIR, (uintptr_t)directory); }
    return directory;
}

int pginline_darwin_redirect_rename(const char *from, const char *to)
{
    char a[PATH_MAX], b[PATH_MAX];
    const char *source = resolve(from, a);
    if (!source) return -1;
    const char *target = resolve(to, b);
    return target ? rename(source, target) : -1;
}

int pginline_darwin_redirect_symlink(const char *target, const char *path)
{
    /* A relative symlink target is interpreted relative to the new link's
     * directory, not cwd. Preserve the payload exactly. */
    char buffer[PATH_MAX];
    const char *absolute = resolve(path, buffer);
    return absolute ? symlink(target, absolute) : -1;
}

ssize_t pginline_darwin_redirect_readlink(const char *path, char *result, size_t size)
{
    char buffer[PATH_MAX];
    const char *absolute = resolve(path, buffer);
    return absolute ? readlink(absolute, result, size) : -1;
}

char *pginline_darwin_redirect_realpath(const char *path, char *result)
{
    char buffer[PATH_MAX];
    const char *absolute = resolve(path, buffer);
    return absolute ? realpath(absolute, result) : NULL;
}


/* File-table operations are routed at the external libc boundary. Never
 * enumerate or close arbitrary host descriptors, even on worker cleanup. */
int pginline_darwin_redirect_close(int fd)
{
    size_t i = lookup(OWN_FD, (uintptr_t)fd);
    if (i == SIZE_MAX) { foreign(); return -1; }
    /* Never retry close: another host thread may reuse the descriptor. */
    retire(i);
    return close(fd);
}

int pginline_darwin_redirect_fclose(FILE *stream)
{
    size_t i = lookup(OWN_FILE, (uintptr_t)stream);
    if (i == SIZE_MAX) { foreign(); return EOF; }
    retire(i);
    return fclose(stream);
}

int pginline_darwin_redirect_closedir(DIR *directory)
{
    size_t i = lookup(OWN_DIR, (uintptr_t)directory);
    if (i == SIZE_MAX) { foreign(); return -1; }
    retire(i);
    return closedir(directory);
}

struct dirent *pginline_darwin_redirect_readdir(DIR *directory)
{
    if (!owns_directory(directory)) { foreign(); return NULL; }
    return readdir(directory);
}

int pginline_darwin_redirect_dup(int fd)
{
    /* PG probes descriptor capacity by duplicating stdin. Duplicating
     * does not transfer ownership of the original descriptor. */
    if (!owns_fd(fd) && fd != STDIN_FILENO && fd != STDOUT_FILENO && fd != STDERR_FILENO) {
        foreign(); return -1;
    }
    if (!reserve(1)) return -1;
    return record_fd(dup(fd));
}

int pginline_darwin_redirect_dup2(int from, int to)
{
    /* No clobbering host descriptors, including stdout and stderr.
     * The standalone syslogger is not a supported embedded facility. */
    if (!owns_fd(from) || !owns_fd(to)) { foreign(); return -1; }
    return dup2(from, to);
}

int pginline_darwin_redirect_pipe(int fds[2])
{
    if (!reserve(2)) return -1;
    if (pipe(fds)) return -1;
    record_fd(fds[0]); record_fd(fds[1]);
    return 0;
}

int pginline_darwin_redirect_kqueue(void)
{
    return reserve(1) ? record_fd(kqueue()) : -1;
}

/* The embedded Port needs an owned readiness descriptor for libpq's
 * normal WaitEventSet. Only a local, unnamed socketpair is permitted.
 * It never carries PostgreSQL wire bytes, which travel via callbacks. */
int pginline_darwin_redirect_socketpair(int domain, int type, int protocol, int fds[2])
{
    if (!active || domain != AF_UNIX || type != SOCK_STREAM || protocol != 0) {
        ++counts.network_rejected;
        errno = EPERM;
        return -1;
    }
    if (!reserve(2)) return -1;
    if (socketpair(domain, type, protocol, fds)) return -1;
    record_fd(fds[0]);
    record_fd(fds[1]);
    ++counts.local_socketpairs;
    return 0;
}

int pginline_darwin_redirect_socket(int domain, int type, int protocol)
{
    (void)domain; (void)type; (void)protocol;
    ++counts.network_rejected;
    errno = EPERM; return -1;
}

int pginline_darwin_redirect_accept(int fd, struct sockaddr *address, socklen_t *length)
{
    (void)fd; (void)address; (void)length;
    ++counts.network_rejected;
    errno = EPERM; return -1;
}

/* Embedded Darwin selects file-backed DSM (mmap), not the global
 * POSIX shared-memory namespace. Never attach to or unlink a named
 * shared-memory object belonging to another engine or the host. */
int pginline_darwin_redirect_shm_open(const char *name, int flags, ...)
{
    (void)name; (void)flags;
    ++counts.denied_process_ops;
    errno = ENOTSUP;
    return -1;
}

int pginline_darwin_redirect_shm_unlink(const char *name)
{
    (void)name;
    ++counts.denied_process_ops;
    errno = EPERM;
    return -1;
}

int pginline_darwin_redirect_fcntl(int fd, int command, ...)
{
    if (!owns_fd(fd)) { foreign(); return -1; }
    /* The pinned real libc callers use F_SETFL for the private pipe;
     * allow only reviewed integer/no-argument commands. */
    switch (command) {
        case F_GETFD: case F_GETFL:
            return fcntl(fd, command);
        case F_SETFD: case F_SETFL: case F_DUPFD:
#ifdef F_DUPFD_CLOEXEC
        case F_DUPFD_CLOEXEC:
#endif
        {
            va_list args;
            va_start(args, command);
            int value = va_arg(args, int);
            va_end(args);
            if (command == F_SETFD || command == F_SETFL)
                return fcntl(fd, command, value);
            return reserve(1) ? record_fd(fcntl(fd, command, value)) : -1;
        }
        default: errno = ENOTSUP; return -1;
    }
}

int pginline_darwin_redirect_fflush(FILE *stream)
{
    /* fflush(NULL) would flush every stream owned by the host process.
     * Diagnostics may explicitly flush stderr/stdout. */
    if (!stream) return 0;
    if (!owns_stream(stream) && stream != stderr && stream != stdout) {
        foreign(); return EOF;
    }
    return fflush(stream);
}

int pginline_darwin_redirect_setvbuf(FILE *stream, char *buffer, int mode, size_t size)
{
    if (!owns_stream(stream)) { foreign(); return -1; }
    return setvbuf(stream, buffer, mode, size);
}


/* Do not register the engine latch for real process SIGURG. The private
 * owner flag and existing bounded latch polling supply wakeup semantics. */
int pginline_darwin_redirect_kevent(int fd, const struct kevent *changes,
                                    int nchanges, struct kevent *events,
                                    int nevents, const struct timespec *timeout)
{
    if (!owns_fd(fd)) { foreign(); return -1; }
    if (nchanges < 0 || nchanges > 2 || (nchanges && !changes)) {
        errno = EINVAL; return -1;
    }
    struct kevent translated[2];
    for (int i = 0; i < nchanges; ++i) {
        translated[i] = changes[i];
        if ((changes[i].filter == EVFILT_READ || changes[i].filter == EVFILT_WRITE) &&
            (changes[i].ident > INT_MAX || !owns_fd((int)changes[i].ident))) {
            foreign(); return -1;
        }
        if (changes[i].filter == EVFILT_USER) { errno = EPERM; return -1; }
        if (changes[i].filter == EVFILT_SIGNAL) {
            if (changes[i].ident != SIGURG) { errno = EPERM; return -1; }
            translated[i].filter = EVFILT_USER;
            translated[i].flags |= EV_CLEAR;
            translated[i].fflags = 0;
        }
    }
    int rc = kevent(fd, nchanges ? translated : NULL, nchanges, events, nevents, timeout);
    for (int i = 0; i < rc; ++i)
        if (events[i].filter == EVFILT_USER && events[i].ident == SIGURG)
            events[i].filter = EVFILT_SIGNAL;
    return rc;
}


mode_t pginline_darwin_redirect_umask(mode_t value)
{
    mode_t prior = engine_mask;
    if (!active) { errno = EPERM; return prior; }
    engine_mask = value & 0777;
    ++counts.umask_calls;
    return prior;
}

/* Only exact whole mappings created by this owner can be released.
 * No MAP_FIXED replacement, partial unmap, or mapping a foreign fd.
 * Darwin rounds lengths to its page size; store the exact requested
 * length so the matching native caller can release it unambiguously. */
void *pginline_darwin_redirect_mmap(void *address, size_t length, int prot,
                                  int flags, int fd, off_t offset)
{
    if (!active || !length) { errno = EINVAL; return MAP_FAILED; }
    if ((flags & MAP_FIXED) ||
#ifdef MAP_FIXED_NOREPLACE
        (flags & MAP_FIXED_NOREPLACE) ||
#endif
        ((flags & MAP_ANON) ? fd != -1 : !owns_fd(fd))) {
        ++counts.mapping_rejected;
        errno = EPERM;
        return MAP_FAILED;
    }
    if (!reserve(1)) return MAP_FAILED;
    void *p = mmap(address, length, prot, flags, fd, offset);
    if (p != MAP_FAILED) {
        record(OWN_MAP, (uintptr_t)p);
        owned[used-1].length = length;
        ++counts.mappings_opened;
    }
    return p;
}

int pginline_darwin_redirect_munmap(void *address, size_t length)
{
    size_t i = lookup(OWN_MAP, (uintptr_t)address);
    if (i == SIZE_MAX || owned[i].length != length) {
        ++counts.mapping_rejected;
        errno = EPERM;
        return -1;
    }
    if (munmap(address, length)) return -1;
    retire(i);
    return 0;
}

/* A standalone postmaster can create/reap children and create a new
 * session. None of these operations belongs to the embedded engine. */
pid_t pginline_darwin_redirect_fork(void)
{
    ++counts.denied_process_ops;
    errno = EPERM;
    return -1;
}
pid_t pginline_darwin_redirect_waitpid(pid_t pid, int *status, int options)
{
    (void)pid; (void)status; (void)options;
    ++counts.denied_process_ops;
    errno = ECHILD;
    return -1;
}
pid_t pginline_darwin_redirect_setsid(void)
{
    ++counts.denied_process_ops;
    errno = EPERM;
    return -1;
}
void pginline_darwin_redirect_srandom(unsigned int seed)
{
    (void)seed;
    /* Core uses pg_prng; the archive has no external random() caller.
     * Never reseed the host libc generator for a dormant postmaster. */
    ++counts.denied_process_ops;
}


/* Real archive fd/stream I/O references must also obey ownership, not
 * just open and close. FILE owns its underlying descriptor, so fstat
 * and other nondestructive descriptor access through fileno are valid.
 * No raw reads from caller stdin; explicit stdout/stderr diagnostics
 * remain supported. The registry does not own those streams. */
static bool owned_io_fd(int fd)
{
    if (!active || fd < 0) return false;
    if (owns_fd(fd)) return true;
    for (size_t i = 0; i < used; ++i) {
        if (owned[i].kind == OWN_FILE && fileno((FILE *)owned[i].value) == fd)
            return true;
        if (owned[i].kind == OWN_DIR && dirfd((DIR *)owned[i].value) == fd)
            return true;
    }
    return false;
}
static bool checked_fd(int fd)
{
    if (!owned_io_fd(fd)) { ++counts.io_rejected; return foreign(); }
    ++counts.io_calls;
    return true;
}
static bool diagnostic_fd(int fd)
{
    return active && fd >= 0 && (fd == fileno(stderr) || fd == fileno(stdout));
}
static bool checked_stream(FILE *stream, bool diagnostic)
{
    if (!active || (!owns_stream(stream) &&
                    !(diagnostic && (stream == stderr || stream == stdout)))) {
        ++counts.io_rejected;
        return foreign();
    }
    ++counts.io_calls;
    return true;
}

#define FD_IO(ret, name, decl, call) \
    ret pginline_darwin_redirect_##name decl { \
        return checked_fd(fd) ? name call : (ret)-1; \
    }
FD_IO(ssize_t, read, (int fd, void *buf, size_t n), (fd, buf, n))
FD_IO(ssize_t, pread, (int fd, void *buf, size_t n, off_t off), (fd, buf, n, off))
FD_IO(ssize_t, pwrite, (int fd, const void *buf, size_t n, off_t off), (fd, buf, n, off))
FD_IO(ssize_t, preadv, (int fd, const struct iovec *iov, int n, off_t off), (fd, iov, n, off))
FD_IO(ssize_t, pwritev, (int fd, const struct iovec *iov, int n, off_t off), (fd, iov, n, off))
FD_IO(off_t, lseek, (int fd, off_t off, int whence), (fd, off, whence))
FD_IO(int, fstat, (int fd, struct stat *info), (fd, info))
FD_IO(int, fsync, (int fd), (fd))
FD_IO(int, fdatasync, (int fd), (fd))
FD_IO(int, ftruncate, (int fd, off_t length), (fd, length))

ssize_t pginline_darwin_redirect_write(int fd, const void *buffer, size_t length)
{
    if (!diagnostic_fd(fd) && !checked_fd(fd)) return -1;
    return write(fd, buffer, length);
}
int pginline_darwin_redirect_isatty(int fd)
{
    if (active && (fd == fileno(stdin) || diagnostic_fd(fd))) return isatty(fd);
    return checked_fd(fd) ? isatty(fd) : 0;
}
int pginline_darwin_redirect_fileno(FILE *stream)
{
    if (active && stream == stdin) return fileno(stream);
    return checked_stream(stream, true) ? fileno(stream) : -1;
}
void pginline_darwin_redirect_backtrace_symbols_fd(void *const *frames, int n, int fd)
{
    if (diagnostic_fd(fd) || checked_fd(fd))
        backtrace_symbols_fd(frames, n, fd);
}
int pginline_darwin_redirect_poll(struct pollfd *fds, nfds_t n, int timeout)
{
    if (!active || (n && !fds)) { errno = EINVAL; return -1; }
    for (nfds_t i = 0; i < n; ++i)
        if (fds[i].fd >= 0 && !checked_fd(fds[i].fd)) return -1;
    return poll(fds, n, timeout);
}
int pginline_darwin_redirect_select(int n, fd_set *reads, fd_set *writes,
                                    fd_set *errors, struct timeval *timeout)
{
    if (!active || n < 0 || n > FD_SETSIZE) { errno = EINVAL; return -1; }
    for (int fd = 0; fd < n; ++fd)
        if (((reads && FD_ISSET(fd, reads)) || (writes && FD_ISSET(fd, writes)) ||
             (errors && FD_ISSET(fd, errors))) && !checked_fd(fd))
            return -1;
    return select(n, reads, writes, errors, timeout);
}

/* The embedded wire protocol uses the installed callbacks, not actual
 * sockets. Raw socket APIs are only in standalone/authentication/fallback
 * code. Deny them rather than allowing host/network side effects. */
#define DENY_NET(ret, name, decl, unused) \
    ret pginline_darwin_redirect_##name decl { \
        unused; ++counts.network_rejected; errno = EPERM; return (ret)-1; \
    }
DENY_NET(int, bind, (int fd, const struct sockaddr *addr, socklen_t len),
         (void)fd; (void)addr; (void)len)
DENY_NET(int, connect, (int fd, const struct sockaddr *addr, socklen_t len),
         (void)fd; (void)addr; (void)len)
DENY_NET(int, listen, (int fd, int backlog), (void)fd; (void)backlog)
DENY_NET(ssize_t, recv, (int fd, void *buf, size_t n, int flags),
         (void)fd; (void)buf; (void)n; (void)flags)
DENY_NET(ssize_t, send, (int fd, const void *buf, size_t n, int flags),
         (void)fd; (void)buf; (void)n; (void)flags)
DENY_NET(ssize_t, recvfrom, (int fd, void *buf, size_t n, int flags, struct sockaddr *addr, socklen_t *len),
         (void)fd; (void)buf; (void)n; (void)flags; (void)addr; (void)len)
DENY_NET(ssize_t, sendto, (int fd, const void *buf, size_t n, int flags, const struct sockaddr *addr, socklen_t len),
         (void)fd; (void)buf; (void)n; (void)flags; (void)addr; (void)len)
DENY_NET(int, getsockname, (int fd, struct sockaddr *addr, socklen_t *len),
         (void)fd; (void)addr; (void)len)
DENY_NET(int, getsockopt, (int fd, int level, int name, void *value, socklen_t *len),
         (void)fd; (void)level; (void)name; (void)value; (void)len)
DENY_NET(int, setsockopt, (int fd, int level, int name, const void *value, socklen_t len),
         (void)fd; (void)level; (void)name; (void)value; (void)len)
DENY_NET(int, getpeereid, (int fd, uid_t *uid, gid_t *gid),
         (void)fd; (void)uid; (void)gid)

#define STREAM_IO(ret, name, decl, call, diagnostic, failure) \
    ret pginline_darwin_redirect_##name decl { \
        return checked_stream(stream, diagnostic) ? name call : failure; \
    }
STREAM_IO(int, feof, (FILE *stream), (stream), false, 0)
STREAM_IO(int, ferror, (FILE *stream), (stream), false, 1)
STREAM_IO(int, fgetc, (FILE *stream), (stream), false, EOF)
STREAM_IO(int, getc, (FILE *stream), (stream), false, EOF)
STREAM_IO(char *, fgets, (char *buf, int n, FILE *stream), (buf, n, stream), false, NULL)
STREAM_IO(size_t, fread, (void *buf, size_t size, size_t n, FILE *stream), (buf, size, n, stream), false, 0)
STREAM_IO(int, fseek, (FILE *stream, long off, int whence), (stream, off, whence), false, -1)
STREAM_IO(int, fseeko, (FILE *stream, off_t off, int whence), (stream, off, whence), false, -1)
STREAM_IO(long, ftell, (FILE *stream), (stream), false, -1L)
STREAM_IO(int, fputc, (int c, FILE *stream), (c, stream), true, EOF)
STREAM_IO(int, fputs, (const char *str, FILE *stream), (str, stream), true, EOF)
STREAM_IO(size_t, fwrite, (const void *buf, size_t size, size_t n, FILE *stream), (buf, size, n, stream), true, 0)
void pginline_darwin_redirect_clearerr(FILE *stream)
{
    if (checked_stream(stream, false)) clearerr(stream);
}
int pginline_darwin_redirect_fprintf(FILE *stream, const char *format, ...)
{
    if (!checked_stream(stream, true)) return -1;
    va_list args;
    va_start(args, format);
    int rc = vfprintf(stream, format, args);
    va_end(args);
    return rc;
}
int pginline_darwin_redirect_fscanf(FILE *stream, const char *format, ...)
{
    if (!checked_stream(stream, false)) return EOF;
    va_list args;
    va_start(args, format);
    int rc = vfscanf(stream, format, args);
    va_end(args);
    return rc;
}


/* Darwin's system getaddrinfo can initialize process-lifetime network
 * caches/control sockets even for numeric addresses. The embedded server
 * does not use external network transport. Its reviewed HBA parsing and
 * address display need only numeric IPv4/IPv6, not DNS or service lookup.
 * All allocations in this result family are freed by our matching adapter.
 */
typedef struct {
    struct addrinfo info;
    struct sockaddr_storage address;
    char canonical[INET6_ADDRSTRLEN];
} numeric_address;

int pginline_darwin_redirect_getaddrinfo(const char *node, const char *service,
                                        const struct addrinfo *hints,
                                        struct addrinfo **result)
{
    if (!result) return EAI_FAIL;
    *result = NULL;
    if (!active) return EAI_FAIL;
    ++counts.address_calls;
    const int flags = hints ? hints->ai_flags : 0;
    int family = hints ? hints->ai_family : AF_UNSPEC;
    int type = hints ? hints->ai_socktype : 0;
    int protocol = hints ? hints->ai_protocol : 0;
    if (flags & ~(AI_NUMERICHOST | AI_NUMERICSERV | AI_CANONNAME | AI_PASSIVE))
        return EAI_BADFLAGS;
    if (family != AF_UNSPEC && family != AF_INET && family != AF_INET6)
        return EAI_FAMILY;
    if (type != 0 && type != SOCK_STREAM && type != SOCK_DGRAM)
        return EAI_SOCKTYPE;
    if ((protocol != 0 && protocol != IPPROTO_TCP && protocol != IPPROTO_UDP) ||
        (type == SOCK_STREAM && protocol == IPPROTO_UDP) ||
        (type == SOCK_DGRAM && protocol == IPPROTO_TCP))
        return EAI_SERVICE;
    unsigned port = 0;
    if (service) {
        if (!*service) return EAI_SERVICE;
        for (const char *p = service; *p; ++p) {
            if (*p < '0' || *p > '9') return EAI_SERVICE;
            port = port * 10u + (unsigned)(*p - '0');
            if (port > 65535u) return EAI_SERVICE;
        }
    }
    struct in_addr ipv4;
    struct in6_addr ipv6;
    if (node && *node) {
        if (family != AF_INET6 && inet_pton(AF_INET, node, &ipv4) == 1)
            family = AF_INET;
        else if (family != AF_INET && inet_pton(AF_INET6, node, &ipv6) == 1)
            family = AF_INET6;
        else {
            ++counts.address_rejected;
            return EAI_NONAME;
        }
    } else {
        /* No hostname/default lookup in the embedded contract. The
         * reviewed HBA parser always supplies a nonempty address. */
        ++counts.address_rejected;
        return EAI_NONAME;
    }
    numeric_address *value = calloc(1, sizeof(*value));
    if (!value) return EAI_MEMORY;
    value->info.ai_family = family;
    value->info.ai_flags = flags;
    value->info.ai_socktype = type;
    value->info.ai_protocol = protocol;
    value->info.ai_addr = (struct sockaddr *)&value->address;
    if (family == AF_INET) {
        struct sockaddr_in *a = (struct sockaddr_in *)&value->address;
        a->sin_len = sizeof(*a);
        a->sin_family = AF_INET;
        a->sin_addr = ipv4;
        a->sin_port = htons((uint16_t)port);
        value->info.ai_addrlen = sizeof(*a);
    } else {
        struct sockaddr_in6 *a = (struct sockaddr_in6 *)&value->address;
        a->sin6_len = sizeof(*a);
        a->sin6_family = AF_INET6;
        a->sin6_addr = ipv6;
        a->sin6_port = htons((uint16_t)port);
        value->info.ai_addrlen = sizeof(*a);
    }
    if (flags & AI_CANONNAME) {
        const void *addr = family == AF_INET ? (const void *)&ipv4 : (const void *)&ipv6;
        if (!inet_ntop(family, addr, value->canonical, sizeof(value->canonical))) {
            free(value);
            return EAI_FAIL;
        }
        value->info.ai_canonname = value->canonical;
    }
    *result = &value->info;
    return 0;
}

void pginline_darwin_redirect_freeaddrinfo(struct addrinfo *result)
{
    /* Only results from the private numeric resolver reach this entry. */
    while (result) {
        struct addrinfo *next = result->ai_next;
        free(result);
        result = next;
    }
}

int pginline_darwin_redirect_getnameinfo(const struct sockaddr *address,
                                        socklen_t address_len,
                                        char *host, socklen_t host_len,
                                        char *service, socklen_t service_len,
                                        int flags)
{
    if (!active || !address || address_len < sizeof(struct sockaddr))
        return EAI_FAIL;
    ++counts.address_calls;
    if (flags & ~(NI_NUMERICHOST | NI_NUMERICSERV | NI_NAMEREQD | NI_DGRAM | NI_NOFQDN))
        return EAI_BADFLAGS;
    if (host && (flags & NI_NAMEREQD) && !(flags & NI_NUMERICHOST)) {
        ++counts.address_rejected;
        return EAI_NONAME;
    }
    const void *numeric;
    uint16_t port;
    if (address->sa_family == AF_INET && address_len >= sizeof(struct sockaddr_in)) {
        const struct sockaddr_in *a = (const struct sockaddr_in *)address;
        numeric = &a->sin_addr;
        port = a->sin_port;
    } else if (address->sa_family == AF_INET6 && address_len >= sizeof(struct sockaddr_in6)) {
        const struct sockaddr_in6 *a = (const struct sockaddr_in6 *)address;
        numeric = &a->sin6_addr;
        port = a->sin6_port;
        /* Interface-name/scope resolution is not part of the private
         * numeric HBA address contract. Do not silently lose scope. */
        if (a->sin6_scope_id) return EAI_FAIL;
    } else return EAI_FAMILY;
    if (host && !inet_ntop(address->sa_family, numeric, host, host_len))
        return EAI_OVERFLOW;
    if (service) {
        int n = snprintf(service, service_len, "%u", (unsigned)ntohs(port));
        if (n < 0 || (size_t)n >= service_len) return EAI_OVERFLOW;
    }
    return 0;
}
