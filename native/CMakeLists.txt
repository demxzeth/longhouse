cmake_minimum_required(VERSION 3.22)
project(LonghouseNative VERSION 0.1.0 LANGUAGES C CXX ASM_MASM)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

option(LONGHOUSE_BUILD_TESTS "Build C++20 unit tests" ON)
option(LONGHOUSE_FETCH_MINHOOK "Fetch MinHook via CMake FetchContent for native hooking" ON)

# Core static library (shared between dwmapi proxy DLL and unit tests)
add_library(longhouse_core STATIC
    src/aob_scanner.cpp
    src/ue5_types.cpp
    src/hooks.cpp
    src/hostfxr_loader.cpp
    src/logger.cpp
    src/host_api.cpp
    src/overlay.cpp
    src/umg_menu.cpp
)

target_include_directories(longhouse_core
    PUBLIC
        ${CMAKE_CURRENT_SOURCE_DIR}/include
)

target_compile_definitions(longhouse_core
    PRIVATE
        WIN32_LEAN_AND_MEAN
        NOMINMAX
        _CRT_SECURE_NO_WARNINGS
)

if(MSVC)
    target_compile_options(longhouse_core PRIVATE /W4 /permissive- /utf-8)
else()
    target_compile_options(longhouse_core PRIVATE -Wall -Wextra -Wpedantic)
endif()

if(LONGHOUSE_FETCH_MINHOOK)
    find_package(Git QUIET)
    set(_longhouse_minhook_available FALSE)
    if(EXISTS "${CMAKE_CURRENT_BINARY_DIR}/_deps/minhook-src/include/MinHook.h")
        set(_longhouse_minhook_available TRUE)
    elseif(GIT_EXECUTABLE)
        execute_process(
            COMMAND "${GIT_EXECUTABLE}" ls-remote --exit-code https://github.com/TsudaKageyu/minhook.git v1.3.3
            RESULT_VARIABLE _git_rc
            OUTPUT_QUIET
            ERROR_QUIET
            TIMEOUT 5
        )
        if(_git_rc EQUAL 0)
            set(_longhouse_minhook_available TRUE)
        endif()
    endif()

    if(_longhouse_minhook_available)
        include(FetchContent)
        FetchContent_Declare(
            minhook
            GIT_REPOSITORY https://github.com/TsudaKageyu/minhook.git
            GIT_TAG        v1.3.3
        )
        FetchContent_MakeAvailable(minhook)
        if(NOT TARGET minhook)
            add_library(minhook STATIC
                "${minhook_SOURCE_DIR}/src/buffer.c"
                "${minhook_SOURCE_DIR}/src/hook.c"
                "${minhook_SOURCE_DIR}/src/trampoline.c"
                "${minhook_SOURCE_DIR}/src/hde/hde64.c"
            )
            target_include_directories(minhook PUBLIC "${minhook_SOURCE_DIR}/include")
        endif()
        target_link_libraries(longhouse_core PUBLIC minhook)
        target_compile_definitions(longhouse_core PUBLIC LONGHOUSE_HAS_MINHOOK=1)
    else()
        message(STATUS "Longhouse: MinHook unreachable offline; using standalone x64 detour backend.")
    endif()
endif()

# Proxy DLL: dwmapi.dll (Win64)
add_library(dwmapi SHARED
    src/dllmain.cpp
    src/proxy.cpp
    src/dwmapi_forwards.asm
    src/dwmapi.def
)

set_target_properties(dwmapi PROPERTIES
    OUTPUT_NAME "dwmapi"
    PREFIX ""
)

target_link_libraries(dwmapi PRIVATE longhouse_core)

target_compile_definitions(dwmapi
    PRIVATE
        WIN32_LEAN_AND_MEAN
        NOMINMAX
        _CRT_SECURE_NO_WARNINGS
)

if(MSVC)
    target_compile_options(dwmapi PRIVATE $<$<COMPILE_LANGUAGE:CXX>:/W4;/permissive-;/utf-8>)
endif()

if(LONGHOUSE_BUILD_TESTS)
    enable_testing()
    add_subdirectory(tests)
endif()
