/* Disposable native macOS feasibility host, not a consumer provider.
 * The pinned upstream engine can still mutate process-wide state.
 * Never load it in an application; host isolation is separate work.
 */
#include "pglite_native.h"
#include "darwin_paths.h"
#include "darwin_environment.h"
#include "darwin_signals.h"
#include "darwin_process.h"
#include "darwin_loader.h"
#include <sys/socket.h>
#include <netdb.h>
#include <arpa/inet.h>
#include <sys/select.h>
#include <poll.h>
#include <syslog.h>
#include <signal.h>
#include <sys/time.h>
#include <sys/stat.h>
#include <sys/mman.h>
#include <sys/wait.h>
#include <mach/mach.h>
#include <mach/mach_vm.h>
#include <crt_externs.h>
#include <locale.h>
#include <fcntl.h>
#include <dirent.h>
#include <limits.h>
#include <pthread.h>
#include <stdatomic.h>
#include <time.h>
#include <errno.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

#define CAP (1024u * 1024u)
#define CALL_OK 0x5047
static unsigned char input[CAP], output[CAP];
static size_t input_size, input_offset, output_size;
static int overflow;
extern char my_exec_path[];
extern volatile bool send_ready_for_query;
extern volatile bool ignore_till_sync;
extern void (*pginline_interrupt_hook)(void);
extern int pginline_darwin_redirect_kill(pid_t, int);
extern int pginline_darwin_redirect_raise(int);
extern mode_t pginline_darwin_redirect_umask(mode_t);
extern void *pginline_darwin_redirect_mmap(void *, size_t, int, int, int, off_t);
extern int pginline_darwin_redirect_munmap(void *, size_t);
extern int pginline_darwin_redirect_shm_open(const char *, int, ...);
extern int pginline_darwin_redirect_shm_unlink(const char *);
extern int pginline_darwin_redirect_unlink(const char *);
extern pid_t pginline_darwin_redirect_fork(void);
extern pid_t pginline_darwin_redirect_waitpid(pid_t, int *, int);
extern pid_t pginline_darwin_redirect_setsid(void);
extern void pginline_darwin_redirect_srandom(unsigned int);
extern int pgl_munmap(void *, size_t);
extern ssize_t pginline_darwin_redirect_read(int, void *, size_t);
extern ssize_t pginline_darwin_redirect_write(int, const void *, size_t);
extern ssize_t pginline_darwin_redirect_pread(int, void *, size_t, off_t);
extern ssize_t pginline_darwin_redirect_pwrite(int, const void *, size_t, off_t);
extern int pginline_darwin_redirect_ftruncate(int, off_t);
extern int pginline_darwin_redirect_fstat(int, struct stat *);
extern off_t pginline_darwin_redirect_lseek(int, off_t, int);
extern int pginline_darwin_redirect_poll(struct pollfd *, nfds_t, int);
extern int pginline_darwin_redirect_select(int, fd_set *, fd_set *, fd_set *, struct timeval *);
extern int pginline_darwin_redirect_fgetc(FILE *);
extern size_t pginline_darwin_redirect_fwrite(const void *, size_t, size_t, FILE *);
extern int pginline_darwin_redirect_fileno(FILE *);
extern int pginline_darwin_redirect_socket(int, int, int);
extern int pginline_darwin_redirect_getaddrinfo(const char *, const char *, const struct addrinfo *, struct addrinfo **);
extern void pginline_darwin_redirect_freeaddrinfo(struct addrinfo *);
extern int pginline_darwin_redirect_getnameinfo(const struct sockaddr *, socklen_t, char *, socklen_t, char *, socklen_t, int);
extern ssize_t pgl_recv(int, void *, size_t, int);
extern ssize_t pgl_send(int, const void *, size_t, int);

static void require(bool value, const char *description)
{
    if (!value) {
        fprintf(stderr, "FAIL: %s\n", description);
        exit(1);
    }
}

/* Host calls are not renamed. A concurrent host thread checks its real
 * cwd and relative I/O while PostgreSQL changes its private cwd. */
static char host_cwd[PATH_MAX];
static atomic_bool stop_monitor, host_bad;
static atomic_uint observations;
static char host_locale[128];
static char **host_process_argv, **host_process_environ;
static locale_t host_thread_locale;
static char host_option[] = "host-option";
static atomic_uint host_alarms, host_urgs;
static sigset_t host_mask;
static void host_alarm(int sig) { (void)sig; atomic_fetch_add(&host_alarms, 1); }
static void host_urg(int sig) { (void)sig; atomic_fetch_add(&host_urgs, 1); }

static bool host_signals_intact(void)
{
    struct sigaction alarm_action, urg_action;
    struct itimerval timer;
    return !sigaction(SIGALRM, NULL, &alarm_action) &&
        !sigaction(SIGURG, NULL, &urg_action) &&
        alarm_action.sa_handler == host_alarm && urg_action.sa_handler == host_urg &&
        !getitimer(ITIMER_REAL, &timer) && timer.it_interval.tv_sec == 0 &&
        timer.it_interval.tv_usec == 100000;
}

static uint64_t elapsed_ms(void)
{
    struct timespec now;
    if (clock_gettime(CLOCK_MONOTONIC, &now)) return 0;
    return (uint64_t)now.tv_sec * 1000 + (uint64_t)now.tv_nsec / 1000000;
}
/* Query VM metadata instead of dereferencing a potentially unmapped
 * pointer. The test is run after the concurrent monitor has stopped. */
static bool mapped(void *address)
{
    mach_vm_address_t target = (mach_vm_address_t)(uintptr_t)address;
    mach_vm_address_t start = target;
    mach_vm_size_t length = 0;
    vm_region_basic_info_data_64_t info;
    mach_msg_type_number_t n = VM_REGION_BASIC_INFO_COUNT_64;
    mach_port_t object = MACH_PORT_NULL;
    kern_return_t rc = mach_vm_region(mach_task_self(), &start, &length,
        VM_REGION_BASIC_INFO_64, (vm_region_info_t)&info, &n, &object);
    if (object != MACH_PORT_NULL) mach_port_deallocate(mach_task_self(), object);
    return rc == KERN_SUCCESS && start <= target && target-start < length;
}

