/* Only external references in the private Mach-O PostgreSQL archive are
 * renamed to these functions. Ordinary host and libc calls are untouched.
 * This increment isolates pathname resolution; it is not an access sandbox
 * or complete file descriptor, signal or dynamic-loader isolation.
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

static _Thread_local char cwd[PATH_MAX];
static _Thread_local bool active;
static _Thread_local pginline_darwin_path_counts counts;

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
    if (out) *out = counts;
    memset(&counts, 0, sizeof(counts));
    cwd[0] = 0;
    active = false;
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
    if (!absolute) return -1;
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
    return fd;
}

FILE *pginline_darwin_redirect_fopen(const char *path, const char *mode)
{
    char buffer[PATH_MAX];
    const char *absolute = resolve(path, buffer);
    FILE *file = absolute ? fopen(absolute, mode) : NULL;
    if (file) ++counts.file_opens;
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
    char buffer[PATH_MAX];
    const char *absolute = resolve(path, buffer);
    return absolute ? freopen(absolute, mode, stream) : NULL;
}

DIR *pginline_darwin_redirect_opendir(const char *path)
{
    char buffer[PATH_MAX];
    const char *absolute = resolve(path, buffer);
    DIR *directory = absolute ? opendir(absolute) : NULL;
    if (directory) ++counts.directory_opens;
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
