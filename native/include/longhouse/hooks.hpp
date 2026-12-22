#pragma once

#include "longhouse/abi.h"

#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <functional>
#include <mutex>
#include <string>
#include <string_view>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace longhouse {

struct UObject;
struct UFunction;

class HookManager {
public:
    using OriginalProcessEventFn = void(*)(void* obj, void* func, void* params);
    using FunctionNameResolver = std::function<std::string(void* ufunction)>;

    static HookManager& instance();

    /// Installs the native hook on UObject::ProcessEvent.
    bool install_process_event_hook(uintptr_t process_event_addr);

    /// Shuts down all hooks (ProcessEvent + native hooks).
    void shutdown();

    /// Registers a UFunction hook (Prefix or Postfix). Higher priority runs first.
    LhStatus register_ufunction_hook(
        std::string_view function_name,
        LhHookPhase phase,
        int32_t priority,
        LhProcessEventCallback callback,
        void* user_data,
        uint64_t* out_handle);

    LhStatus unregister_ufunction_hook(uint64_t handle);

    /// Dispatches registered Prefix/Postfix hooks around an original ProcessEvent call.
    /// Exposed for unit testing and called by the native ProcessEvent detour.
    void dispatch_process_event(
        void* obj,
        void* func,
        void* params,
        OriginalProcessEventFn original);

    /// Overrides how UFunction pointers are mapped to names (used in unit tests).
    void set_function_name_resolver(FunctionNameResolver resolver);
    void clear_ufunction_hooks();

    /// Native function hooking
    LhStatus create_native_hook(
        uintptr_t target_address,
        void* detour_fn,
        void** out_trampoline,
        uint64_t* out_handle);
    LhStatus enable_native_hook(uint64_t handle);
    LhStatus disable_native_hook(uint64_t handle);
    LhStatus remove_native_hook(uint64_t handle);

    /// Enqueues a task to execute on the UE4/UE5 Game Thread during ProcessEvent.
    LhStatus enqueue_game_thread_task(LhGameThreadTaskCallback callback, void* user_data);
    void drain_game_thread_tasks();

    /// Game Thread identity and Tick/Key/TextInput reverse callbacks.
    void set_game_thread_id(uint32_t thread_id);
    LhStatus register_tick_callback(LhTickCallback callback, void* user_data);
    LhStatus register_key_callback(LhKeyCallback callback, void* user_data);
    void dispatch_key_event(int32_t virtual_key, int32_t key_flags);

    LhStatus set_text_input_capture(bool enabled, LhTextInputCallback callback, void* user_data);
    bool is_text_input_captured() const;
    void dispatch_text_input_event(int32_t event_kind, uint32_t char_or_vk, const char* utf8_payload);

private:
    HookManager() = default;
    ~HookManager();

    struct GameThreadTask {
        LhGameThreadTaskCallback callback = nullptr;
        void* user_data = nullptr;
    };

    struct UFunctionHookEntry {
        uint64_t handle = 0;
        std::string function_name;
        LhHookPhase phase = LH_HOOK_PREFIX;
        int32_t priority = 0;
        LhProcessEventCallback callback = nullptr;
        void* user_data = nullptr;
    };

    struct NativeHookEntry {
        uint64_t handle = 0;
        uintptr_t target = 0;
        void* detour = nullptr;
        void* trampoline = nullptr;
        bool enabled = false;
        std::vector<uint8_t> original_bytes;
    };

    void ensure_native_backend_init();

    std::mutex ufunc_mutex_;
    uint64_t next_ufunc_handle_ = 1;
    std::vector<UFunctionHookEntry> ufunc_hooks_;
    std::unordered_set<void*> unhooked_ufunc_cache_;
    FunctionNameResolver name_resolver_;
    std::atomic<bool> has_custom_name_resolver_{false};
    std::mutex ufunc_dispatch_mutex_;
    std::condition_variable ufunc_dispatch_cv_;
    int32_t active_ufunc_dispatches_ = 0;

    std::mutex native_mutex_;
    bool native_backend_initialized_ = false;
    uint64_t next_native_handle_ = 1;
    uint64_t process_event_hook_handle_ = 0;
    std::unordered_map<uint64_t, NativeHookEntry> native_hooks_;

    std::mutex task_mutex_;
    std::vector<GameThreadTask> game_thread_tasks_;
    std::atomic<uint32_t> game_thread_id_{0};

    std::mutex callback_mutex_;
    LhTickCallback tick_callback_ = nullptr;
    void* tick_user_data_ = nullptr;
    bool tick_has_prev_ = false;
    std::chrono::steady_clock::time_point last_tick_time_{};
    LhKeyCallback key_callback_ = nullptr;
    void* key_user_data_ = nullptr;
    std::atomic<bool> text_input_captured_{false};
    LhTextInputCallback text_input_callback_ = nullptr;
    void* text_input_user_data_ = nullptr;
};

} // namespace longhouse