static bool host_permissions_intact(void)
{
    int fd = open("host-mode-probe", O_WRONLY|O_CREAT|O_EXCL, 0666);
    if (fd < 0) return false;
    struct stat info;
    bool ok = !fstat(fd, &info) && (info.st_mode & 0777) == 0644;
    if (close(fd)) ok = false;
    if (unlink("host-mode-probe")) ok = false;
    return ok;
}

static int host_semaphore = -1;
static const int host_semaphore_value = 43;
static void release_host_semaphore(void)
{
    if (host_semaphore >= 0) {
        union semun unused = {.val = 0};
        (void)semctl(host_semaphore, 0, IPC_RMID, unused);
        host_semaphore = -1;
    }
}

static bool host_semaphore_intact(void)
{
    union semun unused = {.val = 0};
    return host_semaphore < 0 ||
        semctl(host_semaphore, 0, GETVAL, unused) == host_semaphore_value;
}

static int contained_exit_probe(int argc, char **argv)
{
    (void)argc; (void)argv;
    pginline_darwin_redirect__exit(37);
}

static int host_fd = -1;
static FILE *host_stream;
static DIR *host_directory;
extern int pginline_darwin_redirect_open(const char *, int, ...);
extern FILE *pginline_darwin_redirect_fopen(const char *, const char *);
extern DIR *pginline_darwin_redirect_opendir(const char *);
extern int pginline_darwin_redirect_close(int);
extern int pginline_darwin_redirect_fclose(FILE *);
extern int pginline_darwin_redirect_closedir(DIR *);
extern int pginline_darwin_redirect_dup(int);
extern int pginline_darwin_redirect_dup2(int,int);
extern int pginline_darwin_redirect_fcntl(int,int,...);
extern int pginline_darwin_redirect_setvbuf(FILE *,char *,int,size_t);
extern struct dirent *pginline_darwin_redirect_readdir(DIR *);

static bool host_intact(void)
{
    char actual[PATH_MAX], value = 0;
    if (!getcwd(actual, sizeof(actual)) || strcmp(actual, host_cwd)) return false;
    int fd = open("host-relative.txt", O_RDONLY);
    if (fd < 0) return false;
    bool ok = read(fd, &value, 1) == 1 && value == 'H';
    if (close(fd)) return false;
    const char *user = getenv("PGUSER"), *all = getenv("LC_ALL"), *zone = getenv("TZ");
    const char *locale = setlocale(LC_CTYPE, NULL);
    if (!user || strcmp(user, "host-user") || !all || strcmp(all, "en_US.UTF-8") ||
        !zone || strcmp(zone, "Pacific/Honolulu") || !locale || strcmp(locale, host_locale) ||
        *_NSGetArgv() != host_process_argv || *_NSGetEnviron() != host_process_environ ||
        optarg != host_option || optind != 11 || opterr != 0 || optopt != 42 || optreset != 1)
        return false;
    return ok && host_signals_intact() && host_semaphore_intact() &&
        (host_fd < 0 || (fcntl(host_fd, F_GETFD) >= 0 &&
        host_stream && fcntl(fileno(host_stream), F_GETFD) >= 0 &&
        host_directory && fcntl(dirfd(host_directory), F_GETFD) >= 0));
}

static void *monitor_host(void *unused)
{
    (void)unused;
    const struct timespec delay = {0, 1000000};
    do {
        if (!host_intact() || !host_permissions_intact()) atomic_store(&host_bad, true);
        atomic_fetch_add(&observations, 1);
        nanosleep(&delay, NULL);
    } while (!atomic_load(&stop_monitor));
    return NULL;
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
static const char *expected_error_message;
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
                    bool matched_message = !expected_error_message;
                    while (offset < body_len && body[offset]) {
                        unsigned char code = body[offset++];
                        const unsigned char *terminator = memchr(body + offset, 0, body_len - offset);
                        if (!terminator) return false;
                        size_t n = (size_t)(terminator - (body + offset));
                        if (code == 'C' && n == strlen(expected_error) &&
                            !memcmp(body + offset, expected_error,n)) matched_error = true;
                        if (code == 'M' && expected_error_message &&
                            n == strlen(expected_error_message) &&
                            !memcmp(body + offset, expected_error_message, n)) matched_message = true;
                        offset += n + 1;
                    }
                    if (!matched_error || !matched_message) {
                        fprintf(stderr, "Unexpected SQL error: ");
                        for (size_t i = 0; i < body_len; ++i)
                            fputc(body[i] ? body[i] : ' ', stderr);
                        fputc('\n', stderr);
                        return false;
                    }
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
    int backend = pgl_native_call(pgl_backend_main, argc, argv);
    if (backend != 99) {
        fprintf(stderr, "Embedded backend startup returned %d (expected 99)\n", backend);
        return 1;
    }
    pgl_startPGlite();
    static const char parameters[] =
        "user\0postgres\0database\0postgres\0client_encoding\0UTF8\0";
    reset(8 + sizeof(parameters));
    put32(input, (uint32_t)input_size);
    put32(input + 4, 196608u);
    memcpy(input + 8, parameters, sizeof(parameters));
    int packet = ProcessStartupPacket(pgl_getMyProcPort(), true, true);
    if (packet != 0) {
        fprintf(stderr, "ProcessStartupPacket returned %d (input %zu/%zu, output %zu)\n",
                packet, input_offset, input_size, output_size);
        return 2;
    }
    pgl_sendConnData();
    pgl_pq_flush();
    if (!response(true, NULL)) {
        fprintf(stderr, "Startup protocol response invalid (input %zu/%zu, output %zu)\n",
                input_offset, input_size, output_size);
        return 3;
    }
    return CALL_OK;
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
                return CALL_OK;
            return 5;
        }
    }
    if (!closing) {
        PostgresSendReadyForQueryIfNecessary();
        pgl_pq_flush();
    }
    return overflow || closing ? 6 : CALL_OK;
}

