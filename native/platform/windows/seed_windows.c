/* Windows implementation of the same seed format checks as seed.c.
 * Compile against the exact configured PostgreSQL headers and common/port
 * libraries. No PostgreSQL global cwd, CRT state, or host handles are used. */
#include "postgres_fe.h"
#include "../../src/seed_format.h"
#include "win_files.h"
#include "seed_windows.h"
#include <bcrypt.h>
#include <limits.h>

static bool random_bytes(void *data, size_t size)
{
    if (size > ULONG_MAX ||
        BCryptGenRandom(NULL, data, (ULONG)size, BCRYPT_USE_SYSTEM_PREFERRED_RNG) != 0) {
        SetLastError(ERROR_GEN_FAILURE);
        return false;
    }
    return true;
}

static bool invalid_data(void)
{
    SetLastError(ERROR_INVALID_DATA);
    return false;
}

static bool rewrite_wal(pginline_win_files *files, const ControlFileData *control, uint64 id)
{
    char checkpoint[MAXFNAMELEN];
    seed_checkpoint_name(control, checkpoint);
    wchar_t *directory = pginline_win_path(files, "pg_wal");
    if (!directory) return false;
    size_t n = wcslen(directory);
    if (n + 3 > 32767) { free(directory); SetLastError(ERROR_FILENAME_EXCED_RANGE); return false; }
    wchar_t *pattern = realloc(directory, (n + 3) * sizeof(*pattern));
    if (!pattern) { free(directory); SetLastError(ERROR_NOT_ENOUGH_MEMORY); return false; }
    pattern[n] = L'\\'; pattern[n+1] = L'*'; pattern[n+2] = 0;
    WIN32_FIND_DATAW entry;
    HANDLE search = FindFirstFileW(pattern, &entry);
    DWORD error = GetLastError();
    free(pattern);
    if (search == INVALID_HANDLE_VALUE) { SetLastError(error); return false; }
    bool found = false, ok = true;
    do {
        const wchar_t *name = entry.cFileName;
        if (!wcscmp(name, L".") || !wcscmp(name, L"..")) continue;
        if (!wcscmp(name, L"archive_status") || !wcscmp(name, L"summaries")) {
            if (!(entry.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) ||
                (entry.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT)) {
                ok = false; error = ERROR_INVALID_DATA; break;
            }
            continue;
        }
        if (wcslen(name) != 24 || (entry.dwFileAttributes &
            (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT))) {
            ok = false; error = ERROR_INVALID_DATA; break;
        }
        char ascii[25];
        bool ascii_ok = true;
        for (size_t i = 0; i < 24; ++i) {
            if (name[i] > 127) { ascii_ok = false; break; }
            ascii[i] = (char)name[i];
        }
        ascii[24] = 0;
        if (!ascii_ok || !seed_wal_name(ascii)) {
            ok = false; error = ERROR_INVALID_DATA; break;
        }
        char path[32];
        memcpy(path, "pg_wal/", 7); memcpy(path + 7, ascii, sizeof(ascii));
        HANDLE wal = pginline_win_open(files, path, GENERIC_READ | GENERIC_WRITE,
            0, OPEN_EXISTING, false);
        if (wal == INVALID_HANDLE_VALUE) { ok = false; error = GetLastError(); break; }
        uint64_t size = 0;
        XLogLongPageHeaderData header;
        bool write_header = false;
        ok = pginline_win_size(files, wal, &size);
        if (ok && size != (uint64_t)control->xlog_seg_size) ok = invalid_data();
        if (ok) ok = pginline_win_read_at(files, wal, 0, &header, sizeof(header));
        if (ok && !seed_rewrite_header(&header, control, ascii, checkpoint, id, &write_header))
            ok = invalid_data();
        if (ok && write_header) {
            ok = pginline_win_write_at(files, wal, 0, &header, sizeof(header)) &&
                 pginline_win_flush(files, wal);
            if (ok && !strcmp(ascii, checkpoint)) found = true;
        }
        error = GetLastError();
        if (!pginline_win_close(files, wal) && ok) { ok = false; error = GetLastError(); }
        if (!ok) break;
    } while (FindNextFileW(search, &entry));
    if (ok) {
        error = GetLastError();
        ok = error == ERROR_NO_MORE_FILES && found;
        if (!ok && error == ERROR_NO_MORE_FILES) error = ERROR_INVALID_DATA;
    }
    if (!FindClose(search) && ok) { ok = false; error = GetLastError(); }
    if (!ok) SetLastError(error);
    return ok;
}

