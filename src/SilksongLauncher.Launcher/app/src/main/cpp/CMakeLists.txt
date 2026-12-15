# monojni — the .NET host, built as an ordinary JNI library.
#
# This used to build an executable that was named like a library, because
# lib/<abi>/ is the only place in an installed app that is executable without
# targeting API 28. That trick is gone along with the reason for it: the
# runtime needs a JavaVM to do cryptography on Android (see monojni.c), so it
# is loaded into an app process by System.loadLibrary rather than exec'd, and
# a library is what a library should be.

cmake_minimum_required(VERSION 3.22.1)
project(monojni C CXX)

add_library(monojni SHARED monojni.c)

# Loadable on a device with 16 KB pages.
#
# Android 15 allows them, and a shared library whose segments are aligned for
# 4 KB cannot be mapped on one -- it fails to load, which here means the whole
# build step fails on a device that is otherwise perfectly good. Everything
# else in lib/arm64-v8a already comes aligned this way, including all of the
# runtime's own libraries; this is the one built here, so it is the one that
# has to ask.
target_link_options(monojni PRIVATE "-Wl,-z,max-page-size=16384")

# log for __android_log_print, dl for the runtime itself.
target_link_libraries(monojni log dl)

# directpresent -- loaded by the GAME process (the shell's DirectPresent.java),
# not the launcher; it is here because this is where the APK's native code is
# built. See directpresent.c.
add_library(directpresent SHARED directpresent.c)
target_link_options(directpresent PRIVATE "-Wl,-z,max-page-size=16384")
target_link_libraries(directpresent android log dl)

# texopt -- native ARM64 NEON BC7/DXT -> ASTC transcoder P/Invoked by
# BundleSurgery during on-device content retargeting. See texopt.cpp.
file(GLOB ASTCENC_SOURCES "third_party/astcenc/astcenc_*.cpp")
add_library(texopt SHARED texopt.cpp ${ASTCENC_SOURCES})
set_target_properties(texopt PROPERTIES
    CXX_STANDARD 17
    CXX_STANDARD_REQUIRED ON
    CXX_EXTENSIONS OFF
)
target_include_directories(texopt PRIVATE
    ${CMAKE_CURRENT_SOURCE_DIR}/third_party/astcenc
    ${CMAKE_CURRENT_SOURCE_DIR}/third_party/bcdec
)
target_compile_definitions(texopt PRIVATE
    ASTCENC_NEON=1
    ASTCENC_SSE=0
    ASTCENC_AVX=0
    ASTCENC_POPCNT=0
    ASTCENC_F16C=0
    ASTCENC_SVE=0
    ASTCENC_DECOMPRESS_ONLY=0
)
# Never pass -ffast-math here: astc-encoder rejects non-IEEE float behavior.
target_compile_options(texopt PRIVATE
    -O3
    -fvisibility=hidden
    -ffunction-sections
    -fdata-sections
    -Wno-unused-function
)
target_link_options(texopt PRIVATE
    "-Wl,-z,max-page-size=16384"
    "-Wl,--gc-sections"
)
target_link_libraries(texopt log)
