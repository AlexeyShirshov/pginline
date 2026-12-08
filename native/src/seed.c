/* The exact pinned PostgreSQL headers are intentional. A seed is generated
 * by the matching initdb at build time, never from a live/user cluster.
 * WAL record CRCs do not include WAL page headers. Only long header sysids,
 * control sysid/nonce and control CRC are rewritten on an unpublished copy.
 */
#define _GNU_SOURCE
#include "postgres.h"
#include "access/xlog_internal.h"
#include "catalog/catversion.h"
#include "catalog/pg_control.h"
#include "pginline.h"
#include "port/pg_crc32c.h"

#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <sys/random.h>
#include <sys/stat.h>
#include <unistd.h>

static int read_exact(int fd, void *data, size_t size)
{
    size_t offset = 0;
    while (offset < size) {
        ssize_t n = pread(fd, (char *)data + offset, size - offset, (off_t)offset);
        if (n < 0 && errno == EINTR) continue;
        if (n <= 0) { if (!n) errno = EIO; return -1; }
        offset += (size_t)n;
    }
    return 0;
}

static int write_exact(int fd, const void *data, size_t size)
{
    size_t offset = 0;
    while (offset < size) {
        ssize_t n = pwrite(fd, (const char *)data + offset, size - offset, (off_t)offset);
        if (n < 0 && errno == EINTR) continue;
        if (n <= 0) { if (!n) errno = EIO; return -1; }
        offset += (size_t)n;
    }
    return fsync(fd);
}

static int random_bytes(void *data, size_t size)
{
    size_t offset = 0;
    while (offset < size) {
        ssize_t n = getrandom((char *)data + offset, size - offset, 0);
        if (n < 0 && errno == EINTR) continue;
        if (n <= 0) { if (!n) errno = EIO; return -1; }
        offset += (size_t)n;
    }
    return 0;
}

static pg_crc32c control_crc(const ControlFileData *control)
{
    pg_crc32c crc;
    INIT_CRC32C(crc);
    COMP_CRC32C(crc, control, offsetof(ControlFileData, crc));
    FIN_CRC32C(crc);
    return crc;
}

static int wal_name(const char *name)
{
    return strlen(name) == 24 && strspn(name, "0123456789ABCDEF") == 24;
}

static int rewrite_wal(int wal_dir, const ControlFileData *control, uint64 new_id)
{
    DIR *entries = fdopendir(dup(wal_dir));
    if (!entries) return -1;
    XLogSegNo checkpoint_seg;
    XLByteToSeg(control->checkPoint, checkpoint_seg, control->xlog_seg_size);
    char checkpoint[MAXFNAMELEN];
    XLogFileName(checkpoint, control->checkPointCopy.ThisTimeLineID,
                 checkpoint_seg, control->xlog_seg_size);
    int found = 0, rc = -1;
    for (;;) {
        errno = 0;
        struct dirent *entry = readdir(entries);
        if (!entry) {
            if (errno == 0 && found) rc = 0;
            break;
        }
        const char *name = entry->d_name;
        if (!strcmp(name, ".") || !strcmp(name, "..") ||
            !strcmp(name, "archive_status") || !strcmp(name, "summaries"))
            continue;
        if (!wal_name(name)) { errno = EINVAL; break; }
        int fd = openat(wal_dir, name, O_RDWR | O_NOFOLLOW | O_CLOEXEC);
        if (fd < 0) break;
        struct stat st;
        XLogLongPageHeaderData header;
        int valid = fstat(fd, &st) == 0 && S_ISREG(st.st_mode) &&
                    st.st_size == (off_t)control->xlog_seg_size &&
                    read_exact(fd, &header, sizeof(header)) == 0;
        if (valid) {
            /* initdb may preallocate a completely zero first page. It has
             * no valid header and must not be manufactured into a WAL page. */
            XLogLongPageHeaderData zero;
            memset(&zero, 0, sizeof(zero));
            if (memcmp(&header, &zero, sizeof(header)) == 0) {
                valid = strcmp(name, checkpoint) != 0;
            } else {
                valid = header.std.xlp_magic == XLOG_PAGE_MAGIC &&
                    (header.std.xlp_info & XLP_LONG_HEADER) &&
                    header.xlp_sysid == control->system_identifier &&
                    header.xlp_seg_size == control->xlog_seg_size &&
                    header.xlp_xlog_blcksz == XLOG_BLCKSZ;
                if (valid) {
                    TimeLineID tli;
                    XLogSegNo segno;
                    XLogFromFileName(name, &tli, &segno, control->xlog_seg_size);
                    valid = header.std.xlp_tli == tli &&
                        header.std.xlp_pageaddr == segno * (uint64)control->xlog_seg_size;
                }
                if (valid) {
                    header.xlp_sysid = new_id;
                    valid = write_exact(fd, &header, sizeof(header)) == 0;
                    if (valid && !strcmp(name, checkpoint)) found = 1;
                }
            }
        }
        int saved = errno;
        close(fd);
        if (!valid) { errno = saved ? saved : EINVAL; break; }
    }
    int saved = errno;
    closedir(entries);
    if (rc != 0) errno = saved ? saved : EINVAL;
    return rc;
}

