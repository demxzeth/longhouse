#include "longhouse/proxy.hpp"

#include "longhouse/abi.h"
#include "longhouse/aob_scanner.hpp"
#include "longhouse/hooks.hpp"
#include "longhouse/hostfxr_loader.hpp"
#include "longhouse/logger.hpp"
#include "longhouse/overlay.hpp"
#include "longhouse/ue5_types.hpp"
#include "longhouse/umg_menu.hpp"

#include <atomic>
#include <filesystem>
#include <mutex>
#include <string>

namespace {

constexpr int kDwmOrdinalBase = 100;
constexpr int kDwmOrdinalCount = 99;

std::mutex g_dwm_mutex;
HMODULE g_real_dwmapi = nullptr;
std::atomic<FARPROC> g_dwm_procs[kDwmOrdinalCount]{};

} // namespace

extern "C" void* longhouse_get_dwm_proc(int index) {
    if (index < 0 || index >= kDwmOrdinalCount) {
        return nullptr;
    }
    if (FARPROC cached = g_dwm_procs[index].load(std::memory_order_acquire); cached != nullptr) {
        return reinterpret_cast<void*>(cached);
    }

    std::lock_guard<std::mutex> lock(g_dwm_mutex);
    if (!g_real_dwmapi) {
        wchar_t sys_dir[MAX_PATH]{};
        UINT len = GetSystemDirectoryW(sys_dir, MAX_PATH);
        if (len > 0 && len < MAX_PATH) {
            std::filesystem::path real_path = std::filesystem::path(sys_dir) / L"dwmapi.dll";
            g_real_dwmapi = LoadLibraryW(real_path.c_str());
        }
    }
    FARPROC proc = g_dwm_procs[index].load(std::memory_order_relaxed);
    if (g_real_dwmapi && !proc) {
        const auto ordinal = static_cast<uintptr_t>(kDwmOrdinalBase + index);
        proc = GetProcAddress(g_real_dwmapi, reinterpret_cast<LPCSTR>(ordinal));
        g_dwm_procs[index].store(proc, std::memory_order_release);
    }
    return reinterpret_cast<void*>(proc);
}

namespace longhouse {

const LhHostApi* get_host_api();

namespace {
std::atomic<bool> g_runtime_started{false};
std::atomic<bool> g_runtime_stopped{false};
HostfxrLoader g_hostfxr;

std::filesystem::path get_module_directory(HMODULE mod) {
    wchar_t buf[MAX_PATH]{};
    DWORD len = GetModuleFileNameW(mod, buf, MAX_PATH);
    if (len == 0 || len >= MAX_PATH) {
        return std::filesystem::current_path();
    }
    return std::filesystem::path(buf).parent_path();
}
} // namespace

void initialize_runtime(HMODULE self_module) {
    if (g_runtime_started.exchange(true)) {
        return;
    }

    const auto game_dir = get_module_directory(self_module);
    const auto longhouse_dir = game_dir / "Longhouse";
    const auto log_path = longhouse_dir / "Logs" / "longhouse_native.log";

    std::error_code ec;
    std::filesystem::create_directories(game_dir / "Mods", ec);

    Logger::instance().init(log_path);
    Logger::instance().info("Core", "Longhouse native core initializing...");
    Logger::instance().info("Core", "Game dir: " + game_dir.string());

    // 1. Resolve UE5 core globals (GObjects, GNames, ProcessEvent) via AOB + AddressLibrary
    auto& addr_lib = AddressLibrary::instance();
    addr_lib.load_cache(longhouse_dir / "Data" / "addresses.json");

    if (UE5Context::instance().initialize_from_process()) {
        Logger::instance().info("UE5", "UE5 globals resolved successfully.");
    } else {
        Logger::instance().warn("UE5", "Some UE5 globals could not be resolved yet (may be resolved lazily or via managed).");
    }

    // 2. Install ProcessEvent hook if ProcessEvent address is known
    if (auto pe_addr = UE5Context::instance().process_event_address(); pe_addr != 0) {
        if (HookManager::instance().install_process_event_hook(pe_addr)) {
            Logger::instance().info("Hooks", "UObject::ProcessEvent hook installed.");
        } else {
            Logger::instance().error("Hooks", "Failed to install UObject::ProcessEvent hook.");
        }
    }

    // 2b. Initialize DX11/DX12 in-game overlay & UMG MainMenu injection
    OverlayManager::instance().set_shutdown_callback(&shutdown_runtime);
    OverlayManager::instance().set_umg_dump_path(longhouse_dir / "Logs" / "umg_dump.txt");
    OverlayManager::instance().initialize();
    UmgMenuManager::instance().initialize();

    // 3. Discover .NET 8 hostfxr and load Longhouse.Runtime.dll
    const auto runtime_dir = longhouse_dir / "Runtime";
    const auto runtime_config = runtime_dir / "Longhouse.Runtime.runtimeconfig.json";
    const auto runtime_dll = runtime_dir / "Longhouse.Runtime.dll";

    if (std::filesystem::exists(runtime_dll) && std::filesystem::exists(runtime_config)) {
        if (g_hostfxr.initialize(game_dir, runtime_config, runtime_dll)) {
            const std::string game_dir_utf8 = game_dir.u8string().empty() ? game_dir.string() : reinterpret_cast<const char*>(game_dir.u8string().c_str());
            const std::string lh_dir_utf8 = longhouse_dir.u8string().empty() ? longhouse_dir.string() : reinterpret_cast<const char*>(longhouse_dir.u8string().c_str());

            int32_t rc = g_hostfxr.invoke_initialize(get_host_api(), game_dir_utf8.c_str(), lh_dir_utf8.c_str());
            if (rc == LH_OK) {
                Logger::instance().info("Hostfxr", "Longhouse.Runtime initialized successfully.");
            } else {
                Logger::instance().error("Hostfxr", "Longhouse.Runtime Initialize returned error code: " + std::to_string(rc));
            }
        } else {
            Logger::instance().error("Hostfxr", "Failed to initialize .NET 8 hostfxr runtime.");
        }
    } else {
        Logger::instance().warn("Hostfxr", "Longhouse.Runtime.dll or runtimeconfig.json not found in " + runtime_dir.string());
    }
}

void shutdown_runtime() {
    if (g_runtime_stopped.exchange(true)) {
        return;
    }

    Logger::instance().info("Core", "Longhouse native core shutting down...");
    g_hostfxr.invoke_shutdown();
    UmgMenuManager::instance().shutdown();
    OverlayManager::instance().shutdown();
    HookManager::instance().shutdown();
    Logger::instance().shutdown();
}

} // namespace longhouse
