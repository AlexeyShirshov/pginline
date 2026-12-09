/* Executed as an actual native Windows process. This tests the new
 * filesystem/seed components, not the unfinished PostgreSQL DLL port. */
#include "win_files.h"
#include "seed_windows.h"
#include <errno.h>
#include <fcntl.h>
#include <io.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <process.h>

/* The pinned build compiles frontend libpgcommon/libpgport with
 * -Dexit=pgl_exit as well. This standalone test executable deliberately
 * does not link the backend or its process-exit trampoline. Any fatal
 * frontend exit must fail this test, never report a successful probe.
 * This symbol is test-only and is not included in the provider DLL. */
_Noreturn void pgl_exit(int status)
{
    fprintf(stderr, "FAIL: PostgreSQL frontend requested exit(%d)\n", status);
    ExitProcess(status == 0 ? 1u : (UINT)status);
}

static void check(bool result, const char *description)
{
    if (!result) {
        fprintf(stderr, "FAIL: %s (Win32 %lu, errno %d)\n",
            description, (unsigned long)GetLastError(), errno);
        ExitProcess(1);
    }
}

static char *utf8(const wchar_t *path)
{
    int n = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, path, -1, NULL, 0, NULL, NULL);
    check(n > 0, "measure UTF-8 argument");
    char *result = malloc((size_t)n);
    check(result != NULL, "allocate UTF-8 argument");
    check(WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, path, -1, result, n, NULL, NULL) == n,
          "convert UTF-8 argument");
    return result;
}

typedef struct probe {
    char *engine_directory;
    HANDLE host_handle;
    int host_fd;
    HANDLE ready, resume;
    pginline_win_files *foreign;
} probe;

static unsigned __stdcall worker(void *context)
{
    probe *p = context;
    pginline_win_files files;
    check(pginline_win_path(p->foreign, ".") == NULL, "foreign-thread scope was accepted");
    check(pginline_win_files_init(&files, p->engine_directory), "initialize private cwd");
    check(pginline_win_chdir(&files, "nested"), "change private cwd");
    char *before = pginline_win_getcwd(&files);
    check(before && strstr(before, "nested"), "read private cwd");
    char *normalized = pginline_win_absolute_utf8(&files,"../nested/./child/../.");
    check(normalized && !strcmp(normalized,before), "normalize absolute UTF-8 path without host cwd");
    free(normalized);
    check(pginline_win_path(&files,"trailing-dot.") == NULL &&
          pginline_win_path(&files,"trailing-space ") == NULL,
          "ambiguous extended path component accepted");
    /* The OS prefix must not leak into PostgreSQL's path bookkeeping. */
    wchar_t *extended = pginline_win_path(&files,"../nested/.");
    check(extended && !wcsncmp(extended,L"\\\\?\\",4),
          "extended filesystem path missing");
    free(extended);
    puts("PASS: windows-path-normalization");
    check(!pginline_win_close(&files, p->host_handle), "closed foreign host handle");
    check(pginline_win_close_fd(&files, p->host_fd) == -1, "closed foreign host descriptor");
    check(pginline_win_dup_fd(&files, p->host_fd) == -1, "duplicated foreign host descriptor");
    char bad;
    check(!pginline_win_read_at(&files, p->host_handle, 0, &bad, 1), "read foreign host handle");
    const char *invalid[] = {"C:relative", "\\rooted", "\\\\?\\C:\\device", "\\\\.\\NUL", "a:stream", "\xc0\xaf"};
    for (size_t i = 0; i < sizeof(invalid)/sizeof(invalid[0]); ++i)
        check(pginline_win_path(&files, invalid[i]) == NULL, "ambiguous or invalid path was accepted");

    const char filename[] = "unicode-\xd0\x9f\xd1\x80\xd0\xb8\xd0\xb2\xd0\xb5\xd1\x82-\xe6\x97\xa5\xe6\x9c\xac.bin";
    HANDLE owned = pginline_win_open(&files, filename, GENERIC_READ | GENERIC_WRITE, 0, CREATE_NEW, false);
    check(owned != INVALID_HANDLE_VALUE, "open UTF-8 engine file with Win32 handle");
    const char message[] = "engine-only";
    check(pginline_win_write_at(&files, owned, 0, message, sizeof(message)), "write engine file");
    check(pginline_win_flush(&files, owned), "flush engine file");
    char readback[sizeof(message)];
    check(pginline_win_read_at(&files, owned, 0, readback, sizeof(readback)) &&
          !memcmp(message, readback, sizeof(message)), "read engine file");
    uint64_t size = 0;
    check(pginline_win_size(&files, owned, &size) && size == sizeof(message), "engine file size");
    check(pginline_win_close(&files, owned), "close owned handle");
    check(!pginline_win_close(&files, owned), "duplicate handle close");
    int fd = pginline_win_open_fd(&files, "engine-fd.bin", _O_CREAT | _O_EXCL | _O_RDWR | _O_BINARY,
                                 _S_IREAD | _S_IWRITE);
    check(fd >= 0 && pginline_win_owns_fd(&files, fd), "tracked CRT open");
    check(_write(fd, message, sizeof(message)) == (int)sizeof(message), "write owned CRT fd");
    int duplicate = pginline_win_dup_fd(&files, fd);
    check(duplicate >= 0 && duplicate != fd, "duplicate owned CRT fd");
    check(pginline_win_close_fd(&files, fd) == 0, "close owned CRT fd");
    check(!pginline_win_owns_fd(&files, fd), "closed CRT fd remains owned");

    check(SetEvent(p->ready), "signal host");
    check(WaitForSingleObject(p->resume, 15000) == WAIT_OBJECT_0, "wait for host cwd change");
    char *after = pginline_win_getcwd(&files);
    check(after && !strcmp(before, after), "host cwd change affected engine");
    free(before); free(after);
    HANDLE pending = pginline_win_open(&files, "after-host-cwd-change.txt", GENERIC_WRITE,
        0, CREATE_NEW, false);
    check(pending != INVALID_HANDLE_VALUE, "relative engine I/O after host cwd change");
    check(pginline_win_write_at(&files, pending, 0, message, sizeof(message)), "write after host cwd change");
    check(pginline_win_files_release(&files), "release scope and its remaining resources");
    check(files.handle_count == 0 && files.fd_count == 0, "scope ownership not cleared");
    DWORD flags;
    check(!GetHandleInformation(pending, &flags), "engine handle retained after cleanup");
    return 0;
}