static void query(const char *sql, const char *scalar)
{
    size_t n = strlen(sql) + 1;
    require(n + 5 <= sizeof(input), "query length");
    reset(n + 5);
    input[0] = 'Q';
    put32(input + 1, (uint32_t)(n + 4));
    memcpy(input + 5, sql, n);
    require(pgl_native_call(pump_call, 0, NULL) == CALL_OK, "native PostgreSQL query trampoline");
    if (!response(false, scalar)) {
        pginline_darwin_signal_counts current;
        pginline_darwin_signals_snapshot(&current);
        fprintf(stderr, "Failed SQL response: expected SQLSTATE=%s message=%s; private timer arms=%llu fires=%llu denied=%llu wakeups=%llu\n",
                expected_error ? expected_error : "(none)",
                expected_error_message ? expected_error_message : "(any)",
                (unsigned long long)current.arms, (unsigned long long)current.fires,
                (unsigned long long)current.denied, (unsigned long long)current.wakeups);
        require(false, sql);
    }
    require(host_intact() && !atomic_load(&host_bad), "archive changed host cwd or relative I/O");

}


static void environment(const char *name, const char *value)
{
    require(pginline_darwin_redirect_setenv(name, value, 1) == 0, "set private engine environment");
}
static ssize_t deny_system(const char *command)
{
    (void)command;
    errno = EPERM;
    return -1;
}
static FILE *deny_popen(const char *command, const char *mode)
{
    (void)command;
    (void)mode;
    errno = EPERM;
    return NULL;
}
static int deny_pclose(FILE *stream)
{
    (void)stream;
    errno = EPERM;
    return -1;
}

static int shutdown_call(int argc, char **argv)
{
    (void)argc;
    (void)argv;
    reset(5);
    input[0] = 'X';
    put32(input + 1, 4);
    if (pump_call(1, NULL) != CALL_OK)
        return 1;
    pgl_setPGliteActive(0);
    pgl_run_atexit_funcs();
    pgl_native_reset();
    return CALL_OK;
}

