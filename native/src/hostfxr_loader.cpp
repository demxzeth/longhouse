#include "longhouse/hostfxr_loader.hpp"
#include "longhouse/logger.hpp"

#include <algorithm>
#include <cstdlib>
#include <sstream>
#include <string>
#include <vector>

namespace longhouse {

namespace {

using hostfxr_handle = void*;

enum hostfxr_delegate_type {
    hdt_com_activation = 0,
    hdt_load_in_memory_assembly = 1,
    hdt_winrt_activation = 2,
    hdt_com_register = 3,
    hdt_com_unregister = 4,
    hdt_load_assembly_and_get_function_pointer = 5,
    hdt_get_function_pointer = 6,
};

using hostfxr_initialize_for_runtime_config_fn = int32_t(__cdecl*)(
    const wchar_t* runtime_config_path,
    const void* parameters,
    hostfxr_handle* host_context_handle);

using hostfxr_get_runtime_delegate_fn = int32_t(__cdecl*)(
    const hostfxr_handle host_context_handle,
    hostfxr_delegate_type type,
    void** delegate);

using hostfxr_close_fn = int32_t(__cdecl*)(const hostfxr_handle host_context_handle);

using load_assembly_and_get_function_pointer_fn = int32_t(__stdcall*)(
    const wchar_t* assembly_path,
    const wchar_t* type_name,
    const wchar_t* method_name,
    const wchar_t* delegate_type_name,
    void* reserved,
    void** delegate);

const wchar_t* const kUnmanagedCallersOnlyMethod = reinterpret_cast<const wchar_t*>(-1);

struct SemVer {
    int major = 0;
    int minor = 0;
    int patch = 0;
    bool valid = false;

