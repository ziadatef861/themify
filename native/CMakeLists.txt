cmake_minimum_required(VERSION 3.21)
project(ThemifyNative CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
add_compile_options(/W4 /permissive- /utf-8 /EHsc)
add_compile_definitions(UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)

add_library(themify_common STATIC
  common/util.cpp common/reg.cpp common/catalog.cpp common/store.cpp common/pipe.cpp)
target_include_directories(themify_common PUBLIC common third_party)
target_link_libraries(themify_common PUBLIC advapi32 shell32 shlwapi ole32 user32 windowsapp)

add_executable(ThemifyEngine WIN32 engine/main.cpp)
target_link_libraries(ThemifyEngine PRIVATE themify_common)

add_executable(ThemifyRecovery WIN32 recovery/main.cpp)
target_link_libraries(ThemifyRecovery PRIVATE themify_common)

enable_testing()
add_executable(themify_native_tests ../tests/native/tests.cpp)
target_link_libraries(themify_native_tests PRIVATE themify_common)
target_compile_definitions(themify_native_tests PRIVATE
  ENGINE_EXE=L"$<TARGET_FILE:ThemifyEngine>" RECOVERY_EXE=L"$<TARGET_FILE:ThemifyRecovery>")
add_dependencies(themify_native_tests ThemifyEngine ThemifyRecovery)
foreach(t protocol capabilities apply_revert timeout keep busy partial retry recovery baseline mods)
  add_test(NAME ${t} COMMAND themify_native_tests ${t})
endforeach()
