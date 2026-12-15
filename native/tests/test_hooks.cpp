#include "test_harness.hpp"
#include "longhouse/hooks.hpp"

#include <Windows.h>
#include <array>
#include <cstring>
#include <string>
#include <vector>

using namespace longhouse;

namespace {

struct TraceState {
    std::vector<std::string> events;
    bool skip_original = false;
};

int32_t prefix_high(void*, void*, void*, void* ud) {
    auto* state = static_cast<TraceState*>(ud);
    state->events.push_back("prefix_high");
    return state->skip_original ? 1 : 0;
}

int32_t prefix_low(void*, void*, void*, void* ud) {
    auto* state = static_cast<TraceState*>(ud);
    state->events.push_back("prefix_low");
    return 0;
}

int32_t postfix_cb(void*, void*, void*, void* ud) {
    auto* state = static_cast<TraceState*>(ud);
    state->events.push_back("postfix");
    return 0;
}

TraceState* g_orig_trace = nullptr;
void mock_original_pe(void*, void*, void*) {
    if (g_orig_trace) {
        g_orig_trace->events.push_back("original");
    }
}

} // namespace

LH_TEST(process_event_hooks_run_in_priority_order_and_respect_skip) {
    auto& mgr = HookManager::instance();
    mgr.clear_ufunction_hooks();
    mgr.set_function_name_resolver([](void*) {
        return std::string("Function /Game/Test.Actor:OnTick");
    });

    TraceState state;
    g_orig_trace = &state;

    uint64_t h_low = 0, h_high = 0, h_post = 0;
    LH_ASSERT_EQ(mgr.register_ufunction_hook("Function /Game/Test.Actor:OnTick", LH_HOOK_PREFIX, 10, &prefix_low, &state, &h_low), LH_OK);
    LH_ASSERT_EQ(mgr.register_ufunction_hook("Function /Game/Test.Actor:OnTick", LH_HOOK_PREFIX, 100, &prefix_high, &state, &h_high), LH_OK);
    LH_ASSERT_EQ(mgr.register_ufunction_hook("Function /Game/Test.Actor:OnTick", LH_HOOK_POSTFIX, 0, &postfix_cb, &state, &h_post), LH_OK);

    void* dummy_func = reinterpret_cast<void*>(0x1234);

    // 1. Normal execution: prefix_high -> prefix_low -> original -> postfix
    mgr.dispatch_process_event(nullptr, dummy_func, nullptr, &mock_original_pe);
    LH_ASSERT_EQ(state.events.size(), static_cast<size_t>(4));
    LH_ASSERT_EQ(state.events[0], std::string("prefix_high"));
    LH_ASSERT_EQ(state.events[1], std::string("prefix_low"));
    LH_ASSERT_EQ(state.events[2], std::string("original"));
    LH_ASSERT_EQ(state.events[3], std::string("postfix"));

    // 2. Skip original when prefix_high returns non-zero
    state.events.clear();
    state.skip_original = true;
    mgr.dispatch_process_event(nullptr, dummy_func, nullptr, &mock_original_pe);
    LH_ASSERT_EQ(state.events.size(), static_cast<size_t>(3));
    LH_ASSERT_EQ(state.events[0], std::string("prefix_high"));
    LH_ASSERT_EQ(state.events[1], std::string("prefix_low"));
    LH_ASSERT_EQ(state.events[2], std::string("postfix"));

    // 3. Unregister prefix_high
    LH_ASSERT_EQ(mgr.unregister_ufunction_hook(h_high), LH_OK);
    LH_ASSERT_EQ(mgr.unregister_ufunction_hook(h_high), LH_ERR_NOT_FOUND);

    state.events.clear();
    mgr.dispatch_process_event(nullptr, dummy_func, nullptr, &mock_original_pe);
    LH_ASSERT_EQ(state.events.size(), static_cast<size_t>(3));
    LH_ASSERT_EQ(state.events[0], std::string("prefix_low"));
    LH_ASSERT_EQ(state.events[1], std::string("original"));
    LH_ASSERT_EQ(state.events[2], std::string("postfix"));

    mgr.clear_ufunction_hooks();
    mgr.set_function_name_resolver(nullptr);
    g_orig_trace = nullptr;
}

LH_TEST(enqueue_game_thread_task_drains_during_process_event) {
    auto& mgr = HookManager::instance();
    mgr.clear_ufunction_hooks();
    mgr.set_function_name_resolver([](void*) { return std::string("TestFunc"); });

    LH_ASSERT_EQ(mgr.enqueue_game_thread_task(nullptr, nullptr), LH_ERR_INVALID_ARG);

    std::vector<int> order;
    auto cb1 = [](void* ud) {
        auto* vec = static_cast<std::vector<int>*>(ud);
        vec->push_back(1);
    };
    auto cb2 = [](void* ud) {
        auto* vec = static_cast<std::vector<int>*>(ud);
        vec->push_back(2);
    };

    LH_ASSERT_EQ(mgr.enqueue_game_thread_task(cb1, &order), LH_OK);
    LH_ASSERT_EQ(mgr.enqueue_game_thread_task(cb2, &order), LH_OK);
    LH_ASSERT_EQ(order.size(), static_cast<size_t>(0));

    void* dummy_func = reinterpret_cast<void*>(0x1234);
    mgr.dispatch_process_event(nullptr, dummy_func, nullptr, nullptr);

    LH_ASSERT_EQ(order.size(), static_cast<size_t>(2));
    LH_ASSERT_EQ(order[0], 1);
    LH_ASSERT_EQ(order[1], 2);

    // Second dispatch should have nothing left to drain
    order.clear();
    mgr.dispatch_process_event(nullptr, dummy_func, nullptr, nullptr);
    LH_ASSERT_EQ(order.size(), static_cast<size_t>(0));

    mgr.set_function_name_resolver(nullptr);
}