int main(int argc, char **argv)
{
    if (argc != 5 || (strcmp(argv[1], "write") && strcmp(argv[1], "read"))) {
        fprintf(stderr, "Usage: macos_engine_probe write|read absolute-postgres-path absolute-data-path expected-system-id\n");
        return 2;
    }
    const bool write = !strcmp(argv[1], "write");
    require(argv[2][0] == '/' && argv[3][0] == '/' && strlen(argv[2]) < 1024,
            "absolute runtime/data paths and MAXPGPATH");
    memcpy(my_exec_path, argv[2], strlen(argv[2]) + 1);
    /* Deliberately keep different process environment and libc globals.
     * Only the reviewed engine archive sees the private copies. */
    require(setenv("PGUSER", "host-user", 1) == 0 &&
            setenv("LC_ALL", "en_US.UTF-8", 1) == 0 &&
            setenv("TZ", "Pacific/Honolulu", 1) == 0,
            "seed host environment");
    const char *original = setlocale(LC_CTYPE, "en_US.UTF-8");
    require(original && strcmp(original, "C") && strlen(original) < sizeof(host_locale),
            "establish distinct host locale");
    memcpy(host_locale, original, strlen(original)+1);
    host_thread_locale = uselocale((locale_t)0);
    host_process_argv = *_NSGetArgv();
    host_process_environ = *_NSGetEnviron();
    optarg = host_option; optind = 11; opterr = 0; optopt = 42; optreset = 1;
    require(atomic_is_lock_free(&host_alarms) && atomic_is_lock_free(&host_urgs),
            "signal test counters must be lock-free");
    struct sigaction sa = {0}, saved_alarm, saved_urg;
    sigemptyset(&sa.sa_mask);
    sa.sa_flags = SA_RESTART;
    sa.sa_handler = host_alarm;
    require(sigaction(SIGALRM, &sa, &saved_alarm) == 0, "install caller alarm handler");
    sa.sa_handler = host_urg;
    require(sigaction(SIGURG, &sa, &saved_urg) == 0, "install caller urgent handler");
    struct itimerval host_timer = {{0,100000},{0,100000}}, saved_timer;
    require(setitimer(ITIMER_REAL, &host_timer, &saved_timer) == 0 &&
            pthread_sigmask(SIG_SETMASK, NULL, &host_mask) == 0,
            "initialize real caller timer/mask");
    /* Keep a real kernel semaphore alive beside the private PG sets.
     * Test cleanup is registered with the host libc, not the archive. */
    host_semaphore = semget(IPC_PRIVATE, 1, IPC_CREAT | 0600);
    require(host_semaphore >= 0 && atexit(release_host_semaphore) == 0, "create caller semaphore");
    union semun host_value = {.val = host_semaphore_value};
    require(semctl(host_semaphore, 0, SETVAL, host_value) == 0 && host_semaphore_intact(),
            "initialize caller semaphore");
    require(pginline_darwin_process_begin() == 0, "initialize private semaphore/process scope");
    require(pginline_darwin_redirect_semctl(host_semaphore, 0, IPC_RMID, host_value) == -1 &&
            errno == EINVAL && host_semaphore_intact(), "reject removing caller semaphore");
    int retained_set = pginline_darwin_redirect_semget(IPC_PRIVATE, 1, IPC_CREAT | 0600);
    require(retained_set >= 0 && retained_set != host_semaphore, "private semaphore namespace");
    union semun value = {.val = 2};
    require(pginline_darwin_redirect_semctl(retained_set, 0, SETVAL, value) == 0,
            "private SETVAL");
    struct sembuf change = {.sem_num = 0, .sem_op = -1, .sem_flg = 0};
    require(pginline_darwin_redirect_semop(retained_set, &change, 1) == 0 &&
            pginline_darwin_redirect_semctl(retained_set, 0, GETVAL, value) == 1 &&
            pginline_darwin_redirect_semctl(retained_set, 0, GETPID, value) == (int)getpid(),
            "private semaphore acquire/PID");
    require(pginline_darwin_redirect_semop(retained_set, &change, 1) == 0,
            "consume final private semaphore count");
    change.sem_flg = IPC_NOWAIT;
    require(pginline_darwin_redirect_semop(retained_set, &change, 1) == -1 &&
            errno == EAGAIN, "private try-lock must not succeed on zero");
    change.sem_flg = 0;
    require(pginline_darwin_redirect_semop(retained_set, &change, 1) == -1 &&
            errno == EDEADLK, "unsupported blocking wait must not hang single owner");
    change.sem_op = 1;
    require(pginline_darwin_redirect_semop(retained_set, &change, 1) == 0,
            "private semaphore release");
    int keyed = pginline_darwin_redirect_semget((key_t)123456, 1, IPC_CREAT|IPC_EXCL|0600);
    require(keyed >= 0 && pginline_darwin_redirect_semget((key_t)123456, 1, 0) == keyed &&
            pginline_darwin_redirect_semget((key_t)123456, 1, IPC_CREAT|IPC_EXCL|0600) == -1 &&
            errno == EEXIST && pginline_darwin_redirect_semctl(keyed, 0, IPC_RMID, value) == 0 &&
            pginline_darwin_redirect_semctl(keyed, 0, GETVAL, value) == -1 &&
            errno == EINVAL, "private key and removal semantics");
    require(pgl_native_call(contained_exit_probe, 0, NULL) == 37, "contain native _exit in trampoline");
    require(pginline_darwin_signals_begin() == 0, "initialize private signal state");
    require(pginline_darwin_environment_begin() == 0, "initialize private environment/locale");
    require(!pginline_darwin_redirect_getenv("PGUSER"), "host environment leaked into engine");
    environment("PGDATA", argv[3]);
    environment("PGUSER", "postgres");
    environment("PGDATABASE", "postgres");
    environment("TZ", "UTC");
    environment("PGTZ", "UTC");
    environment("PGCLIENTENCODING", "UTF8");
    environment("LC_ALL", "C");
    environment("LANG", "C");
    require(pginline_darwin_redirect_setenv("PGUSER", "ignored", 0) == 0 &&
            !strcmp(pginline_darwin_redirect_getenv("PGUSER"), "postgres"),
            "private overwrite semantics");
    require(pginline_darwin_redirect_setenv("pguser", "case-sensitive", 1) == 0 &&
            !strcmp(pginline_darwin_redirect_getenv("pguser"), "case-sensitive") &&
            !strcmp(pginline_darwin_redirect_getenv("PGUSER"), "postgres"),
            "private POSIX case sensitivity");
    require(pginline_darwin_redirect_unsetenv("pguser") == 0 &&
            !pginline_darwin_redirect_getenv("pguser") && !getenv("pguser"),
            "private unset semantics");
    require(pginline_darwin_redirect_setenv("BAD=NAME", "x", 1) == -1 && errno == EINVAL,
            "reject invalid environment name");
    require(pginline_darwin_redirect_setlocale(LC_CTYPE, "en_US.UTF-8") == NULL &&
            !strcmp(pginline_darwin_redirect_setlocale(LC_CTYPE, NULL), "C"),
            "reject unsupported locale without modifying host");
    char *args[] = {
        argv[2], "--single", "-O", "-j",
        "-c", "search_path=public", "-c", "exit_on_error=false",
        "-c", "log_checkpoints=false", "-c", "update_process_title=off",
        "-c", "log_destination=stderr,syslog",
        "-c", "max_worker_processes=0", "-c", "max_parallel_workers=0",
        "-c", "max_parallel_workers_per_gather=0",
        "-c", "max_parallel_maintenance_workers=0",
        "-c", "dynamic_shared_memory_type=mmap", "-D", argv[3], "postgres", NULL
    };
    require(getcwd(host_cwd, sizeof(host_cwd)) != NULL && host_intact(), "capture real host cwd");
    host_fd = open("host-relative.txt", O_RDWR);
    host_stream = fopen("host-relative.txt", "r+");
    host_directory = opendir(".");
    require(host_fd >= 0 && host_stream && host_directory, "persistent host resources");
    mode_t saved_umask = umask(0022);
    require(host_permissions_intact(), "caller creation mode sentinel");
    const size_t page = (size_t)getpagesize();
    require(page > 0 && page <= SIZE_MAX/2, "valid native page size");
    unsigned char *host_map = mmap(NULL, page, PROT_READ|PROT_WRITE, MAP_PRIVATE|MAP_ANON, -1, 0);
    require(host_map != MAP_FAILED && mapped(host_map), "caller-owned mapping");
    host_map[0] = 0x5a;
    require(pginline_darwin_paths_begin(argv[3]) == 0, "initialize private archive pathname scope");
    require(pginline_darwin_redirect_umask(0077) == 0077, "default private mask");
    require(pginline_darwin_redirect_umask(0027) == 0077 &&
            pginline_darwin_redirect_umask(0077) == 0027 &&
            host_permissions_intact(), "private mask must not change caller mode");
    int masked = pginline_darwin_redirect_open("pginline-mask-probe", O_CREAT|O_EXCL|O_WRONLY, 0666);
    struct stat file_info;
    require(masked >= 0 && !fstat(masked, &file_info) && (file_info.st_mode & 0777) == 0600 &&
            pginline_darwin_redirect_close(masked) == 0 &&
            pginline_darwin_redirect_unlink("pginline-mask-probe") == 0,
            "private open creation mask");
    FILE *masked_stream = pginline_darwin_redirect_fopen("pginline-mask-probe", "wb");
    require(masked_stream && !fstat(fileno(masked_stream), &file_info) &&
            (file_info.st_mode & 0777) == 0600 &&
            pginline_darwin_redirect_fclose(masked_stream) == 0 &&
            pginline_darwin_redirect_unlink("pginline-mask-probe") == 0,
            "private fopen creation mask");
    unsigned char *private_map = pginline_darwin_redirect_mmap(NULL, page*2,
        PROT_READ|PROT_WRITE, MAP_PRIVATE|MAP_ANON, -1, 0);
    unsigned char *retained_map = pginline_darwin_redirect_mmap(NULL, page,
        PROT_READ|PROT_WRITE, MAP_PRIVATE|MAP_ANON, -1, 0);
    require(private_map != MAP_FAILED && retained_map != MAP_FAILED &&
            mapped(private_map) && mapped(retained_map), "create owned mappings");
    private_map[0] = 0xa5;
    retained_map[0] = 0x3c;
    require(pginline_darwin_redirect_munmap(host_map, page) == -1 && errno == EPERM,
            "reject foreign unmap");
    require(pginline_darwin_redirect_munmap(private_map, page) == -1 && errno == EPERM &&
            private_map[0] == 0xa5, "reject partial unmap");
    require(pginline_darwin_redirect_mmap(host_map, page, PROT_READ|PROT_WRITE,
            MAP_FIXED|MAP_PRIVATE|MAP_ANON, -1, 0) == MAP_FAILED && errno == EPERM,
            "reject replacing caller mapping");
    require(pginline_darwin_redirect_mmap(NULL, page, PROT_READ,
            MAP_PRIVATE, host_fd, 0) == MAP_FAILED && errno == EPERM,
            "reject foreign file mapping");
    require(pgl_munmap(private_map, page*2) == 0 && !mapped(private_map),
            "real upstream native munmap releases owned mapping");
    require(pginline_darwin_redirect_shm_open("/pginline-not-owned", O_RDWR) == -1 && errno == ENOTSUP &&
            pginline_darwin_redirect_shm_unlink("/pginline-not-owned") == -1 && errno == EPERM,
            "reject global POSIX shared memory");
    pid_t session = getsid(0);
    require(session >= 0 &&
            pginline_darwin_redirect_fork() == -1 && errno == EPERM &&
            pginline_darwin_redirect_waitpid(-1, NULL, WNOHANG) == -1 && errno == ECHILD &&
            pginline_darwin_redirect_setsid() == -1 && errno == EPERM &&
            getsid(0) == session, "deny process creation, reaping and session changes");
    srandom(12345);
    long first_random = random();
    pginline_darwin_redirect_srandom(54321);
    long second_random = random();
    srandom(12345);
    require(random() == first_random && random() == second_random, "engine must not reseed host PRNG");
    int private_fd = pginline_darwin_redirect_open("PG_VERSION", O_RDONLY);
    FILE *private_stream = pginline_darwin_redirect_fopen("PG_VERSION", "r");
    DIR *private_dir = pginline_darwin_redirect_opendir("base");
    int private_dup = pginline_darwin_redirect_dup(private_fd);
    require(private_fd >= 0 && private_stream && private_dir && private_dup >= 0,
            "create intentionally retained engine resources");
    int private_stream_fd = fileno(private_stream), private_dir_fd = dirfd(private_dir);
    require(pginline_darwin_redirect_close(host_fd) == -1 && errno == EBADF, "reject foreign fd close");
    require(pginline_darwin_redirect_fclose(host_stream) == EOF && errno == EBADF, "reject foreign FILE close");
    require(pginline_darwin_redirect_closedir(host_directory) == -1 && errno == EBADF, "reject foreign DIR close");
    require(pginline_darwin_redirect_dup(host_fd) == -1 && errno == EBADF, "reject foreign dup");
    require(pginline_darwin_redirect_dup2(private_fd, host_fd) == -1 && errno == EBADF, "reject foreign dup2 target");
    require(pginline_darwin_redirect_fcntl(host_fd, F_SETFD, FD_CLOEXEC) == -1 && errno == EBADF,
            "reject foreign descriptor flag modification");
    require(pginline_darwin_redirect_setvbuf(host_stream, NULL, _IONBF, 0) == -1 && errno == EBADF,
            "reject foreign stream buffering change");
    require(pginline_darwin_redirect_readdir(host_directory) == NULL && errno == EBADF,
            "reject foreign directory iteration");
    char io_sentinel = 'X';
    struct stat io_info;
    require(pginline_darwin_redirect_read(host_fd, &io_sentinel, 1) == -1 && errno == EBADF &&
            pginline_darwin_redirect_pread(host_fd, &io_sentinel, 1, 0) == -1 && errno == EBADF &&
            pginline_darwin_redirect_write(host_fd, "X", 1) == -1 && errno == EBADF &&
            pginline_darwin_redirect_pwrite(host_fd, "X", 1, 0) == -1 && errno == EBADF &&
            pginline_darwin_redirect_ftruncate(host_fd, 0) == -1 && errno == EBADF &&
            pginline_darwin_redirect_fstat(host_fd, &io_info) == -1 && errno == EBADF &&
            pginline_darwin_redirect_lseek(host_fd, 1, SEEK_SET) == -1 && errno == EBADF &&
            lseek(host_fd, 0, SEEK_CUR) == 0, "reject foreign raw fd I/O");
    require(pginline_darwin_redirect_fgetc(host_stream) == EOF && errno == EBADF &&
            pginline_darwin_redirect_fwrite("X", 1, 1, host_stream) == 0 && errno == EBADF &&
            pginline_darwin_redirect_fileno(host_stream) == -1 && errno == EBADF &&
            ftell(host_stream) == 0, "reject foreign stdio operations");
    struct pollfd poll_host = {.fd = host_fd, .events = POLLIN};
    fd_set read_set;
    require(host_fd < FD_SETSIZE, "select probe descriptor range");
    FD_ZERO(&read_set); FD_SET(host_fd, &read_set);
    struct timeval nonblocking = {0,0};
    require(pginline_darwin_redirect_poll(&poll_host, 1, 0) == -1 && errno == EBADF &&
            pginline_darwin_redirect_select(host_fd+1, &read_set, NULL, NULL, &nonblocking) == -1 &&
            errno == EBADF, "reject foreign descriptor waits");
    require(pginline_darwin_redirect_pread(private_fd, &io_sentinel, 1, 0) == 1 &&
            io_sentinel == '1' &&
            pginline_darwin_redirect_fstat(private_stream_fd, &io_info) == 0 &&
            io_info.st_size > 0, "owned descriptor and stream fileno I/O");
    int sockets[2];
    require(socketpair(AF_UNIX, SOCK_STREAM, 0, sockets) == 0, "caller-owned local socket pair");
    require(send(sockets[0], "H", 1, 0) == 1, "caller sends socket sentinel");
    pgl_set_rw_cbs(NULL, NULL);
    require(pgl_recv(sockets[1], &io_sentinel, 1, MSG_DONTWAIT) == -1 && errno == EPERM &&
            pgl_send(sockets[1], "X", 1, 0) == -1 && errno == EPERM &&
            pginline_darwin_redirect_socket(AF_UNIX, SOCK_STREAM, 0) == -1 && errno == EPERM &&
            recv(sockets[1], &io_sentinel, 1, MSG_DONTWAIT) == 1 && io_sentinel == 'H' &&
            recv(sockets[0], &io_sentinel, 1, MSG_DONTWAIT) == -1 &&
            (errno == EAGAIN || errno == EWOULDBLOCK), "raw callback fallback cannot consume host sockets");
    require(close(sockets[0]) == 0 && close(sockets[1]) == 0, "close caller-owned socket pair");
    struct addrinfo hints = {.ai_family = AF_UNSPEC, .ai_flags = AI_NUMERICHOST};
    struct addrinfo *numeric = NULL;
    char node[INET6_ADDRSTRLEN], service[8];
    const char *addresses[] = {"127.0.0.1", "::1"};
    const int families[] = {AF_INET, AF_INET6};
    for (size_t i = 0; i < 2; ++i) {
        require(pginline_darwin_redirect_getaddrinfo(addresses[i], "5432", &hints, &numeric) == 0 &&
                numeric && numeric->ai_family == families[i] && !numeric->ai_next,
                "private numeric address parsing");
        require(pginline_darwin_redirect_getnameinfo(numeric->ai_addr, numeric->ai_addrlen,
                node, sizeof(node), service, sizeof(service), NI_NUMERICHOST | NI_NUMERICSERV) == 0 &&
                !strcmp(node, addresses[i]) && !strcmp(service, "5432"),
                "private numeric address formatting");
        pginline_darwin_redirect_freeaddrinfo(numeric);
    }
    numeric = NULL;
    require(pginline_darwin_redirect_getaddrinfo("example.invalid", NULL, NULL, &numeric) == EAI_NONAME &&
            !numeric, "private resolver does not perform external hostname lookup");
    require(host_intact(), "foreign resource probes changed host state");
    pthread_t monitor;
    require(pthread_create(&monitor, NULL, monitor_host, NULL) == 0, "start independent host monitor");
    const struct timespec delay = {0, 1000000};
    for (unsigned i = 0; i < 1000 && !atomic_load(&observations); ++i)
        nanosleep(&delay, NULL);
    require(atomic_load(&observations) && !atomic_load(&host_bad), "host monitor ready");
    pgl_native_setup();
    pginline_interrupt_hook = pginline_darwin_poll_signals;
    pgl_set_system_fn(deny_system);
    /* The raw upstream fallback must also be private when no callback is
     * installed. Do not create a process or close a caller-owned stream. */
    extern FILE *pgl_popen(const char *, const char *);
    extern int pgl_pclose(FILE *);
    pgl_set_popen_fn(NULL);
    pgl_set_pclose_fn(NULL);
    require(pgl_popen(":", "r") == NULL && errno == EPERM &&
            pgl_pclose(host_stream) == -1 && errno == EPERM && host_intact(),
            "upstream program fallback must not use host process services");
    pgl_set_popen_fn(deny_popen);
    pgl_set_pclose_fn(deny_pclose);
    pgl_set_rw_cbs(receive, send_output);
    pgl_setPGliteActive(1);
    int startup_status = pgl_native_call(startup_call, (int)(sizeof(args)/sizeof(args[0]) - 1), args);
    if (startup_status != CALL_OK)
        fprintf(stderr, "Native startup trampoline returned %d (errno=%d)\n", startup_status, errno);
    require(startup_status == CALL_OK, "native archive startup and wire handshake");
    char pid[32];
    snprintf(pid, sizeof(pid), "%ld", (long)getpid());
    query("SELECT pg_backend_pid()::text", pid);
    query("SELECT current_setting('server_version_num')", "170005");
    query("SELECT current_user::text", "postgres");
    query("SELECT (count(*) >= 2)::text FROM pg_hba_file_rules WHERE address IN ('127.0.0.1','::1') AND error IS NULL", "true");
    query("SHOW dynamic_shared_memory_type", "mmap");
    query("SELECT to_char(DATE '2026-12-09', 'TMMonth')", "December");
    query("SELECT system_identifier::text FROM pg_control_system()", argv[4]);
    puts("PASS: macos-engine-same-process");
    if (write) {
        query("CREATE TABLE native_port_probe(id int PRIMARY KEY, label text NOT NULL)", NULL);
        query("INSERT INTO native_port_probe VALUES(42, 'Привет 東京')", NULL);
    }
    query("SELECT id::text || ':' || label FROM native_port_probe", "42:Привет 東京");
    query("SELECT btrim(pg_read_file('PG_VERSION'), chr(13) || chr(10))", "17");
    query("SELECT (count(*) >= 3)::text FROM pg_ls_dir('base') AS x(name) WHERE name ~ '^[0-9]+$'", "true");
    expected_error = "23505";
    query("INSERT INTO native_port_probe VALUES(42, 'duplicate')", NULL);
    expected_error = NULL;
    query("SELECT count(*)::text FROM native_port_probe", "1");
    query("DO $$ BEGIN IF 6 * 7 <> 42 THEN RAISE EXCEPTION 'bad result'; END IF; END $$", NULL);
    query("CREATE TEMP TABLE plpgsql_static_probe(v integer)", NULL);
    query("DO $$ BEGIN INSERT INTO plpgsql_static_probe VALUES (6*7); END $$", NULL);
    query("SELECT v::text FROM plpgsql_static_probe", "42");
    pginline_darwin_loader_counts loaded;
    pginline_darwin_loader_snapshot(&loaded);
    require(loaded.opens == 1 && loaded.symbols >= 3, "real static PL/pgSQL registry used exactly once");
    expected_error = "42501";
    query("LOAD '$libdir/pginline_unreviewed'", NULL);
    expected_error = NULL;
    query("SELECT 42::text", "42");
    pginline_darwin_loader_snapshot(&loaded);
    require(loaded.rejected >= 1 && loaded.opens == 1, "reject unreviewed library through real SQL LOAD");
    printf("Darwin static loader: opens=%llu symbols=%llu rejected=%llu\n",
           (unsigned long long)loaded.opens, (unsigned long long)loaded.symbols,
           (unsigned long long)loaded.rejected);
    puts("PASS: macos-engine-static-plpgsql");
    puts("PASS: macos-engine-plpgsql-and-error-recovery");
    if (write) {
        query("CREATE EXTENSION vector", NULL);
        query("CREATE TABLE native_vector_probe(id integer PRIMARY KEY, embedding vector(3))", NULL);
        query("INSERT INTO native_vector_probe VALUES (1,'[1,2,3]'),(2,'[3,2,1]')", NULL);
        query("CREATE INDEX native_vector_hnsw ON native_vector_probe USING hnsw(embedding vector_l2_ops)", NULL);
    }
    query("SELECT extversion FROM pg_extension WHERE extname='vector'", "0.8.2");
    query("SELECT ('[1,2,3]'::vector <-> '[1,2,4]'::vector)::text", "1");
    query("SELECT ('[1,2]'::halfvec <-> '[1,3]'::halfvec)::text", "1");
    query("SELECT ('{1:1}/3'::sparsevec <-> '{1:2}/3'::sparsevec)::text", "1");
    query("SELECT ('001'::bit(3) <~> '011'::bit(3))::text", "1");
    query("SET enable_seqscan=off", NULL);
    query("SELECT id::text FROM native_vector_probe ORDER BY embedding <-> '[1,2,3]'::vector LIMIT 1", "1");
    query("RESET enable_seqscan", NULL);
    pginline_darwin_loader_snapshot(&loaded);
    require(loaded.opens == 2 && loaded.symbols >= 10,
            "real static vector registry used exactly once beside PL/pgSQL");
    puts("PASS: macos-engine-static-pgvector");
    require(pginline_darwin_redirect_raise(SIGALRM) == -1 && errno == EPERM &&
            pginline_darwin_redirect_kill(getpid(), SIGTERM) == -1 && errno == EPERM,
            "reject attempts to signal the application");
    unsigned host_ticks = atomic_load(&host_alarms);
    query("SET statement_timeout = '150ms'", NULL);
    query("SHOW statement_timeout", "150ms");
    expected_error_message = "canceling statement due to statement timeout";
    uint64_t before = elapsed_ms();
    expected_error = "57014";
    query("SELECT pg_sleep(3)", NULL);
    uint64_t duration = elapsed_ms() - before;
    expected_error = NULL;
    require(duration >= 100 && duration < 2500, "private timeout did not interrupt latch wait");
    before = elapsed_ms();
    expected_error = "57014";
    query("SELECT sum(i::bigint) FROM generate_series(1,100000000) AS g(i)", NULL);
    duration = elapsed_ms() - before;
    expected_error = NULL;
    require(duration >= 100 && duration < 2500, "private timeout did not interrupt active execution");
    expected_error_message = NULL;
    query("SET statement_timeout = 0", NULL);
    query("SELECT 42::text", "42");
    require(atomic_load(&host_alarms) > host_ticks && atomic_load(&host_urgs) == 0 &&
            host_signals_intact(), "engine interfered with real host signals/timer");
    puts("PASS: macos-engine-private-statement-timeout");
    require(host_semaphore_intact(), "caller semaphore survived real SQL");
    require(pgl_native_call(shutdown_call, 0, NULL) == CALL_OK, "native archive shutdown");
    pginline_interrupt_hook = NULL;
    pginline_darwin_signal_counts signal_stats;
    require(pginline_darwin_signals_end(&signal_stats) == 0 &&
            signal_stats.actions > 0 && signal_stats.masks > 0 &&
            signal_stats.arms >= 2 && signal_stats.fires >= 2 &&
            signal_stats.denied >= 2, "private signal accounting");
    sigset_t actual_mask;
    require(pthread_sigmask(SIG_SETMASK, NULL, &actual_mask) == 0, "read actual owner mask");
    for (int sig = 1; sig < NSIG; ++sig)
        require(sigismember(&actual_mask, sig) == sigismember(&host_mask, sig),
                "engine changed actual owner signal mask");
    printf("Darwin signals: actions=%llu masks=%llu arms=%llu fires=%llu host_ticks=%u\n",
           (unsigned long long)signal_stats.actions, (unsigned long long)signal_stats.masks,
           (unsigned long long)signal_stats.arms, (unsigned long long)signal_stats.fires,
           atomic_load(&host_alarms));
    pginline_darwin_process_counts process_stats;
    require(pginline_darwin_process_end(&process_stats) == 0 &&
            process_stats.sets_created > 2 &&
            process_stats.sets_removed == process_stats.sets_created &&
            process_stats.sets_cleanup >= 1 && process_stats.operations > 3 &&
            process_stats.controls > 5 && process_stats.would_block >= 2 &&
            process_stats.logging > 0 && process_stats.program_denied >= 2 &&
            process_stats.contained_exits >= 1,
            "actual private semaphore/process accounting");
    require(pginline_darwin_redirect_semctl(retained_set, 0, GETVAL, value) == -1 &&
            errno == EPERM && host_semaphore_intact(), "private cleanup must not remove caller semaphore");
    printf("Darwin process: sem_sets=%llu removed=%llu cleanup=%llu operations=%llu controls=%llu log=%llu programs_denied=%llu exits=%llu\n",
           (unsigned long long)process_stats.sets_created, (unsigned long long)process_stats.sets_removed,
           (unsigned long long)process_stats.sets_cleanup, (unsigned long long)process_stats.operations,
           (unsigned long long)process_stats.controls, (unsigned long long)process_stats.logging,
           (unsigned long long)process_stats.program_denied, (unsigned long long)process_stats.contained_exits);
    puts("PASS: macos-engine-private-semaphores-and-process-services");
    pginline_darwin_path_counts stats;
    atomic_store(&stop_monitor, true);
    require(pthread_join(monitor, NULL) == 0, "join host monitor");
    pginline_darwin_environment_counts env_stats;
    require(pginline_darwin_environment_end(&env_stats) == 0 &&
            uselocale((locale_t)0) == host_thread_locale,
            "restore owner thread locale and free private environment");
    require(env_stats.reads > 0 && env_stats.writes > 9 && env_stats.locale_calls > 2 &&
            env_stats.utc_calls > 0 && host_intact(),
            "actual archive private environment/locale evidence or host-state check failed");
    printf("Darwin environment: reads=%llu writes=%llu locale=%llu utc=%llu\n",
           (unsigned long long)env_stats.reads, (unsigned long long)env_stats.writes,
           (unsigned long long)env_stats.locale_calls, (unsigned long long)env_stats.utc_calls);
    puts("PASS: macos-engine-private-environment-locale-argv");
    require(pginline_darwin_paths_end(&stats) == 0, "release private archive pathname scope");
    require(stats.mappings_opened > 2 && stats.mappings_closed == stats.mappings_opened &&
            stats.mapping_rejected >= 4 && stats.umask_calls >= 3 &&
            stats.denied_process_ops >= 6 && !mapped(retained_map),
            "actual engine VM accounting or retained mapping cleanup failed");
    require(mapped(host_map) && host_map[0] == 0x5a, "caller mapping was damaged");
    host_map[0] = 0x6b;
    require(munmap(host_map, page) == 0 && host_permissions_intact(),
            "caller VM/creation mode survives shutdown");
    require(umask(saved_umask) == 0022, "process umask changed by engine");
    printf("Darwin memory: mapped=%llu unmapped=%llu rejected=%llu private_umask=%llu denied_process=%llu\n",
           (unsigned long long)stats.mappings_opened, (unsigned long long)stats.mappings_closed,
           (unsigned long long)stats.mapping_rejected, (unsigned long long)stats.umask_calls,
           (unsigned long long)stats.denied_process_ops);
    puts("PASS: macos-engine-owned-memory-and-process-state");
    int released[] = {private_fd, private_dup, private_stream_fd, private_dir_fd};
    for (size_t i = 0; i < sizeof(released)/sizeof(released[0]); ++i)
        require(fcntl(released[i], F_GETFD) == -1 && errno == EBADF, "retained engine descriptor leaked");
    require(stats.resources_opened == stats.resources_closed && stats.cleanup_closed >= 4 &&
            stats.resources_opened > 4 && stats.foreign_rejected >= 8,
            "resource accounting incomplete");
    char sentinel;
    require(pread(host_fd, &sentinel, 1, 0) == 1 && sentinel == 'H' &&
            fgetc(host_stream) == 'H' && readdir(host_directory) != NULL,
            "host resources damaged by engine cleanup");
    printf("Darwin resources: opened=%llu closed=%llu cleanup=%llu rejected=%llu\n",
           (unsigned long long)stats.resources_opened, (unsigned long long)stats.resources_closed,
           (unsigned long long)stats.cleanup_closed, (unsigned long long)stats.foreign_rejected);
    require(stats.io_calls > 10 && stats.io_rejected >= 12 &&
            stats.network_rejected >= 3 && stats.local_socketpairs == 1 &&
            lseek(host_fd, 0, SEEK_CUR) == 0,
            "actual private descriptor/stream I/O accounting");
    printf("Darwin I/O: calls=%llu rejected=%llu raw_network_denied=%llu local_socketpairs=%llu\n",
           (unsigned long long)stats.io_calls, (unsigned long long)stats.io_rejected,
           (unsigned long long)stats.network_rejected, (unsigned long long)stats.local_socketpairs);
    require(stats.address_calls > 5 && stats.address_rejected >= 1,
            "actual HBA parser did not use the private numeric resolver");
    printf("Darwin numeric addresses: calls=%llu rejected=%llu\n",
           (unsigned long long)stats.address_calls, (unsigned long long)stats.address_rejected);
    puts("PASS: macos-engine-private-descriptor-io");
    puts("PASS: macos-engine-owned-file-resources");
    require(host_intact() && !atomic_load(&host_bad) && atomic_load(&observations) > 1,
            "independent host cwd or relative I/O changed");
    require(stats.cwd_changes > 0 && stats.relative_paths > 0 &&
            stats.file_opens > 0 && stats.directory_opens > 0,
            "actual archive did not exercise required private pathname calls");
    printf("Darwin path calls: cwd=%llu cwd_reads=%llu relative=%llu open=%llu dir=%llu host_reads=%u\n",
           (unsigned long long)stats.cwd_changes, (unsigned long long)stats.cwd_reads,
           (unsigned long long)stats.relative_paths, (unsigned long long)stats.file_opens,
           (unsigned long long)stats.directory_opens, atomic_load(&observations));
    require(close(host_fd) == 0 && fclose(host_stream) == 0 && closedir(host_directory) == 0,
            "close caller-owned resources");
    require(host_signals_intact() && atomic_load(&host_alarms) > 0 && atomic_load(&host_urgs) == 0,
            "host signal state survived shutdown");
    require(setitimer(ITIMER_REAL, &saved_timer, NULL) == 0 &&
            sigaction(SIGALRM, &saved_alarm, NULL) == 0 &&
            sigaction(SIGURG, &saved_urg, NULL) == 0, "restore test host signal state");
    require(host_semaphore_intact(), "caller semaphore after shutdown");
    release_host_semaphore();
    puts("PASS: macos-engine-private-paths");
    puts(write ? "PASS: macos-native-archive-write" : "PASS: macos-native-archive-reopen");
    return 0;
}
