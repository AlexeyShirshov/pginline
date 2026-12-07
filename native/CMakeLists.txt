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
if(PGINLINE_ENGINE_ARCHIVE)
    if(NOT CMAKE_SYSTEM_NAME STREQUAL "Linux")
        message(FATAL_ERROR "The initial native PostgreSQL experiment targets Linux only")
    endif()
    if(NOT EXISTS "${PGINLINE_ENGINE_ARCHIVE}")
        message(FATAL_ERROR "Native engine archive not found: ${PGINLINE_ENGINE_ARCHIVE}")
    endif()
    find_package(ZLIB REQUIRED)
    find_package(Threads REQUIRED)
    target_sources(pginline PRIVATE src/postgres_bridge.c)
    target_link_libraries(pginline PRIVATE
        "-Wl,--whole-archive" "${PGINLINE_ENGINE_ARCHIVE}" "-Wl,--no-whole-archive"
        ZLIB::ZLIB Threads::Threads m ${CMAKE_DL_LIBS})
    target_link_options(pginline PRIVATE "-Wl,-z,defs" "-Wl,-Bsymbolic")
endif()
