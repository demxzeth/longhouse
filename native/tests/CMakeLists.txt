add_executable(longhouse_native_tests
    test_main.cpp
    test_aob_scanner.cpp
    test_abi.cpp
    test_hooks.cpp
    test_pe_aob.cpp
)

target_link_libraries(longhouse_native_tests PRIVATE longhouse_core)

target_compile_definitions(longhouse_native_tests
    PRIVATE
        WIN32_LEAN_AND_MEAN
        NOMINMAX
        _CRT_SECURE_NO_WARNINGS
)

if(MSVC)
    target_compile_options(longhouse_native_tests PRIVATE /W4 /permissive- /utf-8)
endif()

add_test(NAME longhouse_native_tests COMMAND longhouse_native_tests)
