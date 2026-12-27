cmake_minimum_required(VERSION 3.25)
project(ajiva_bcenc LANGUAGES CXX)

if(NOT DEFINED BCENC_SOURCE_DIR OR NOT DEFINED BCENC_BUILD_DIR)
    message(FATAL_ERROR "BCENC_SOURCE_DIR and BCENC_BUILD_DIR must name the pinned bc7enc_rdo checkout and the output directory")
endif()

# Only the block encoders and decoders; upstream's CMakeLists builds the command-line tool.
add_library(ajiva_bcenc SHARED
    ajiva_bcenc.cpp
    "${BCENC_SOURCE_DIR}/bc7enc.cpp"
    "${BCENC_SOURCE_DIR}/bc7decomp.cpp"
    "${BCENC_SOURCE_DIR}/rgbcx.cpp")
target_compile_features(ajiva_bcenc PRIVATE cxx_std_17)
target_compile_definitions(ajiva_bcenc PRIVATE AJIVA_BCENC_IMPLEMENTATION)
target_include_directories(ajiva_bcenc PRIVATE "${BCENC_SOURCE_DIR}")
if(MSVC)
    # Upstream code; its warnings are not ours to fix.
    target_compile_options(ajiva_bcenc PRIVATE /W1 /fp:precise)
endif()
set_target_properties(ajiva_bcenc PROPERTIES
    CXX_VISIBILITY_PRESET hidden
    RUNTIME_OUTPUT_DIRECTORY "${BCENC_BUILD_DIR}"
    LIBRARY_OUTPUT_DIRECTORY "${BCENC_BUILD_DIR}"
    PDB_OUTPUT_DIRECTORY "${BCENC_BUILD_DIR}")
