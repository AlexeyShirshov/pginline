/* Disposable Windows port feasibility probe. Uses real pinned PostgreSQL
 * source through the upstream native archive, not the public PgInline ABI.
 * Apart from the private pathname scope, the upstream backend still changes
 * process-global state; this executable
 * must NEVER be loaded into a consumer process. initdb is run by the test
 * setup, not by this host. No managed-runtime/isolation claim follows.
 */
#include "pglite_native.h"
#include "win_engine_paths.h"
#include <winsock2.h>
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <process.h>
#include <io.h>
#include <fcntl.h>
#include <dirent.h>
#include <errno.h>
#include <locale.h>

#define CAP (1024u * 1024u)
static unsigned char input[CAP], output[CAP];
static size_t input_size, input_offset, output_size;
static int overflow;
static wchar_t host_cwd[32768];
static HANDLE host_stop, host_started;
static volatile LONG host_bad, host_reads;
static HANDLE host_file = INVALID_HANDLE_VALUE;
static int host_fd = -1;
static FILE *host_stream;
static DIR *host_directory;
static char *host_locale;
static HANDLE host_event;
static UINT host_error_mode;
static LPTOP_LEVEL_EXCEPTION_FILTER host_filter;
extern char *pginline_redirect_getenv(const char *);
extern int pgwin32_setenv(const char *, const char *, int);
extern int pgwin32_unsetenv(const char *);
extern int pgwin32_putenv(const char *);
extern BOOL WINAPI pginline_redirect_CloseHandle(HANDLE);
extern int pginline_redirect_close(int);
extern FILE *pginline_redirect__fdopen(int, const char *);
extern int pginline_redirect_fclose(FILE *);
extern int pginline_redirect_closedir(DIR *);
extern bool pginline_win_signals_shutdown(void);
extern BOOL WINAPI pginline_redirect_TerminateProcess(HANDLE, UINT);
extern HANDLE WINAPI pginline_redirect_CreateFileMappingA(HANDLE,LPSECURITY_ATTRIBUTES,DWORD,DWORD,DWORD,LPCSTR);
extern LPVOID WINAPI pginline_redirect_MapViewOfFileEx(HANDLE,DWORD,DWORD,DWORD,SIZE_T,LPVOID);
extern BOOL WINAPI pginline_redirect_UnmapViewOfFile(LPCVOID);
extern LPVOID WINAPI pginline_redirect_VirtualAlloc(LPVOID,SIZE_T,DWORD,DWORD);
extern BOOL WINAPI pginline_redirect_VirtualFree(LPVOID,SIZE_T,DWORD);

extern char my_exec_path[];
extern volatile bool send_ready_for_query;
extern volatile bool ignore_till_sync;

static void require(bool value, const char *description)
{
    if (!value) {
        fprintf(stderr, "FAIL: %s\n", description);
        ExitProcess(1);
    }
}

/* Host I/O stays outside the rewritten archive. Check continuously from a
 * separate thread, including startup and shutdown, and at each SQL boundary. */
static LONG WINAPI sentinel_filter(EXCEPTION_POINTERS *info)
{
    (void)info; return EXCEPTION_CONTINUE_SEARCH;
}