bool pginline_win_prepare_seed(const char *path, const char **stage)
{
    pginline_win_files files;
    *stage = "open private staging cluster";
    if (!pginline_win_files_init(&files, path)) return false;
    bool ok = false;
    DWORD error = ERROR_SUCCESS;
    const DWORD dir_share = FILE_SHARE_READ | FILE_SHARE_WRITE;
    /* Hold these actual directory handles without FILE_SHARE_DELETE until
     * completion. Reject final-component reparse points. The caller must own
     * the staging tree; this is not protection against arbitrary hostile
     * mutation of an ancestor directory. */
    HANDLE root = pginline_win_open(&files, ".", FILE_READ_ATTRIBUTES, dir_share, OPEN_EXISTING, true);
    if (root == INVALID_HANDLE_VALUE) goto done;
    HANDLE marker = pginline_win_open(&files, ".pginline-seed-copy", GENERIC_READ, FILE_SHARE_READ, OPEN_EXISTING, false);
    if (marker == INVALID_HANDLE_VALUE) goto done;
    wchar_t *pid_path = pginline_win_path(&files, "postmaster.pid");
    if (!pid_path) goto done;
    DWORD attrs = GetFileAttributesW(pid_path);
    DWORD pid_error = GetLastError();
    free(pid_path);
    if (attrs != INVALID_FILE_ATTRIBUTES || pid_error != ERROR_FILE_NOT_FOUND) {
        SetLastError(ERROR_INVALID_DATA); goto done;
    }
    HANDLE global = pginline_win_open(&files, "global", FILE_READ_ATTRIBUTES, dir_share, OPEN_EXISTING, true);
    if (global == INVALID_HANDLE_VALUE) goto done;
    HANDLE wal = pginline_win_open(&files, "pg_wal", FILE_READ_ATTRIBUTES, dir_share, OPEN_EXISTING, true);
    if (wal == INVALID_HANDLE_VALUE) goto done;
    *stage = "validate seed pg_control";
    HANDLE control_file = pginline_win_open(&files, "global/pg_control", GENERIC_READ | GENERIC_WRITE, 0, OPEN_EXISTING, false);
    if (control_file == INVALID_HANDLE_VALUE) goto done;
    ControlFileData control;
    uint64_t size;
    if (!pginline_win_size(&files, control_file, &size)) goto done;
    if (size != PG_CONTROL_FILE_SIZE) { invalid_data(); goto done; }
    if (!pginline_win_read_at(&files, control_file, 0, &control, sizeof(control))) goto done;
    if (!seed_control_valid(&control)) { invalid_data(); goto done; }
    *stage = "generate independent cluster identity";
    uint64 id;
    do {
        if (!random_bytes(&id, sizeof(id))) goto done;
        id &= UINT64_C(0x7fffffffffffffff);
    } while (!id || id == control.system_identifier);
    if (!random_bytes(control.mock_authentication_nonce, sizeof(control.mock_authentication_nonce))) goto done;
    *stage = "re-identify seed WAL headers";
    if (!rewrite_wal(&files, &control, id)) goto done;
    *stage = "write seed control identity and checksum";
    control.system_identifier = id;
    control.crc = seed_control_crc(&control);
    if (!pginline_win_write_at(&files, control_file, 0, &control, sizeof(control)) ||
        !pginline_win_flush(&files, control_file)) goto done;
    ok = true;
done:
    error = GetLastError();
    if (!pginline_win_files_release(&files) && ok) { ok = false; error = GetLastError(); }
    if (!ok) SetLastError(error);
    return ok;
}
