/* Only external references in the private Mach-O PostgreSQL archive are
 * renamed to these functions. Ordinary host and libc calls are untouched.
 * This increment isolates pathname resolution; it is not an access sandbox
 * or complete signal, memory or dynamic-loader isolation.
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
#include <sys/mman.h>

static _Thread_local char cwd[PATH_MAX];
static _Thread_local bool active;
static _Thread_local pginline_darwin_path_counts counts;
typedef enum { OWN_FD, OWN_FILE, OWN_DIR } resource_kind;
typedef struct { resource_kind kind; uintptr_t value; } resource;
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
    owned[used++] = (resource){kind, value};
    ++counts.resources_opened;
}

static void retire(size_t i)
{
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
PATH1(mkdir, (const char *path, mode_t mode), (absolute, mode))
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
        fd = open(absolute, flags, mode);
    } else {
        fd = open(absolute, flags);
    }
    if (fd >= 0) ++counts.file_opens;
    return record_fd(fd);
}

FILE *pginline_darwin_redirect_fopen(const char *path, const char *mode)
{
    char buffer[PATH_MAX];
    const char *absolute = resolve(path, buffer);
    FILE *file = absolute && reserve(1) ? fopen(absolute, mode) : NULL;
    if (file) { ++counts.file_opens; record(OWN_FILE, (uintptr_t)file); }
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
    char buffer[PATH_MAX];
    const char *absolute = resolve(path, buffer);
    if (!absolute) return NULL;
    /* POSIX freopen closes the old stream even on failure. Retire first,
     * then record the returned stream if reopening succeeded. */
    retire(lookup(OWN_FILE, (uintptr_t)stream));
    FILE *file = freopen(absolute, mode, stream);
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

int pginline_darwin_redirect_socket(int domain, int type, int protocol)
{
    return reserve(1) ? record_fd(socket(domain, type, protocol)) : -1;
}

int pginline_darwin_redirect_accept(int fd, struct sockaddr *address, socklen_t *length)
{
    if (!owns_fd(fd)) { foreign(); return -1; }
    return reserve(1) ? record_fd(accept(fd, address, length)) : -1;
}

int pginline_darwin_redirect_shm_open(const char *name, int flags, ...)
{
    if (!reserve(1)) return -1;
    if (flags & O_CREAT) {
        va_list args;
        va_start(args, flags);
        mode_t mode = (mode_t)va_arg(args, int);
        va_end(args);
        return record_fd(shm_open(name, flags, mode));
    }
    return record_fd(shm_open(name, flags));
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
