#pragma once

#include "longhouse/abi.h"
#include <Windows.h>
#include <filesystem>
#include <optional>

namespace longhouse {

class HostfxrLoader {
public:
    HostfxrLoader() = default;
    ~HostfxrLoader();

    HostfxrLoader(const HostfxrLoader&) = delete;
    HostfxrLoader& operator=(const HostfxrLoader&) = delete;

    /// Discovers hostfxr.dll (preferring .NET 8+), initializes the CLR with runtime_config_path,
    /// and resolves Initialize / Shutdown from runtime_dll_path.
    bool initialize(
        const std::filesystem::path& game_dir,
        const std::filesystem::path& runtime_config_path,
        const std::filesystem::path& runtime_dll_path);

    int32_t invoke_initialize(
        const LhHostApi* host_api,
        const char* game_root_dir,
        const char* longhouse_dir);

    void invoke_shutdown();

    /// Discovers the best matching hostfxr.dll path without loading it (testable).
    static std::optional<std::filesystem::path> discover_hostfxr(const std::filesystem::path& game_dir);

private:
    HMODULE hostfxr_module_ = nullptr;
    void* host_context_ = nullptr;
    LhManagedInitializeFn init_fn_ = nullptr;
    LhManagedShutdownFn shutdown_fn_ = nullptr;
};

} // namespace longhouse
