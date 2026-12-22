#include "longhouse/hooks.hpp"

#include "longhouse/logger.hpp"
#include "longhouse/overlay.hpp"
#include "longhouse/ue5_types.hpp"
#include "longhouse/umg_menu.hpp"

#include <Windows.h>
#include <algorithm>
#include <atomic>
#include <cstring>

#ifdef LONGHOUSE_HAS_MINHOOK
#include <MinHook.h>
#endif

namespace longhouse {

namespace {

using ProcessEventNativeFn = void(__fastcall*)(void* obj, void* func, void* params);
std::atomic<ProcessEventNativeFn> g_original_process_event{nullptr};

void __fastcall process_event_detour(void* obj, void* func, void* params) {
    HookManager::instance().dispatch_process_event(
        obj,
        func,
        params,
        [](void* o, void* f, void* p) {
            if (auto orig = g_original_process_event.load(std::memory_order_acquire)) {
                orig(o, f, p);
            }
        });
}

constexpr size_t kX64AbsJumpSize = 14; // FF 25 00 00 00 00 [8-byte addr]

struct BoolGuard {
    bool& flag;
    explicit BoolGuard(bool& f) : flag(f) { flag = true; }
    ~BoolGuard() { flag = false; }
};

void write_abs_jump(uint8_t* dst, uintptr_t target) {
    dst[0] = 0xFF;
    dst[1] = 0x25;
    dst[2] = 0x00;
    dst[3] = 0x00;
    dst[4] = 0x00;
    dst[5] = 0x00;
    std::memcpy(dst + 6, &target, sizeof(target));
}

/// Computes the length of one x64 instruction for common function prologues.
/// Returns 0 if the instruction is unknown or RIP-relative/branch (unsafe to copy verbatim).
size_t decode_x64_prologue_insn_len(const uint8_t* p) {
    size_t len = 0;
    // Optional REX prefix (0x40..0x4F)
    if ((p[len] & 0xF0) == 0x40) {
        ++len;
    }

    const uint8_t op = p[len++];
    // push r64 / pop r64 (0x50..0x5F) or nop (0x90) or ret (0xC3)
    if ((op >= 0x50 && op <= 0x5F) || op == 0x90) {
        return len;
    }

    // Two-operand ModRM instructions: mov (89/8B), lea (8D), xor (33), test (85), sub/add imm (81/83)
    if (op == 0x89 || op == 0x8B || op == 0x8D || op == 0x33 || op == 0x85 || op == 0x81 || op == 0x83) {
        const uint8_t modrm = p[len++];
        const uint8_t mod = (modrm >> 6) & 0x03;
        const uint8_t rm = modrm & 0x07;

        // RIP-relative [rip + disp32] (mod == 0 && rm == 5) is unsafe to relocate verbatim
        if (mod == 0 && rm == 5) {
            return 0;
        }
        // SIB byte present when mod != 3 && rm == 4
        if (mod != 3 && rm == 4) {
            const uint8_t sib = p[len++];
            if (mod == 0 && (sib & 0x07) == 5) {
                len += 4; // disp32
            }
        }
        if (mod == 1) {
            len += 1; // disp8
        } else if (mod == 2) {
            len += 4; // disp32
        }

        if (op == 0x83) {
            len += 1; // imm8
        } else if (op == 0x81) {
            len += 4; // imm32
        }
        return len;
    }

    return 0;
}

/// Measures a whole-instruction prologue length >= min_bytes.
/// Returns 0 if an unknown or RIP-relative/branch instruction is encountered before min_bytes.
size_t measure_x64_prologue(const uint8_t* code, size_t min_bytes) {
    size_t total = 0;
    while (total < min_bytes) {
        size_t insn_len = decode_x64_prologue_insn_len(code + total);
        if (insn_len == 0) {
            return 0;
        }
        total += insn_len;
    }
    return total;
}

} // namespace

HookManager& HookManager::instance() {
    static HookManager inst;
    return inst;
}

HookManager::~HookManager() {
    shutdown();
}

void HookManager::ensure_native_backend_init() {
    if (native_backend_initialized_) {
        return;
    }
#ifdef LONGHOUSE_HAS_MINHOOK
    MH_Initialize();
#endif
    native_backend_initialized_ = true;
}

bool HookManager::install_process_event_hook(uintptr_t process_event_addr) {
    if (process_event_addr == 0) {
        return false;
    }

    void* trampoline = nullptr;
    uint64_t handle = 0;
    if (create_native_hook(
            process_event_addr,
            reinterpret_cast<void*>(&process_event_detour),
            &trampoline,
            &handle) != LH_OK) {
        return false;
    }

    g_original_process_event.store(reinterpret_cast<ProcessEventNativeFn>(trampoline), std::memory_order_release);
    if (enable_native_hook(handle) != LH_OK) {
        remove_native_hook(handle);
        g_original_process_event.store(nullptr, std::memory_order_release);
        return false;
    }

    process_event_hook_handle_ = handle;
    return true;
}

void HookManager::shutdown() {
    {
        std::lock_guard<std::mutex> lock(ufunc_mutex_);
        ufunc_hooks_.clear();
        unhooked_ufunc_cache_.clear();
    }
    if (GetCurrentThreadId() != game_thread_id_.load(std::memory_order_acquire)) {
        std::unique_lock<std::mutex> dlock(ufunc_dispatch_mutex_);
        ufunc_dispatch_cv_.wait(dlock, [this] { return active_ufunc_dispatches_ == 0; });
    }

    std::lock_guard<std::mutex> lock(native_mutex_);
    if (!native_backend_initialized_) {
        return;
    }

#ifdef LONGHOUSE_HAS_MINHOOK
    MH_DisableHook(MH_ALL_HOOKS);
    MH_Uninitialize();
#else
    for (auto& [id, entry] : native_hooks_) {
        if (entry.enabled && entry.target != 0 && !entry.original_bytes.empty()) {
            DWORD old_prot = 0;
            const size_t sz = entry.original_bytes.size();
            if (VirtualProtect(reinterpret_cast<void*>(entry.target), sz, PAGE_EXECUTE_READWRITE, &old_prot)) {
                std::memcpy(reinterpret_cast<void*>(entry.target), entry.original_bytes.data(), sz);
                VirtualProtect(reinterpret_cast<void*>(entry.target), sz, old_prot, &old_prot);
                FlushInstructionCache(GetCurrentProcess(), reinterpret_cast<void*>(entry.target), sz);
            }
        }
        if (entry.trampoline) {
            VirtualFree(entry.trampoline, 0, MEM_RELEASE);
        }
    }
#endif

    native_hooks_.clear();
    process_event_hook_handle_ = 0;
    g_original_process_event.store(nullptr, std::memory_order_release);
    native_backend_initialized_ = false;
}

LhStatus HookManager::register_ufunction_hook(
    std::string_view function_name,
    LhHookPhase phase,
    int32_t priority,
    LhProcessEventCallback callback,
    void* user_data,
    uint64_t* out_handle) {
    if (function_name.empty() || !callback || !out_handle) {
        return LH_ERR_INVALID_ARG;
    }

    std::string normalized_name(function_name);
    std::replace(normalized_name.begin(), normalized_name.end(), ':', '.');

    std::lock_guard<std::mutex> lock(ufunc_mutex_);
    const uint64_t handle = next_ufunc_handle_++;
    ufunc_hooks_.push_back(UFunctionHookEntry{
        handle,
        std::move(normalized_name),
        phase,
        priority,
        callback,
        user_data
    });

    // Keep sorted by descending priority (stable order for equal priority)
    std::stable_sort(ufunc_hooks_.begin(), ufunc_hooks_.end(), [](const UFunctionHookEntry& a, const UFunctionHookEntry& b) {
        return a.priority > b.priority;
    });
    unhooked_ufunc_cache_.clear();

    *out_handle = handle;
    return LH_OK;
}

LhStatus HookManager::unregister_ufunction_hook(uint64_t handle) {
    if (handle == 0) {
        return LH_ERR_INVALID_ARG;
    }

    {
        std::lock_guard<std::mutex> lock(ufunc_mutex_);
        auto it = std::remove_if(ufunc_hooks_.begin(), ufunc_hooks_.end(), [handle](const UFunctionHookEntry& e) {
            return e.handle == handle;
        });

        if (it == ufunc_hooks_.end()) {
            return LH_ERR_NOT_FOUND;
        }

        ufunc_hooks_.erase(it, ufunc_hooks_.end());
        unhooked_ufunc_cache_.clear();
    }

    if (GetCurrentThreadId() != game_thread_id_.load(std::memory_order_acquire)) {
        std::unique_lock<std::mutex> dlock(ufunc_dispatch_mutex_);
        ufunc_dispatch_cv_.wait(dlock, [this] { return active_ufunc_dispatches_ == 0; });
    }

    return LH_OK;
}

void HookManager::set_function_name_resolver(FunctionNameResolver resolver) {
    std::lock_guard<std::mutex> lock(ufunc_mutex_);
    has_custom_name_resolver_.store(static_cast<bool>(resolver), std::memory_order_release);
    name_resolver_ = std::move(resolver);
    unhooked_ufunc_cache_.clear();
}

void HookManager::clear_ufunction_hooks() {
    std::lock_guard<std::mutex> lock(ufunc_mutex_);
    ufunc_hooks_.clear();
    unhooked_ufunc_cache_.clear();
}

void HookManager::dispatch_process_event(
    void* obj,
    void* func,
    void* params,
    OriginalProcessEventFn original) {
    const uint32_t cur_tid = GetCurrentThreadId();
    uint32_t expected_tid = 0;
    if (game_thread_id_.load(std::memory_order_relaxed) == 0) {
        game_thread_id_.compare_exchange_strong(expected_tid, cur_tid, std::memory_order_acq_rel);
    }
    const bool is_game_thread = (cur_tid == game_thread_id_.load(std::memory_order_acquire));

    if (is_game_thread) {
        drain_game_thread_tasks();

        thread_local bool g_in_tick = false;
        if (!g_in_tick) {
            LhTickCallback tick_cb = nullptr;
            void* tick_ud = nullptr;
            float delta_sec = 0.0f;
            {
                std::lock_guard<std::mutex> lock(callback_mutex_);
                if (tick_callback_) {
                    const auto now = std::chrono::steady_clock::now();
                    if (!tick_has_prev_) {
                        tick_has_prev_ = true;
                        last_tick_time_ = now;
                        tick_cb = tick_callback_;
                        tick_ud = tick_user_data_;
                        delta_sec = 0.016f;
                    } else {
                        const auto elapsed = std::chrono::duration<float>(now - last_tick_time_).count();
                        if (elapsed >= (1.0f / 60.0f)) {
                            last_tick_time_ = now;
                            tick_cb = tick_callback_;
                            tick_ud = tick_user_data_;
                            delta_sec = elapsed;
                        }
                    }
                }
            }
            if (tick_cb) {
                BoolGuard guard(g_in_tick);
                tick_cb(delta_sec, tick_ud);
            }
        }
    }

    if (!func) {
        if (original) original(obj, func, params);
        return;
    }

    if (!has_custom_name_resolver_.load(std::memory_order_acquire)) {
        static std::atomic<bool> s_logged_first_pe{false};
        if (!s_logged_first_pe.exchange(true, std::memory_order_relaxed)) {
            Logger::instance().info("Hooks", "First ProcessEvent entered.");
        }
        if (is_game_thread) {
            OverlayManager::instance().maybe_run_umg_dump_on_game_thread(obj, func);
            UmgMenuManager::instance().process_pending_actions();
        }
    }

    std::vector<UFunctionHookEntry> matching_prefixes;
    std::vector<UFunctionHookEntry> matching_postfixes;
    bool has_active_dispatch = false;

    {
        std::lock_guard<std::mutex> lock(ufunc_mutex_);
        if (!ufunc_hooks_.empty() && unhooked_ufunc_cache_.find(func) == unhooked_ufunc_cache_.end()) {
            std::string full_name;
            std::string short_name;

            if (name_resolver_) {
                full_name = name_resolver_(func);
                short_name = full_name;
            } else {
                auto* ufunc = static_cast<const UObject*>(func);
                full_name = UE5Context::instance().get_object_full_name(ufunc);
                short_name = UE5Context::instance().get_object_name(ufunc);
            }
            std::replace(full_name.begin(), full_name.end(), ':', '.');
            std::replace(short_name.begin(), short_name.end(), ':', '.');

            for (const auto& entry : ufunc_hooks_) {
                if (entry.function_name == full_name || entry.function_name == short_name) {
                    if (entry.phase == LH_HOOK_PREFIX) {
                        matching_prefixes.push_back(entry);
                    } else {
                        matching_postfixes.push_back(entry);
                    }
                }
            }

            if (matching_prefixes.empty() && matching_postfixes.empty()) {
                unhooked_ufunc_cache_.insert(func);
            } else {
                std::lock_guard<std::mutex> dlock(ufunc_dispatch_mutex_);
                ++active_ufunc_dispatches_;
                has_active_dispatch = true;
            }
        }
    }

    struct ActiveDispatchGuard {
        std::mutex& mtx;
        std::condition_variable& cv;
        int32_t& count;
        bool active;
        ~ActiveDispatchGuard() {
            if (!active) return;
            {
                std::lock_guard<std::mutex> dlock(mtx);
                --count;
            }
            cv.notify_all();
        }
    } dispatch_guard{ufunc_dispatch_mutex_, ufunc_dispatch_cv_, active_ufunc_dispatches_, has_active_dispatch};

    bool skip_original = false;
    for (const auto& prefix : matching_prefixes) {
        if (prefix.callback(obj, func, params, prefix.user_data) != 0) {
            skip_original = true;
        }
    }

    if (!skip_original && original) {
        original(obj, func, params);
    }

    for (const auto& postfix : matching_postfixes) {
        postfix.callback(obj, func, params, postfix.user_data);
    }
}

LhStatus HookManager::create_native_hook(
    uintptr_t target_address,
    void* detour_fn,
    void** out_trampoline,
    uint64_t* out_handle) {
    if (target_address == 0 || !detour_fn || !out_handle) {
        return LH_ERR_INVALID_ARG;
    }

    std::lock_guard<std::mutex> lock(native_mutex_);
    ensure_native_backend_init();

    NativeHookEntry entry{};
    entry.handle = next_native_handle_++;
    entry.target = target_address;
    entry.detour = detour_fn;

#ifdef LONGHOUSE_HAS_MINHOOK
    void* orig = nullptr;
    if (MH_CreateHook(reinterpret_cast<void*>(target_address), detour_fn, &orig) != MH_OK) {
        return LH_ERR_HOOK_FAILED;
    }
    entry.trampoline = orig;
    if (out_trampoline) {
        *out_trampoline = orig;
    }
#else
    // Standalone x64 detour: copy whole prologue instructions (>= 14 bytes) into trampoline
    const size_t prologue_len = measure_x64_prologue(
        reinterpret_cast<const uint8_t*>(target_address), kX64AbsJumpSize);
    if (prologue_len == 0) {
        Logger::instance().error("Hooks", "Standalone x64 detour refused unsafe/RIP-relative prologue.");
        return LH_ERR_HOOK_FAILED;
    }
    entry.original_bytes.resize(prologue_len);
    std::memcpy(entry.original_bytes.data(), reinterpret_cast<const void*>(target_address), prologue_len);

    auto* stub = static_cast<uint8_t*>(
        VirtualAlloc(nullptr, prologue_len + kX64AbsJumpSize, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE));
    if (!stub) {
        return LH_ERR_HOOK_FAILED;
    }
    std::memcpy(stub, entry.original_bytes.data(), prologue_len);
    write_abs_jump(stub + prologue_len, target_address + prologue_len);
    FlushInstructionCache(GetCurrentProcess(), stub, prologue_len + kX64AbsJumpSize);

    entry.trampoline = stub;
    if (out_trampoline) {
        *out_trampoline = stub;
    }
#endif

    native_hooks_[entry.handle] = std::move(entry);
    *out_handle = entry.handle;
    return LH_OK;
}

LhStatus HookManager::enable_native_hook(uint64_t handle) {
    std::lock_guard<std::mutex> lock(native_mutex_);
    auto it = native_hooks_.find(handle);
    if (it == native_hooks_.end()) {
        return LH_ERR_NOT_FOUND;
    }
    if (it->second.enabled) {
        return LH_OK;
    }

#ifdef LONGHOUSE_HAS_MINHOOK
    if (MH_EnableHook(reinterpret_cast<void*>(it->second.target)) != MH_OK) {
        return LH_ERR_HOOK_FAILED;
    }
#else
    DWORD old_prot = 0;
    if (!VirtualProtect(reinterpret_cast<void*>(it->second.target), kX64AbsJumpSize, PAGE_EXECUTE_READWRITE, &old_prot)) {
        return LH_ERR_HOOK_FAILED;
    }
    write_abs_jump(reinterpret_cast<uint8_t*>(it->second.target), reinterpret_cast<uintptr_t>(it->second.detour));
    VirtualProtect(reinterpret_cast<void*>(it->second.target), kX64AbsJumpSize, old_prot, &old_prot);
    FlushInstructionCache(GetCurrentProcess(), reinterpret_cast<void*>(it->second.target), kX64AbsJumpSize);
#endif

    it->second.enabled = true;
    return LH_OK;
}

LhStatus HookManager::disable_native_hook(uint64_t handle) {
    std::lock_guard<std::mutex> lock(native_mutex_);
    auto it = native_hooks_.find(handle);
    if (it == native_hooks_.end()) {
        return LH_ERR_NOT_FOUND;
    }
    if (!it->second.enabled) {
        return LH_OK;
    }

#ifdef LONGHOUSE_HAS_MINHOOK
    if (MH_DisableHook(reinterpret_cast<void*>(it->second.target)) != MH_OK) {
        return LH_ERR_HOOK_FAILED;
    }
#else
    DWORD old_prot = 0;
    const size_t sz = it->second.original_bytes.size();
    if (!VirtualProtect(reinterpret_cast<void*>(it->second.target), sz, PAGE_EXECUTE_READWRITE, &old_prot)) {
        return LH_ERR_HOOK_FAILED;
    }
    std::memcpy(reinterpret_cast<void*>(it->second.target), it->second.original_bytes.data(), sz);
    VirtualProtect(reinterpret_cast<void*>(it->second.target), sz, old_prot, &old_prot);
    FlushInstructionCache(GetCurrentProcess(), reinterpret_cast<void*>(it->second.target), sz);
#endif

    it->second.enabled = false;
    return LH_OK;
}

LhStatus HookManager::remove_native_hook(uint64_t handle) {
    std::lock_guard<std::mutex> lock(native_mutex_);
    auto it = native_hooks_.find(handle);
    if (it == native_hooks_.end()) {
        return LH_ERR_NOT_FOUND;
    }

#ifdef LONGHOUSE_HAS_MINHOOK
    MH_RemoveHook(reinterpret_cast<void*>(it->second.target));
#else
    if (it->second.enabled) {
        DWORD old_prot = 0;
        const size_t sz = it->second.original_bytes.size();
        if (VirtualProtect(reinterpret_cast<void*>(it->second.target), sz, PAGE_EXECUTE_READWRITE, &old_prot)) {
            std::memcpy(reinterpret_cast<void*>(it->second.target), it->second.original_bytes.data(), sz);
            VirtualProtect(reinterpret_cast<void*>(it->second.target), sz, old_prot, &old_prot);
            FlushInstructionCache(GetCurrentProcess(), reinterpret_cast<void*>(it->second.target), sz);
        }
    }
    if (it->second.trampoline) {
        VirtualFree(it->second.trampoline, 0, MEM_RELEASE);
    }
#endif

    native_hooks_.erase(it);
    return LH_OK;
}

LhStatus HookManager::enqueue_game_thread_task(LhGameThreadTaskCallback callback, void* user_data) {
    if (!callback) {
        return LH_ERR_INVALID_ARG;
    }
    std::lock_guard<std::mutex> lock(task_mutex_);
    game_thread_tasks_.push_back(GameThreadTask{callback, user_data});
    return LH_OK;
}

void HookManager::drain_game_thread_tasks() {
    thread_local bool g_draining_tasks = false;
    if (g_draining_tasks) {
        return;
    }

    std::vector<GameThreadTask> local_tasks;
    {
        std::lock_guard<std::mutex> lock(task_mutex_);
        if (game_thread_tasks_.empty()) {
            return;
        }
        local_tasks.swap(game_thread_tasks_);
    }

    BoolGuard guard(g_draining_tasks);
    for (const auto& task : local_tasks) {
        if (task.callback) {
            task.callback(task.user_data);
        }
    }
}

void HookManager::set_game_thread_id(uint32_t thread_id) {
    if (thread_id != 0) {
        game_thread_id_.store(thread_id, std::memory_order_release);
    }
}

LhStatus HookManager::register_tick_callback(LhTickCallback callback, void* user_data) {
    if (!callback) {
        return LH_ERR_INVALID_ARG;
    }
    std::lock_guard<std::mutex> lock(callback_mutex_);
    tick_callback_ = callback;
    tick_user_data_ = user_data;
    tick_has_prev_ = false;
    return LH_OK;
}

LhStatus HookManager::register_key_callback(LhKeyCallback callback, void* user_data) {
    if (!callback) {
        return LH_ERR_INVALID_ARG;
    }
    std::lock_guard<std::mutex> lock(callback_mutex_);
    key_callback_ = callback;
    key_user_data_ = user_data;
    return LH_OK;
}

void HookManager::dispatch_key_event(int32_t virtual_key, int32_t key_flags) {
    LhKeyCallback cb = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(callback_mutex_);
        cb = key_callback_;
        ud = key_user_data_;
    }
    if (cb) {
        cb(virtual_key, key_flags, ud);
    }
}

LhStatus HookManager::set_text_input_capture(bool enabled, LhTextInputCallback callback, void* user_data) {
    if (enabled && !callback) {
        return LH_ERR_INVALID_ARG;
    }
    std::lock_guard<std::mutex> lock(callback_mutex_);
    if (enabled) {
        text_input_callback_ = callback;
        text_input_user_data_ = user_data;
        text_input_captured_.store(true, std::memory_order_release);
    } else {
        text_input_captured_.store(false, std::memory_order_release);
        text_input_callback_ = nullptr;
        text_input_user_data_ = nullptr;
    }
    return LH_OK;
}

bool HookManager::is_text_input_captured() const {
    return text_input_captured_.load(std::memory_order_acquire);
}

void HookManager::dispatch_text_input_event(int32_t event_kind, uint32_t char_or_vk, const char* utf8_payload) {
    if (!text_input_captured_.load(std::memory_order_acquire)) {
        return;
    }
    LhTextInputCallback cb = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(callback_mutex_);
        if (text_input_captured_.load(std::memory_order_relaxed)) {
            cb = text_input_callback_;
            ud = text_input_user_data_;
        }
    }
    if (cb) {
        cb(event_kind, char_or_vk, utf8_payload, ud);
    }
}

} // namespace longhouse
