#ifndef PGINLINE_H
#define PGINLINE_H

#include <stdint.h>

#if defined(_WIN32)
# if defined(PGINLINE_BUILD)
#  define PGINLINE_API __declspec(dllexport)
# else
#  define PGINLINE_API __declspec(dllimport)
# endif
# define PGINLINE_CALL __cdecl
#else
# define PGINLINE_API __attribute__((visibility("default")))
# define PGINLINE_CALL
#endif

#ifdef __cplusplus
extern "C" {
#endif

PGINLINE_API uint32_t PGINLINE_CALL pginline_abi_version(void);

#ifdef __cplusplus
}
#endif

#endif
