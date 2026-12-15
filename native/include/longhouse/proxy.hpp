#pragma once

#include <Windows.h>

namespace longhouse {

/// Initializes Longhouse native core, AOB scanner, UE5 hooks, and .NET 8 hostfxr runtime.
/// Must be called outside the DllMain loader lock.
void initialize_runtime(HMODULE self_module);

/// Shuts down managed runtime and removes hooks.
void shutdown_runtime();

} // namespace longhouse