static void file_probe(const wchar_t *engine, const wchar_t *other_host)
{
    wchar_t cwd[32768], current[32768];
    check(GetCurrentDirectoryW(32768, cwd) > 0, "capture host cwd");
    char *host_dir = utf8(cwd);
    pginline_win_files foreign;
    check(pginline_win_files_init(&foreign, host_dir), "initialize host-side test context");
    free(host_dir);
    HANDLE host_handle = CreateFileW(L"host-handle.bin", GENERIC_READ | GENERIC_WRITE,
        0, NULL, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, NULL);
    check(host_handle != INVALID_HANDLE_VALUE, "create host handle");
    int host_fd = _wopen(L"host-fd.bin", _O_CREAT | _O_EXCL | _O_RDWR | _O_BINARY,
                         _S_IREAD | _S_IWRITE);
    check(host_fd >= 0, "create host fd");
    probe p = {utf8(engine), host_handle, host_fd,
        CreateEventW(NULL, TRUE, FALSE, NULL), CreateEventW(NULL, TRUE, FALSE, NULL), &foreign};
    check(p.ready && p.resume, "create synchronization events");
    HANDLE thread = (HANDLE)_beginthreadex(NULL, 0, worker, &p, 0, NULL);
    check(thread != NULL, "create native worker");
    check(WaitForSingleObject(p.ready, 15000) == WAIT_OBJECT_0, "worker ready");
    check(GetCurrentDirectoryW(32768, current) > 0 && !wcscmp(current, cwd),
        "worker changed process cwd");
    DWORD n;
    check(WriteFile(host_handle, "host", 4, &n, NULL) && n == 4, "host handle invalidated");
    check(_write(host_fd, "host", 4) == 4, "host descriptor invalidated");
    /* Deliberate host change during worker activity, NOT a provider fallback. */
    check(SetCurrentDirectoryW(other_host), "host changes its own cwd");
    check(SetEvent(p.resume), "resume worker");
    check(WaitForSingleObject(thread, 15000) == WAIT_OBJECT_0, "worker finished");
    DWORD code;
    check(GetExitCodeThread(thread, &code) && code == 0, "worker succeeded");
    check(GetCurrentDirectoryW(32768, current) > 0 && !_wcsicmp(current, other_host),
        "worker overwrote changed host cwd");
    check(WriteFile(host_handle, "!", 1, &n, NULL) && n == 1, "host handle lost at worker cleanup");
    check(_write(host_fd, "!", 1) == 1, "host fd lost at worker cleanup");
    check(SetCurrentDirectoryW(cwd), "restore test host cwd");
    check(CloseHandle(host_handle) && _close(host_fd) == 0, "close host resources");
    check(CloseHandle(thread) && CloseHandle(p.ready) && CloseHandle(p.resume), "close synchronization handles");
    check(pginline_win_files_release(&foreign), "release test host context");
    free(p.engine_directory);
    puts("PASS: windows-private-cwd");
    puts("PASS: windows-owned-file-resources");
    puts("PASS: windows-utf8-paths");
}

int wmain(int argc, wchar_t **argv)
{
    if (argc == 4 && !wcscmp(argv[1], L"--files")) {
        file_probe(argv[2], argv[3]);
        return 0;
    }
    if (argc == 3 && (!wcscmp(argv[1], L"--prepare") || !wcscmp(argv[1], L"--expect-rejected"))) {
        char *path = utf8(argv[2]);
        const char *stage = NULL;
        bool ok = pginline_win_prepare_seed(path, &stage);
        DWORD error = GetLastError();
        free(path);
        if (!wcscmp(argv[1], L"--expect-rejected")) {
            check(!ok, "invalid seed accepted");
            printf("PASS: windows-seed-rejected (%s, %lu)\n", stage, (unsigned long)error);
        } else {
            if (!ok) {
                fprintf(stderr, "Seed failure at %s: %lu\n", stage, (unsigned long)error);
                return 1;
            }
            puts("PASS: windows-seed-prepared");
        }
        return 0;
    }
    fprintf(stderr, "Usage: port_smoke --files engine-dir other-host-dir | --prepare seed | --expect-rejected seed\n");
    return 2;
}
