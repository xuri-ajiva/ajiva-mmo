cmake_minimum_required(VERSION 3.25)
project(ajiva_audio LANGUAGES CXX)

if(NOT DEFINED AUDIO_BUILD_DIR)
    message(FATAL_ERROR "AUDIO_BUILD_DIR must name the output directory")
endif()
if(NOT WIN32)
    message(FATAL_ERROR "ajiva_audio.h is only implemented for Windows so far")
endif()

add_library(ajiva_audio SHARED ajiva_audio_wasapi.cpp ajiva_mixer.cpp)
target_compile_features(ajiva_audio PRIVATE cxx_std_20)
target_compile_definitions(ajiva_audio PRIVATE AJIVA_AUDIO_IMPLEMENTATION)
target_link_libraries(ajiva_audio PRIVATE avrt ole32)
if(MSVC)
    # 4324: the mixer is padded on purpose.
    target_compile_options(ajiva_audio PRIVATE /W4 /wd4324 /EHsc /fp:precise)
endif()
set_target_properties(ajiva_audio PROPERTIES
    CXX_VISIBILITY_PRESET hidden
    RUNTIME_OUTPUT_DIRECTORY "${AUDIO_BUILD_DIR}"
    LIBRARY_OUTPUT_DIRECTORY "${AUDIO_BUILD_DIR}"
    PDB_OUTPUT_DIRECTORY "${AUDIO_BUILD_DIR}")
