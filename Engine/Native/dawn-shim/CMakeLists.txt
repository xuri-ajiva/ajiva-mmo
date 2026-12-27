cmake_minimum_required(VERSION 3.25)
project(ajiva_dawn_shim LANGUAGES CXX)

if(NOT DEFINED DAWN_SOURCE_DIR OR NOT DEFINED DAWN_BUILD_DIR)
    message(FATAL_ERROR "DAWN_SOURCE_DIR and DAWN_BUILD_DIR must name the matching pinned Dawn checkout and build")
endif()

find_library(DAWN_LIBRARY NAMES webgpu_dawn
    PATHS "${DAWN_BUILD_DIR}/src/dawn/native" "${DAWN_BUILD_DIR}" NO_DEFAULT_PATH REQUIRED)

add_library(ajiva_dawn_shim SHARED ajiva_dawn_shim.cpp)
target_compile_features(ajiva_dawn_shim PRIVATE cxx_std_20)
target_compile_definitions(ajiva_dawn_shim PRIVATE
    AJIVA_DAWN_SHIM_IMPLEMENTATION DAWN_NATIVE_SHARED_LIBRARY WGPU_SHARED_LIBRARY)
target_include_directories(ajiva_dawn_shim PRIVATE
    "${DAWN_SOURCE_DIR}/include" "${DAWN_BUILD_DIR}/gen/include")
target_link_libraries(ajiva_dawn_shim PRIVATE "${DAWN_LIBRARY}")
set_target_properties(ajiva_dawn_shim PROPERTIES
    RUNTIME_OUTPUT_DIRECTORY "${DAWN_BUILD_DIR}"
    LIBRARY_OUTPUT_DIRECTORY "${DAWN_BUILD_DIR}")

option(AJIVA_DAWN_SHIM_BUILD_TESTS "Build the native instance-creation smoke check" OFF)
if(AJIVA_DAWN_SHIM_BUILD_TESTS)
    enable_testing()
    add_executable(ajiva_dawn_shim_smoke smoke.cpp)
    target_include_directories(ajiva_dawn_shim_smoke PRIVATE
        "${DAWN_SOURCE_DIR}/include" "${DAWN_BUILD_DIR}/gen/include")
    target_compile_definitions(ajiva_dawn_shim_smoke PRIVATE WGPU_SHARED_LIBRARY)
    target_link_libraries(ajiva_dawn_shim_smoke PRIVATE ajiva_dawn_shim "${DAWN_LIBRARY}")
    set_target_properties(ajiva_dawn_shim_smoke PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${DAWN_BUILD_DIR}")
    add_test(NAME ajiva_dawn_shim_smoke COMMAND ajiva_dawn_shim_smoke)
endif()