static bool host_intact(void)
{
    wchar_t cwd[32768];
    DWORD n = GetCurrentDirectoryW(32768, cwd);
    if (!n || n >= 32768 || _wcsicmp(cwd, host_cwd)) return false;
    HANDLE file = CreateFileW(L"host-relative.txt", GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE, NULL, OPEN_EXISTING, 0, NULL);
    if (file == INVALID_HANDLE_VALUE) return false;
    char value = 0;
    DWORD read = 0;
    bool ok = ReadFile(file, &value, 1, &read, NULL) && read == 1 && value == 'H';
    CloseHandle(file);
    if (ok && host_file != INVALID_HANDLE_VALUE) {
        DWORD flags;
        ok = GetHandleInformation(host_file, &flags) &&
            _get_osfhandle(host_fd) != -1 && host_stream && _fileno(host_stream) >= 0;
    }
    char variable[128];
    const char *crt_user = getenv("PGUSER");
    if (host_locale)
        ok = ok && GetErrorMode() == host_error_mode &&
            (!host_event || WaitForSingleObject(host_event,0) == WAIT_TIMEOUT) && crt_user && !strcmp(crt_user, "pginline-host-user") &&
            GetEnvironmentVariableA("PGUSER", variable, sizeof(variable)) > 0 &&
            !strcmp(variable, "pginline-host-user");
    return ok;
}
static unsigned __stdcall host_monitor(void *unused)
{
    (void)unused;
    do {
        const char *locale = setlocale(LC_CTYPE, NULL);
        if (!host_intact() || !locale || strcmp(locale, host_locale))
            InterlockedExchange(&host_bad, 1);
        InterlockedIncrement(&host_reads);
        SetEvent(host_started);
    } while (WaitForSingleObject(host_stop, 1) == WAIT_TIMEOUT);
    return 0;
}

static void put32(unsigned char *p, uint32_t v)
{
    p[0] = (unsigned char)(v >> 24);
    p[1] = (unsigned char)(v >> 16);
    p[2] = (unsigned char)(v >> 8);
    p[3] = (unsigned char)v;
}

static uint32_t get32(const unsigned char *p)
{
    return ((uint32_t)p[0] << 24) | ((uint32_t)p[1] << 16) |
        ((uint32_t)p[2] << 8) | p[3];
}

static ssize_t receive(void *buffer, size_t count)
{
    size_t n = input_size - input_offset;
    if (n > count) n = count;
    memcpy(buffer, input + input_offset, n);
    input_offset += n;
    return (ssize_t)n;
}

static ssize_t send_output(void *buffer, size_t count)
{
    if (count > sizeof(output) - output_size) {
        overflow = 1;
        return -1;
    }
    memcpy(output + output_size, buffer, count);
    output_size += count;
    return (ssize_t)count;
}

static void reset(size_t n)
{
    input_offset = output_size = 0;
    input_size = n;
    overflow = 0;
}

/* Return terminal protocol evidence, check full frame boundaries, and
 * extract exactly one scalar if the SQL test expects one. */
static const char *expected_error;
static bool response(bool startup, const char *scalar)
{
    size_t pos = 0;
    bool authentication = false, completed = false, ready = false, matched_error = false;
    unsigned rows = 0;
    if (overflow) return false;
    while (pos < output_size) {
        if (ready || output_size - pos < 5) return false;
        uint32_t len = get32(output + pos + 1);
        if (len < 4 || len > output_size - pos - 1) return false;
        const unsigned char *body = output + pos + 5;
        size_t body_len = len - 4;
        switch (output[pos]) {
            case 'R':
                authentication = true;
                break;
            case 'E':
                if (expected_error) {
                    size_t offset = 0;
                    while (offset < body_len && body[offset]) {
                        unsigned char code = body[offset++];
                        const unsigned char *terminator = memchr(body + offset, 0, body_len - offset);
                        if (!terminator) return false;
                        size_t n = (size_t)(terminator - (body + offset));
                        if (code == 'C' && n == strlen(expected_error) &&
                            !memcmp(body + offset, expected_error,n)) matched_error = true;
                        offset += n + 1;
                    }
                    if (!matched_error) return false;
                    break;
                }
                fprintf(stderr, "PostgreSQL ErrorResponse:");
                for (size_t i = 0; i < body_len; ++i)
                    fputc(body[i] ? body[i] : ' ', stderr);
                fputc('\n', stderr);
                return false;
            case 'D':
                ++rows;
                if (!scalar || body_len < 6 || body[0] || body[1] != 1)
                    return false;
                uint32_t field_len = get32(body + 2);
                if (field_len != strlen(scalar) || body_len != 6u + field_len ||
                    memcmp(body + 6, scalar, field_len))
                    return false;
                break;
            case 'C':
                completed = true;
                break;
            case 'Z':
                if (body_len != 1 || body[0] != 'I') return false;
                ready = true;
                break;
        }
        pos += 1u + len;
    }
    return ready && (expected_error ? matched_error : (startup ? authentication : completed)) &&
        rows == (scalar ? 1u : 0u);
}