LH_TEST(ufunction_hook_normalizes_colon_and_dot_separators) {
    auto& mgr = HookManager::instance();
    mgr.clear_ufunction_hooks();
    mgr.set_function_name_resolver([](void*) {
        return std::string("Function /Game/Blueprints/UI/Dialogue/UI_Dialogue.UI_Dialogue_C.InitDialogue");
    });

    int calls = 0;
    auto cb = [](void*, void*, void*, void* ud) -> int32_t {
        ++(*static_cast<int*>(ud));
        return 0;
    };

    uint64_t handle = 0;
    LH_ASSERT_EQ(
        mgr.register_ufunction_hook(
            "Function /Game/Blueprints/UI/Dialogue/UI_Dialogue.UI_Dialogue_C:InitDialogue",
            LH_HOOK_POSTFIX,
            0,
            cb,
            &calls,
            &handle),
        LH_OK);

    void* dummy_func = reinterpret_cast<void*>(0x5678);
    mgr.dispatch_process_event(nullptr, dummy_func, nullptr, nullptr);
    LH_ASSERT_EQ(calls, 1);

    mgr.clear_ufunction_hooks();
    mgr.set_function_name_resolver(nullptr);
}

namespace {
using TestAddFn = int(*)(int);
TestAddFn g_trampoline_add = nullptr;

int detour_add(int x) {
    return g_trampoline_add ? (g_trampoline_add(x) + 100) : -1;
}
} // namespace

LH_TEST(native_hook_create_enable_trampoline_and_remove) {
    // Allocate a clean x64 function (>= 16 bytes of NOPs + mov eax, ecx; add eax, 1; ret)
    const std::array<uint8_t, 20> code = {
        0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90,
        0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90,
        0x89, 0xC8,       // mov eax, ecx
        0x83, 0xC0, 0x01  // add eax, 1
    };
    auto* mem = static_cast<uint8_t*>(
        VirtualAlloc(nullptr, 64, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE));
    LH_ASSERT_TRUE(mem != nullptr);
    std::memcpy(mem, code.data(), code.size());
    mem[code.size()] = 0xC3; // ret
    FlushInstructionCache(GetCurrentProcess(), mem, 64);

    auto target_fn = reinterpret_cast<TestAddFn>(mem);
    LH_ASSERT_EQ(target_fn(5), 6);

    auto& mgr = HookManager::instance();
    void* tramp = nullptr;
    uint64_t handle = 0;
    LH_ASSERT_EQ(
        mgr.create_native_hook(reinterpret_cast<uintptr_t>(mem), reinterpret_cast<void*>(&detour_add), &tramp, &handle),
        LH_OK);
    LH_ASSERT_TRUE(tramp != nullptr);
    g_trampoline_add = reinterpret_cast<TestAddFn>(tramp);

    LH_ASSERT_EQ(mgr.enable_native_hook(handle), LH_OK);
    LH_ASSERT_EQ(target_fn(5), 106);

    LH_ASSERT_EQ(mgr.disable_native_hook(handle), LH_OK);
    LH_ASSERT_EQ(target_fn(5), 6);

    LH_ASSERT_EQ(mgr.remove_native_hook(handle), LH_OK);
    g_trampoline_add = nullptr;
    VirtualFree(mem, 0, MEM_RELEASE);
}

LH_TEST(tick_callback_fires_during_process_event) {
    auto& mgr = HookManager::instance();
    mgr.set_game_thread_id(GetCurrentThreadId());
    mgr.set_function_name_resolver([](void*) { return std::string("TickTestFunc"); });

    struct TickState {
        int count = 0;
        float last_dt = 0.0f;
    } state;

    auto tick_cb = [](float dt, void* ud) {
        auto* st = static_cast<TickState*>(ud);
        ++st->count;
        st->last_dt = dt;
    };

    LH_ASSERT_EQ(mgr.register_tick_callback(nullptr, nullptr), LH_ERR_INVALID_ARG);
    LH_ASSERT_EQ(mgr.register_tick_callback(tick_cb, &state), LH_OK);

    void* dummy_func = reinterpret_cast<void*>(0x1234);
    mgr.dispatch_process_event(nullptr, dummy_func, nullptr, nullptr);
    LH_ASSERT_EQ(state.count, 1);
    LH_ASSERT_TRUE(state.last_dt > 0.0f);

    mgr.set_function_name_resolver(nullptr);
}
