cmake_minimum_required(VERSION 3.25)
project(ajiva_meshopt LANGUAGES CXX)

if(NOT DEFINED MESHOPT_SOURCE_DIR OR NOT DEFINED MESHOPT_BUILD_DIR)
    message(FATAL_ERROR "MESHOPT_SOURCE_DIR and MESHOPT_BUILD_DIR must name the pinned meshoptimizer checkout and the output directory")
endif()

file(GLOB MESHOPT_SOURCES "${MESHOPT_SOURCE_DIR}/src/*.cpp")
add_library(ajiva_meshopt SHARED ajiva_meshopt.cpp ${MESHOPT_SOURCES})
target_compile_features(ajiva_meshopt PRIVATE cxx_std_17)
target_compile_definitions(ajiva_meshopt PRIVATE AJIVA_MESHOPT_IMPLEMENTATION)
target_include_directories(ajiva_meshopt PRIVATE "${MESHOPT_SOURCE_DIR}/src" "${MESHOPT_SOURCE_DIR}/demo")
if(MSVC)
    # Upstream code; its warnings are not ours to fix.
    target_compile_options(ajiva_meshopt PRIVATE /W1 /fp:precise)
endif()
set_target_properties(ajiva_meshopt PROPERTIES
    CXX_VISIBILITY_PRESET hidden
    RUNTIME_OUTPUT_DIRECTORY "${MESHOPT_BUILD_DIR}"
    LIBRARY_OUTPUT_DIRECTORY "${MESHOPT_BUILD_DIR}"
    PDB_OUTPUT_DIRECTORY "${MESHOPT_BUILD_DIR}")
