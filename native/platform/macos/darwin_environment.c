/* Private environment and C/POSIX locale for the reviewed Darwin archive.
 * The host's environment, argv and libc getopt globals are never changed.
 * Backend execution remains single-engine/single-owner. This is not a
 * process sandbox, nor support for arbitrary locales or timezone settings.
 */
#include "darwin_environment.h"
#include <errno.h>
#include <locale.h>
#include <stdbool.h>
#include <stddef.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#ifdef __APPLE__
#include <xlocale.h>
#endif

/* Mach-O data references have ordinary (not TLS) relocations. The engine
 * is process-singleton. Only its owner thread may read these private
 * globals; a production dylib must keep them out of its public ABI. */
char **pginline_darwin_redirect_environ;
int pginline_darwin_redirect_optind = 1, pginline_darwin_redirect_opterr = 1;
int pginline_darwin_redirect_optopt, pginline_darwin_redirect_optreset;
char *pginline_darwin_redirect_optarg;
static char **private_argv;
static char **entries;
static size_t count;
static _Thread_local bool active;
static _Thread_local locale_t previous_locale, engine_locale;
static _Thread_local struct tm utc_time;
static _Thread_local pginline_darwin_environment_counts counters;

static bool valid_name(const char *name)
{
    return name && *name && !strchr(name, '=');
}
static size_t find(const char *name)
{
    size_t length = strlen(name);
    for (size_t i = 0; i < count; ++i)
        if (!strncmp(entries[i], name, length) && entries[i][length] == '=')
            return i;
    return SIZE_MAX;
}
static bool ready(void)
{
    if (!active || pginline_darwin_redirect_environ != entries) {
        errno = EPERM;
        return false;
    }
    return true;
}

int pginline_darwin_environment_begin(void)
{
    if (active || entries) { errno = EBUSY; return -1; }
    locale_t loc = newlocale(LC_ALL_MASK, "C", (locale_t)0);
    if (!loc) return -1;
    char **empty = calloc(1, sizeof(*empty));
    if (!empty) { freelocale(loc); return -1; }
    locale_t prior = uselocale(loc);
    if (!prior) {
        int error = errno;
        free(empty); freelocale(loc); errno = error; return -1;
    }
    entries = empty;
    pginline_darwin_redirect_environ = entries;
    count = 0;
    previous_locale = prior;
    engine_locale = loc;
    pginline_darwin_redirect_optind = pginline_darwin_redirect_opterr = 1;
    pginline_darwin_redirect_optopt = pginline_darwin_redirect_optreset = 0;
    pginline_darwin_redirect_optarg = NULL;
    private_argv = NULL;
    memset(&counters, 0, sizeof(counters));
    active = true;
    return 0;
}

int pginline_darwin_environment_end(pginline_darwin_environment_counts *out)
{
    if (!ready()) return -1;
    if (!uselocale(previous_locale)) return -1;
    freelocale(engine_locale);
    previous_locale = engine_locale = (locale_t)0;
    for (size_t i = 0; i < count; ++i) free(entries[i]);
    free(entries);
    entries = pginline_darwin_redirect_environ = NULL;
    count = 0;
    private_argv = NULL;
    pginline_darwin_redirect_optarg = NULL;
    if (out) *out = counters;
    memset(&counters, 0, sizeof(counters));
    active = false;
    return 0;
}

char *pginline_darwin_redirect_getenv(const char *name)
{
    if (!ready() || !valid_name(name)) return NULL;
    ++counters.reads;
    size_t i = find(name);
    return i == SIZE_MAX ? NULL : strchr(entries[i], '=') + 1;
}

int pginline_darwin_redirect_setenv(const char *name, const char *value, int overwrite)
{
    if (!ready()) return -1;
    if (!valid_name(name) || !value) { errno = EINVAL; return -1; }
    size_t i = find(name);
    if (i != SIZE_MAX && !overwrite) return 0;
    size_t n = strlen(name), v = strlen(value);
    if (n > SIZE_MAX - v - 2) { errno = ENOMEM; return -1; }
    char *copy = malloc(n + v + 2);
    if (!copy) return -1;
    memcpy(copy, name, n);
    copy[n] = '=';
    memcpy(copy+n+1, value, v+1);
    if (i == SIZE_MAX) {
        if (count > SIZE_MAX / sizeof(*entries) - 2) {
            free(copy); errno = ENOMEM; return -1;
        }
        char **next = realloc(entries, (count+2) * sizeof(*entries));
        if (!next) { free(copy); return -1; }
        entries = pginline_darwin_redirect_environ = next;
        i = count++;
        entries[count] = NULL;
    } else {
        free(entries[i]);
    }
    entries[i] = copy;
    ++counters.writes;
    return 0;
}

int pginline_darwin_redirect_unsetenv(const char *name)
{
    if (!ready()) return -1;
    if (!valid_name(name)) { errno = EINVAL; return -1; }
    size_t i = find(name);
    if (i != SIZE_MAX) {
        free(entries[i]);
        memmove(entries+i, entries+i+1, (count-i)*sizeof(*entries));
        --count;
        ++counters.writes;
    }
    return 0;
}

/* The packaged seed is C/UTF-8. Do not accept an unsupported locale and
 * quietly use the host's locale instead. Empty locale resolves to the
 * private environment, which is seeded with C, not the host environment. */
char *pginline_darwin_redirect_setlocale(int category, const char *name)
{
    static char c_locale[] = "C";
    if (!ready()) return NULL;
    const char *variable;
    switch (category) {
        case LC_ALL: variable = "LC_ALL"; break;
        case LC_COLLATE: variable = "LC_COLLATE"; break;
        case LC_CTYPE: variable = "LC_CTYPE"; break;
        case LC_MESSAGES: variable = "LC_MESSAGES"; break;
        case LC_MONETARY: variable = "LC_MONETARY"; break;
        case LC_NUMERIC: variable = "LC_NUMERIC"; break;
        case LC_TIME: variable = "LC_TIME"; break;
        default: errno = EINVAL; return NULL;
    }
    ++counters.locale_calls;
    if (name && !*name) {
        name = pginline_darwin_redirect_getenv("LC_ALL");
        if (!name || !*name) name = pginline_darwin_redirect_getenv(variable);
        if (!name || !*name) name = pginline_darwin_redirect_getenv("LANG");
    }
    if (!name || !*name || !strcmp(name, "C") || !strcmp(name, "POSIX"))
        return c_locale;
    errno = EINVAL;
    return NULL;
}

struct lconv *pginline_darwin_redirect_localeconv(void)
{
    if (!ready()) return NULL;
    return localeconv_l(engine_locale);
}

size_t pginline_darwin_redirect_strftime(char *out, size_t size,
                                        const char *format, const struct tm *time)
{
    return ready() ? strftime_l(out, size, format, time, engine_locale) : 0;
}

/* pg_locale uses localtime only as input for localized day/month names.
 * Keep it worker-local and UTC, independent of the host TZ/locale state.
 * PostgreSQL's own timezone implementation remains responsible for SQL. */
struct tm *pginline_darwin_redirect_localtime(const time_t *value)
{
    if (!ready()) return NULL;
    ++counters.utc_calls;
    return gmtime_r(value, &utc_time);
}

/* The reviewed embedded ps_status guard avoids touching _NSGetArgv in
 * normal startup. Route the residual import to a private slot as well. */
char ***pginline_darwin_redirect__NSGetArgv(void)
{
    return &private_argv;
}