    bool operator<(const SemVer& other) const {
        if (major != other.major) return major < other.major;
        if (minor != other.minor) return minor < other.minor;
        return patch < other.patch;
    }
};

SemVer parse_semver(const std::string& name) {
    SemVer v{};
    char dot1 = 0, dot2 = 0;
    std::istringstream iss(name);
    if (iss >> v.major >> dot1 >> v.minor >> dot2 >> v.patch) {
        if (dot1 == '.' && dot2 == '.') {
            v.valid = true;
        }
    }
    return v;
}

std::optional<std::filesystem::path> find_best_hostfxr_in_fxr_dir(const std::filesystem::path& fxr_dir) {
    std::error_code ec;
    if (!std::filesystem::exists(fxr_dir, ec) || !std::filesystem::is_directory(fxr_dir, ec)) {
        return std::nullopt;
    }

    struct Candidate {
        SemVer ver;
        std::filesystem::path dll_path;
    };
    std::vector<Candidate> candidates;

    for (const auto& entry : std::filesystem::directory_iterator(fxr_dir, ec)) {
        if (!entry.is_directory(ec)) continue;
        auto ver = parse_semver(entry.path().filename().string());
        if (!ver.valid || ver.major < 8) continue;

        auto dll = entry.path() / "hostfxr.dll";
        if (std::filesystem::exists(dll, ec)) {
            candidates.push_back({ver, dll});
        }
    }

    if (candidates.empty()) {
        return std::nullopt;
    }

    // Prefer .NET 8.x first, then highest version >= 8
    auto best = std::max_element(candidates.begin(), candidates.end(), [](const Candidate& a, const Candidate& b) {
        bool a_is_8 = (a.ver.major == 8);
        bool b_is_8 = (b.ver.major == 8);
        if (a_is_8 != b_is_8) return !a_is_8; // prefer 8.x
        return a.ver < b.ver;
    });

    return best->dll_path;
}

} // namespace

HostfxrLoader::~HostfxrLoader() {
    if (host_context_ && hostfxr_module_) {
        auto close_fn = reinterpret_cast<hostfxr_close_fn>(
            GetProcAddress(hostfxr_module_, "hostfxr_close"));
        if (close_fn) {
            close_fn(host_context_);
        }
        host_context_ = nullptr;
    }
    if (hostfxr_module_) {
        FreeLibrary(hostfxr_module_);
        hostfxr_module_ = nullptr;
    }
}

std::optional<std::filesystem::path> HostfxrLoader::discover_hostfxr(const std::filesystem::path& game_dir) {
    std::error_code ec;

    // 1. Local bundled hostfxr in Longhouse/Runtime or game_dir/dotnet
    const auto local_direct = game_dir / "Longhouse" / "Runtime" / "hostfxr.dll";
    if (std::filesystem::exists(local_direct, ec)) {
        return local_direct;
    }
    if (auto p = find_best_hostfxr_in_fxr_dir(game_dir / "dotnet" / "host" / "fxr")) {
        return p;
    }

    // 2. DOTNET_ROOT environment variable
    if (const wchar_t* dotnet_root = _wgetenv(L"DOTNET_ROOT"); dotnet_root && *dotnet_root) {
        if (auto p = find_best_hostfxr_in_fxr_dir(std::filesystem::path(dotnet_root) / "host" / "fxr")) {
            return p;
        }
    }

    // 3. ProgramFiles\dotnet\host\fxr
    if (const wchar_t* prog_files = _wgetenv(L"ProgramFiles"); prog_files && *prog_files) {
        if (auto p = find_best_hostfxr_in_fxr_dir(std::filesystem::path(prog_files) / "dotnet" / "host" / "fxr")) {
            return p;
        }
    }

    return std::nullopt;
}

bool HostfxrLoader::initialize(
    const std::filesystem::path& game_dir,
    const std::filesystem::path& runtime_config_path,
    const std::filesystem::path& runtime_dll_path) {
    auto hostfxr_path = discover_hostfxr(game_dir);
    if (!hostfxr_path) {
        Logger::instance().error("Hostfxr", "Could not locate .NET 8+ hostfxr.dll.");
        return false;
    }

    Logger::instance().info("Hostfxr", "Loading hostfxr from: " + hostfxr_path->string());
    hostfxr_module_ = LoadLibraryW(hostfxr_path->c_str());
    if (!hostfxr_module_) {
        Logger::instance().error("Hostfxr", "LoadLibraryW failed for hostfxr.dll.");
        return false;
    }

    auto init_for_cfg = reinterpret_cast<hostfxr_initialize_for_runtime_config_fn>(
        GetProcAddress(hostfxr_module_, "hostfxr_initialize_for_runtime_config"));
    auto get_delegate = reinterpret_cast<hostfxr_get_runtime_delegate_fn>(
        GetProcAddress(hostfxr_module_, "hostfxr_get_runtime_delegate"));

    if (!init_for_cfg || !get_delegate) {
        Logger::instance().error("Hostfxr", "Missing required hostfxr exports.");
        return false;
    }

    int32_t rc = init_for_cfg(runtime_config_path.c_str(), nullptr, &host_context_);
    if (rc < 0 || !host_context_) {
        Logger::instance().error("Hostfxr", "hostfxr_initialize_for_runtime_config failed with rc=" + std::to_string(rc));
        return false;
    }

    void* load_asm_raw = nullptr;
    rc = get_delegate(host_context_, hdt_load_assembly_and_get_function_pointer, &load_asm_raw);
    if (rc != 0 || !load_asm_raw) {
        Logger::instance().error("Hostfxr", "Failed to get hdt_load_assembly_and_get_function_pointer.");
        return false;
    }

    auto load_asm = reinterpret_cast<load_assembly_and_get_function_pointer_fn>(load_asm_raw);

    const wchar_t* type_name = L"Longhouse.Runtime.Bootstrap, Longhouse.Runtime";
    void* init_ptr = nullptr;
    rc = load_asm(
        runtime_dll_path.c_str(),
        type_name,
        L"Initialize",
        kUnmanagedCallersOnlyMethod,
        nullptr,
        &init_ptr);

    if (rc != 0 || !init_ptr) {
        Logger::instance().error("Hostfxr", "Failed to resolve Longhouse.Runtime.Bootstrap::Initialize.");
        return false;
    }
    init_fn_ = reinterpret_cast<LhManagedInitializeFn>(init_ptr);

    void* shutdown_ptr = nullptr;
    rc = load_asm(
        runtime_dll_path.c_str(),
        type_name,
        L"Shutdown",
        kUnmanagedCallersOnlyMethod,
        nullptr,
        &shutdown_ptr);
    if (rc == 0 && shutdown_ptr) {
        shutdown_fn_ = reinterpret_cast<LhManagedShutdownFn>(shutdown_ptr);
    }

    return true;
}

int32_t HostfxrLoader::invoke_initialize(
    const LhHostApi* host_api,
    const char* game_root_dir,
    const char* longhouse_dir) {
    if (!init_fn_) {
        return LH_ERR_NOT_INITIALIZED;
    }
    return init_fn_(host_api, game_root_dir, longhouse_dir);
}

void HostfxrLoader::invoke_shutdown() {
    if (shutdown_fn_) {
        shutdown_fn_();
        shutdown_fn_ = nullptr;
    }
}

} // namespace longhouse
