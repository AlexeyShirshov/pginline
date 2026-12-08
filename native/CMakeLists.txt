cmake_minimum_required(VERSION 3.20)
project(pginline LANGUAGES C)

add_library(pginline SHARED src/pginline.c)
target_include_directories(pginline PUBLIC include)
target_compile_features(pginline PRIVATE c_std_11)
target_compile_definitions(pginline PRIVATE PGINLINE_BUILD)
set_target_properties(pginline PROPERTIES C_VISIBILITY_PRESET hidden)
install(TARGETS pginline RUNTIME DESTINATION . LIBRARY DESTINATION .)

# Experimental native engine integration. The default remains the ABI-only build.
set(PGINLINE_ENGINE_ARCHIVE "" CACHE FILEPATH "Path to a PIC libpglite.a")
set(PGINLINE_ENGINE_SOURCE "" CACHE PATH "Pinned PostgreSQL source directory")
set(PGINLINE_ENGINE_BUILD "" CACHE PATH "Configured PostgreSQL build directory")
if(PGINLINE_ENGINE_ARCHIVE)
    if(NOT CMAKE_SYSTEM_NAME STREQUAL "Linux")
        message(FATAL_ERROR "The initial native PostgreSQL experiment targets Linux only")
    endif()
    if(NOT EXISTS "${PGINLINE_ENGINE_ARCHIVE}")
        message(FATAL_ERROR "Native engine archive not found: ${PGINLINE_ENGINE_ARCHIVE}")
    endif()
    find_package(ZLIB REQUIRED)
    find_package(Threads REQUIRED)
    if(NOT EXISTS "${PGINLINE_ENGINE_BUILD}/src/include/pg_config.h" OR
       NOT EXISTS "${PGINLINE_ENGINE_SOURCE}/src/port/getopt.c")
        message(FATAL_ERROR "The engine-enabled ABI requires matching PostgreSQL build/source headers")
    endif()
    target_sources(pginline PRIVATE src/postgres_bridge.c src/host_isolation.c src/pg_diagnostics.c src/seed.c src/cancel.c
        "${PGINLINE_ENGINE_SOURCE}/src/port/getopt.c"
        "${PGINLINE_ENGINE_SOURCE}/src/port/getopt_long.c")
    target_include_directories(pginline PRIVATE "${PGINLINE_ENGINE_BUILD}/src/include"
        "${PGINLINE_ENGINE_SOURCE}/src/include")
    set_source_files_properties("${PGINLINE_ENGINE_SOURCE}/src/port/getopt.c"
        "${PGINLINE_ENGINE_SOURCE}/src/port/getopt_long.c" PROPERTIES
        COMPILE_DEFINITIONS "getopt=__wrap_getopt;getopt_long=__wrap_getopt_long;optind=__wrap_optind;optarg=__wrap_optarg;opterr=__wrap_opterr;optopt=__wrap_optopt")
    target_link_libraries(pginline PRIVATE
        "-Wl,--whole-archive" "${PGINLINE_ENGINE_ARCHIVE}" "-Wl,--no-whole-archive"
        ZLIB::ZLIB Threads::Threads m ${CMAKE_DL_LIBS})
    target_link_options(pginline PRIVATE "-Wl,-z,defs" "-Wl,-Bsymbolic")
    foreach(symbol getenv setenv unsetenv putenv setlocale save_ps_display_args
                   sigaction signal kill setitimer freopen fflush dlopen
                   getopt getopt_long optind optarg opterr optopt)
        target_link_options(pginline PRIVATE "-Wl,--wrap=${symbol}")
    endforeach()
endif()