static int prepare_seed(const char *path, const char **stage)
{
    int root = -1, global = -1, wal = -1, fd = -1, rc = -1;
    struct stat st;
    ControlFileData control;
    uint64 id;
    *stage = "open private staging cluster";
    root = open(path, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
    if (root < 0) goto done;
    /* The managed bootstrap creates this marker in a private staging
     * directory. This is a contract guard, not a way to repair a database. */
    if (fstatat(root, ".pginline-seed-copy", &st, AT_SYMLINK_NOFOLLOW) != 0 ||
        !S_ISREG(st.st_mode)) { errno = EINVAL; goto done; }
    if (fstatat(root, "postmaster.pid", &st, AT_SYMLINK_NOFOLLOW) == 0 ||
        errno != ENOENT) { errno = EINVAL; goto done; }
    global = openat(root, "global", O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
    wal = openat(root, "pg_wal", O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
    if (global < 0 || wal < 0) goto done;
    *stage = "validate seed pg_control";
    fd = openat(global, "pg_control", O_RDWR | O_NOFOLLOW | O_CLOEXEC);
    if (fd < 0) goto done;
    if (fstat(fd, &st) != 0 || !S_ISREG(st.st_mode) ||
        st.st_size != PG_CONTROL_FILE_SIZE ||
        read_exact(fd, &control, sizeof(control)) != 0) goto done;
    if (control.pg_control_version != PG_CONTROL_VERSION ||
        control.catalog_version_no != CATALOG_VERSION_NO ||
        control.state != DB_SHUTDOWNED || control.minRecoveryPoint != 0 ||
        control.backupStartPoint != 0 || control.backupEndRequired ||
        control.blcksz != BLCKSZ || control.xlog_blcksz != XLOG_BLCKSZ ||
        !IsValidWalSegSize(control.xlog_seg_size) ||
        control.system_identifier == 0 ||
        !EQ_CRC32C(control.crc, control_crc(&control))) {
        errno = EINVAL; goto done;
    }
    *stage = "generate independent cluster identity";
    do {
        if (random_bytes(&id, sizeof(id)) != 0) goto done;
        id &= UINT64_C(0x7fffffffffffffff);
    } while (id == 0 || id == control.system_identifier);
    if (random_bytes(control.mock_authentication_nonce,
                     sizeof(control.mock_authentication_nonce)) != 0) goto done;
    *stage = "re-identify seed WAL headers";
    if (rewrite_wal(wal, &control, id) != 0) goto done;
    *stage = "write seed control identity and checksum";
    control.system_identifier = id;
    control.crc = control_crc(&control);
    if (write_exact(fd, &control, sizeof(control)) != 0) goto done;
    rc = 0;
done:
    {
        int saved = errno;
        if (fd >= 0) close(fd);
        if (wal >= 0) close(wal);
        if (global >= 0) close(global);
        if (root >= 0) close(root);
        errno = saved;
    }
    return rc;
}

PGINLINE_API int32_t PGINLINE_CALL pginline_prepare_seed(const char *path,
                                                       pginline_buffer *out)
{
    if (!out) return PGINLINE_INVALID_ARGUMENT;
    *out = (pginline_buffer){0};
    if (!path || path[0] != '/') return PGINLINE_INVALID_ARGUMENT;
    const char *stage = NULL;
    if (prepare_seed(path, &stage) == 0) return PGINLINE_OK;
    int saved = errno;
    char message[512];
    int length = snprintf(message, sizeof(message), "Cannot %s: %s", stage, strerror(saved));
    if (length > 0) {
        size_t n = (size_t)length < sizeof(message) ? (size_t)length : sizeof(message) - 1;
        out->data = malloc(n);
        if (out->data) { memcpy(out->data, message, n); out->length = n; }
    }
    return PGINLINE_SEED_FAILED;
}

PGINLINE_API int32_t PGINLINE_CALL pginline_sync_directory(const char *path)
{
    if (!path || path[0] != '/') return EINVAL;
    int fd = open(path, O_RDONLY | O_DIRECTORY | O_CLOEXEC);
    if (fd < 0) return errno;
    int rc;
    do { rc = fsync(fd); } while (rc != 0 && errno == EINTR);
    int saved = rc == 0 ? 0 : errno;
    if (close(fd) != 0 && !saved) saved = errno;
    return saved;
}