static int startup_call(int argc, char **argv)
{
    if (pgl_native_call(pgl_backend_main, argc, argv) != 99) return 1;
    pgl_startPGlite();
    static const char parameters[] =
        "user\0postgres\0database\0postgres\0client_encoding\0UTF8\0";
    reset(8 + sizeof(parameters));
    put32(input, (uint32_t)input_size);
    put32(input + 4, 196608u);
    memcpy(input + 8, parameters, sizeof(parameters));
    if (ProcessStartupPacket(pgl_getMyProcPort(), true, true) != 0) return 2;
    pgl_sendConnData();
    pgl_pq_flush();
    return response(true, NULL) ? 0 : 3;
}

static int pump_call(int closing, char **unused)
{
    (void)unused;
    unsigned loops = 0;
    while (input_offset < input_size || pq_buffer_remaining_data() > 0) {
        if (++loops > 10000 || overflow) return 4;
        int rc = pgl_native_pump();
        if (rc == 100) {
            PostgresMainLongJmp();
            send_ready_for_query = !ignore_till_sync;
        } else if (rc != -1) {
            if (closing && rc == 99 && input_offset == input_size && !overflow)
                return 0;
            return 5;
        }
    }
    if (!closing) {
        PostgresSendReadyForQueryIfNecessary();
        pgl_pq_flush();
    }
    return overflow ? 6 : 0;
}

static void query(const char *sql, const char *scalar)
{
    size_t n = strlen(sql) + 1;
    require(n + 5 <= sizeof(input), "query length");
    reset(n + 5);
    input[0] = 'Q';
    put32(input + 1, (uint32_t)(n + 4));
    memcpy(input + 5, sql, n);
    require(pgl_native_call(pump_call, 0, NULL) == 0, "native PostgreSQL query trampoline");
    require(response(false, scalar), sql);
    require(host_intact() && InterlockedCompareExchange(&host_bad,0,0) == 0,
            "engine changed host cwd or relative file I/O");
}

static void environment(const char *name, const char *value)
{
    require(pginline_win_engine_env_set(name, value), "initialize private engine environment");
}

