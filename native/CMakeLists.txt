cmake_minimum_required(VERSION 3.20)
project(pginline LANGUAGES C)

add_library(pginline SHARED src/pginline.c)
target_include_directories(pginline PUBLIC include)
target_compile_features(pginline PRIVATE c_std_11)
target_compile_definitions(pginline PRIVATE PGINLINE_BUILD)
set_target_properties(pginline PROPERTIES C_VISIBILITY_PRESET hidden)
install(TARGETS pginline RUNTIME DESTINATION . LIBRARY DESTINATION .)
