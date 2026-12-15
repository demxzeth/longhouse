#include "longhouse/proxy.hpp"

#include <Windows.h>

namespace {

DWORD WINAPI init_thread_proc(LPVOID param) {
    auto self_module = static_cast<HMODULE>(param);
    longhouse::initialize_runtime(self_module);
    return 0;
}

} // namespace

BOOL APIENTRY DllMain(HMODULE hModule, DWORD ul_reason_for_call, LPVOID /*lpReserved*/) {
    switch (ul_reason_for_call) {
        case DLL_PROCESS_ATTACH: {
            DisableThreadLibraryCalls(hModule);
            HANDLE thread = CreateThread(nullptr, 0, init_thread_proc, hModule, 0, nullptr);
            if (thread != nullptr) {
                CloseHandle(thread);
            }
            break;
        }
        case DLL_PROCESS_DETACH: {
            // Do not call shutdown_runtime() inside DllMain(DLL_PROCESS_DETACH) due to loader lock hazards;
            // the OS safely reclaims process resources on unload/exit.
            break;
        }
        default:
            break;
    }
    return TRUE;
}