int main(int argc, char **argv)
{
    if (argc != 5 || (strcmp(argv[1], "write") && strcmp(argv[1], "read"))) {
        fprintf(stderr, "Usage: windows_engine_probe write|read absolute-postgres-path absolute-data-path expected-system-id\n");
        return 2;
    }
    bool write = !strcmp(argv[1], "write");
    require(strlen(argv[2]) < 1024, "runtime anchor length");
    /* The actual archive now uses private pathname routing. Other upstream
     * process-global startup/teardown semantics remain experimental. */
    /* Set a different HOST environment/locale before scope startup.
     * The engine must not mutate either during the native SQL session. */
    require(_putenv_s("PGUSER", "pginline-host-user") == 0 &&
        SetEnvironmentVariableA("PGUSER", "pginline-host-user"),
        "initialize host environment sentinel");
    const char *locale = setlocale(LC_CTYPE, ".UTF8");
    require(locale && strcmp(locale, "C"), "establish distinct host locale");
    host_locale = _strdup(locale);
    require(host_locale != NULL, "capture host locale");
    host_error_mode = GetErrorMode();
    host_filter = SetUnhandledExceptionFilter(sentinel_filter);
    host_event = CreateEventW(NULL, TRUE, FALSE, NULL);
    require(host_event != NULL, "create host-owned nonfile handle");
    require(GetCurrentDirectoryW(32768, host_cwd) > 0, "capture host cwd");
    require(host_intact(), "host sentinel before startup");
    host_file = CreateFileW(L"host-relative.txt", GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE, NULL, OPEN_EXISTING, 0, NULL);
    host_fd = _open("host-relative.txt", _O_RDONLY | _O_BINARY);
    host_stream = fopen("host-relative.txt", "rb");
    host_directory = opendir(".");
    require(host_file != INVALID_HANDLE_VALUE && host_fd >= 0 && host_stream &&
        host_directory, "open persistent host resources");
    require(pginline_win_engine_paths_begin(argv[3]), "initialize actual engine logical cwd");
    require(!pginline_redirect_CloseHandle(host_file), "archive accepted foreign file handle");
    require(!pginline_redirect_CloseHandle(host_event), "archive accepted foreign event handle");
    require(!pginline_redirect_TerminateProcess(GetCurrentProcess(), 99), "archive permitted host termination");
    HANDLE host_mapping = CreateFileMappingW(INVALID_HANDLE_VALUE,NULL,PAGE_READWRITE,0,4096,NULL);
    require(host_mapping != NULL,"host mapping");
    unsigned char *host_view = MapViewOfFile(host_mapping,FILE_MAP_WRITE,0,0,0);
    unsigned char *host_reservation = VirtualAlloc(NULL,4096,MEM_RESERVE|MEM_COMMIT,PAGE_READWRITE);
    require(host_view && host_reservation,"host mapped view and reservation");
    *host_view = 0x5a; *host_reservation = 0xa5;
    require(!pginline_redirect_UnmapViewOfFile(host_view),"archive unmapped foreign view");
    require(!pginline_redirect_VirtualFree(host_reservation,0,MEM_RELEASE),"archive freed foreign virtual memory");
    /* Deliberately retain engine-owned pages. End-of-scope cleanup must
     * release the view even after its original mapping handle was closed. */
    HANDLE private_mapping = pginline_redirect_CreateFileMappingA(INVALID_HANDLE_VALUE,NULL,PAGE_READWRITE,0,4096,NULL);
    require(private_mapping != NULL,"owned mapping");
    LPVOID private_view = pginline_redirect_MapViewOfFileEx(private_mapping,FILE_MAP_WRITE,0,0,0,NULL);
    LPVOID private_reservation = pginline_redirect_VirtualAlloc(NULL,4096,MEM_RESERVE,PAGE_NOACCESS);
    require(private_view && private_reservation,"owned mapped view and reservation");
    require(pginline_redirect_CloseHandle(private_mapping),"close mapping before its owned view");
    require(pginline_redirect_close(host_fd) == -1, "archive accepted foreign fd close");
    require(!pginline_redirect__fdopen(host_fd, "rb"), "archive accepted foreign fd transfer");
    require(pginline_redirect_fclose(host_stream) == EOF, "archive accepted foreign FILE close");
    require(pginline_redirect_closedir(host_directory) == -1, "archive accepted foreign DIR close");
    require(host_intact(), "foreign close probes affected host resources");
    host_stop = CreateEventW(NULL, TRUE, FALSE, NULL);
    host_started = CreateEventW(NULL, TRUE, FALSE, NULL);
    require(host_stop && host_started, "host monitor synchronization");
    HANDLE monitor = (HANDLE)_beginthreadex(NULL, 0, host_monitor, NULL, 0, NULL);
    require(monitor != NULL, "start independent host I/O monitor");
    require(WaitForSingleObject(host_started, 10000) == WAIT_OBJECT_0, "host monitor ready");
    memcpy(my_exec_path, argv[2], strlen(argv[2]) + 1);
    environment("PGDATA", argv[3]);
    environment("PGUSER", "postgres");
    environment("PGDATABASE", "postgres");
    environment("TZ", "UTC");
    environment("PGTZ", "UTC");
    environment("PGCLIENTENCODING", "UTF8");
    environment("LANG", "C");
    require(!strcmp(pginline_redirect_getenv("pguser"), "postgres"),
        "engine environment is not case-insensitive/private");
    require(pgwin32_setenv("PGUSER", "ignored", 0) == 0 &&
        !strcmp(pginline_redirect_getenv("PGUSER"), "postgres"),
        "private environment overwrite flag");
    require(pgwin32_putenv("PGINLINE_SCOPE_TEST=value") == 0 &&
        !strcmp(pginline_redirect_getenv("pginline_scope_test"), "value") &&
        !getenv("PGINLINE_SCOPE_TEST"), "private putenv leaked");
    require(pgwin32_unsetenv("PGINLINE_SCOPE_TEST") == 0 &&
        !pginline_redirect_getenv("PGINLINE_SCOPE_TEST"), "private unsetenv");
    char *args[] = {
        argv[2], "--single", "-O", "-j",
        "-c", "search_path=public",
        "-c", "exit_on_error=false",
        "-c", "log_checkpoints=false",
        "-c", "update_process_title=off",
        "-c", "huge_pages=off",
        "-c", "max_worker_processes=0",
        "-c", "max_parallel_workers=0",
        "-c", "max_parallel_workers_per_gather=0",
        "-c", "max_parallel_maintenance_workers=0",
        "-D", argv[3], "postgres", NULL
    };
    pgl_native_setup();
    pgl_set_rw_cbs(receive, send_output);
    pgl_setPGliteActive(1);
    require(pgl_native_call(startup_call, (int)(sizeof(args)/sizeof(args[0]) - 1), args) == 0,
            "native archive startup and wire handshake");
    char pid[32];
    snprintf(pid, sizeof(pid), "%lu", (unsigned long)GetCurrentProcessId());
    query("SELECT pg_backend_pid()::text", pid);
    query("SELECT current_setting('server_version_num')", "170005");
    query("SELECT system_identifier::text FROM pg_control_system()", argv[4]);
    if (write) {
        query("CREATE TABLE native_port_probe(id int PRIMARY KEY)", NULL);
        query("INSERT INTO native_port_probe VALUES(42)", NULL);
    }
    query("SELECT id::text FROM native_port_probe", "42");
    query("SELECT btrim(pg_read_file('PG_VERSION'), chr(13) || chr(10))", "17");
    query("SELECT (count(*) >= 3)::text FROM pg_ls_dir('base') AS x(name) WHERE name ~ '^[0-9]+$'", "true");
    query("SET statement_timeout = '100ms'", NULL);
    expected_error = "57014";
    ULONGLONG before_timeout = GetTickCount64();
    query("SELECT pg_sleep(3)", NULL);
    require(GetTickCount64() - before_timeout < 2500, "private statement timeout did not interrupt wait");
    expected_error = NULL;
    query("SET statement_timeout = 0", NULL);
    query("SELECT 42::text", "42");
    puts("PASS: windows-engine-private-statement-timeout");
    reset(5);
    input[0] = 'X'; put32(input + 1, 4);
    require(pgl_native_call(pump_call, 1, NULL) == 0, "native archive shutdown");
    pgl_setPGliteActive(0);
    pgl_run_atexit_funcs();
    pgl_native_reset();
    require(pginline_win_signals_shutdown(), "join private timer and release signal event");
    pginline_win_path_counts stats;
    require(pginline_win_engine_paths_end(&stats), "release engine pathname scope");
    require(stats.cwd_changes > 0 && stats.file_opens > 0 &&
        stats.directory_opens > 0 && stats.relative_resolutions > 0,
        "archive did not exercise required scoped pathname operations");
    require(SetEvent(host_stop) && WaitForSingleObject(monitor, 10000) == WAIT_OBJECT_0,
        "stop host I/O monitor");
    require(InterlockedCompareExchange(&host_bad,0,0) == 0 && host_intact() &&
        InterlockedCompareExchange(&host_reads,0,0) > 1, "host pathname isolation failed");
    CloseHandle(monitor); CloseHandle(host_stop); CloseHandle(host_started);
    require(stats.environment_reads > 0 && stats.environment_writes >= 8 &&
        setlocale(LC_CTYPE, NULL) && !strcmp(setlocale(LC_CTYPE, NULL), host_locale),
        "private environment/locale evidence missing or host locale changed");
    free(host_locale); host_locale = NULL;
    puts("PASS: windows-engine-private-environment-locale");
    MEMORY_BASIC_INFORMATION view_info,reserve_info;
    require(stats.memory_opened >= 2 && stats.memory_opened == stats.memory_closed &&
        VirtualQuery(private_view,&view_info,sizeof(view_info)) &&
        VirtualQuery(private_reservation,&reserve_info,sizeof(reserve_info)) &&
        view_info.State == MEM_FREE && reserve_info.State == MEM_FREE,
        "engine retained a mapped view or reservation after scope cleanup");
    require(*host_view == 0x5a && *host_reservation == 0xa5 &&
        UnmapViewOfFile(host_view) && VirtualFree(host_reservation,0,MEM_RELEASE) &&
        CloseHandle(host_mapping),"engine damaged host memory resources");
    printf("Windows archive memory resources: opened=%llu closed=%llu\n",
        (unsigned long long)stats.memory_opened,(unsigned long long)stats.memory_closed);
    puts("PASS: windows-engine-owned-memory-views");
    require(stats.kernel_opened > 0 && stats.kernel_opened == stats.kernel_closed &&
        stats.untracked_nonfile_closes == 2 && stats.host_state_calls_blocked > 0,
        "untracked kernel close or host-state evidence missing");
    require(SetUnhandledExceptionFilter(host_filter) == sentinel_filter &&
        GetErrorMode() == host_error_mode && SetEvent(host_event) &&
        WaitForSingleObject(host_event,0) == WAIT_OBJECT_0 && CloseHandle(host_event),
        "host error mode, exception filter or event changed");
    printf("Windows archive kernel handles: opened=%llu closed=%llu rejected-untracked=%llu blocked-host-state=%llu\n",
        (unsigned long long)stats.kernel_opened, (unsigned long long)stats.kernel_closed,
        (unsigned long long)stats.untracked_nonfile_closes,
        (unsigned long long)stats.host_state_calls_blocked);
    puts("PASS: windows-engine-owned-kernel-handles");
    puts("PASS: windows-engine-host-process-state");
    require(stats.handle_to_fd > 0 && stats.fd_to_stream > 0 &&
        stats.resources_opened == stats.resources_closed && stats.foreign_rejected >= 8,
        "actual archive resource ownership evidence missing or unbalanced");
    char sentinel = 0;
    require(_lseek(host_fd, 0, SEEK_SET) == 0 && _read(host_fd, &sentinel, 1) == 1 &&
        sentinel == 'H', "host descriptor unusable after engine shutdown");
    require(fseek(host_stream, 0, SEEK_SET) == 0 && fgetc(host_stream) == 'H',
        "host stream unusable after engine shutdown");
    require(readdir(host_directory) != NULL, "host directory unusable after engine shutdown");
    require(CloseHandle(host_file) && _close(host_fd) == 0 && fclose(host_stream) == 0 &&
        closedir(host_directory) == 0, "host resource cleanup");
    printf("Windows archive resources: opened=%llu closed=%llu handle-to-fd=%llu fd-to-stream=%llu cleanup=%llu rejected=%llu unreviewed-nonfile-closes=%llu\n",
        (unsigned long long)stats.resources_opened, (unsigned long long)stats.resources_closed,
        (unsigned long long)stats.handle_to_fd, (unsigned long long)stats.fd_to_stream,
        (unsigned long long)stats.cleanup_closed, (unsigned long long)stats.foreign_rejected,
        (unsigned long long)stats.untracked_nonfile_closes);
    puts("PASS: windows-engine-owned-file-resources");
    printf("Windows archive path calls: cwd=%llu, files=%llu, directories=%llu, relative=%llu, host_reads=%ld\n",
        (unsigned long long)stats.cwd_changes, (unsigned long long)stats.file_opens,
        (unsigned long long)stats.directory_opens, (unsigned long long)stats.relative_resolutions,
        (long)host_reads);
    puts("PASS: windows-engine-private-paths");
    puts(write ? "PASS: windows-native-archive-write" : "PASS: windows-native-archive-reopen");
    return 0;
}
