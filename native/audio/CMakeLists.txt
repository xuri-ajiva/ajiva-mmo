cmake_minimum_required(VERSION 3.25)
project(ajiva_audio LANGUAGES CXX)

if(NOT DEFINED AUDIO_SOURCE_DIR OR NOT DEFINED AUDIO_BUILD_DIR)
    message(FATAL_ERROR "AUDIO_SOURCE_DIR and AUDIO_BUILD_DIR must name the pinned miniaudio checkout and the output directory")
endif()

add_library(ajiva_audio SHARED ajiva_audio.cpp ajiva_mixer.cpp)
target_compile_features(ajiva_audio PRIVATE cxx_std_20)
target_compile_definitions(ajiva_audio PRIVATE AJIVA_AUDIO_IMPLEMENTATION)
target_include_directories(ajiva_audio SYSTEM PRIVATE "${AUDIO_SOURCE_DIR}")
if(MSVC)
    # 4324: the mixer is padded on purpose.
    target_compile_options(ajiva_audio PRIVATE /W4 /wd4324 /external:W0 /fp:precise)
endif()
set_target_properties(ajiva_audio PROPERTIES
    CXX_VISIBILITY_PRESET hidden
    RUNTIME_OUTPUT_DIRECTORY "${AUDIO_BUILD_DIR}"
    LIBRARY_OUTPUT_DIRECTORY "${AUDIO_BUILD_DIR}"
    PDB_OUTPUT_DIRECTORY "${AUDIO_BUILD_DIR}")
