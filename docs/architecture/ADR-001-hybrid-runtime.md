# ADR-001: Hybrid Native C++20 & .NET 8 Runtime Architecture

- **Status:** Accepted
- **Date:** 2026-12-14
- **Target:** Medieval Dynasty (Unreal Engine 4.27+ / UE5, Windows x64 — Steam / GOG / Epic)

## Context

Medieval Dynasty is built on Unreal Engine 4.27 (`++UE4+Release-4.27`, Win64 C++), which shares the `FNamePool` / `FUObjectArray` / `FProperty` reflection model with UE5 and has no built-in managed modding runtime. To support a rich, Bannerlord/ButterLib-style C# modding ecosystem—complete with strongly typed mod APIs, dependency management, shared services, and Harmony-like patching—Longhouse must bridge native UE4.27+/UE5 memory and reflection with a modern .NET 8 managed runtime without requiring external injectors or modifying game executables on disk.

## Decision

Longhouse adopts a **hybrid two-layer runtime architecture**:

1. **Native Bootstrap via `dwmapi.dll` Proxy (`native/`)**
   - Deployed alongside the game executable (`dwmapi.dll`), forwarding all standard Desktop Window Manager exports to `%SystemRoot%\System32\dwmapi.dll` via `dwmapi.def`.
   - `DllMain` avoids heavy initialization under the OS loader lock and instead spawns a dedicated initialization worker thread (or deferred hook) to bootstrap Longhouse safely.

2. **In-Process .NET 8 Hosting via `hostfxr`**
   - The native core dynamically locates `hostfxr.dll` (from a local runtime folder or system-installed .NET 8 runtime), initializes the runtime using `Longhouse.Runtime.runtimeconfig.json`, and resolves the managed entry point in `Longhouse.Runtime.dll`.
   - Native and managed layers communicate strictly through a versioned C ABI contract defined in `native/include/longhouse/abi.h` and mirrored in `managed/src/Longhouse.Interop`.

3. **Two-Level Hooking System**
   - **Level 1 — Native & UE4.27+/UE5 (`ProcessEvent` + Native Detours):**
     - An IDA-style AOB signature scanner and pattern cache resolve core engine globals (`GObjects` / `FUObjectArray`, `FNamePool` / `GNames`, and `UObject::ProcessEvent`).
     - A native hook on `UObject::ProcessEvent` dispatches pre/post callbacks to managed `Longhouse.Patching` handlers (`[UFunctionHook]` with `Prefix` and `Postfix` semantics; `Finalizer` is managed/test-only).
     - Arbitrary native function addresses can also be hooked through the C ABI detour table.
   - **Level 2 — Managed (`Longhouse.Patching`):**
     - Provides `ManagedPatchRegistry` (`[ManagedPatch]`, `[ManagedPrefix]`, `[ManagedPostfix]`, `[ManagedFinalizer]`) with an extensible `IManagedPatchBackend` interface and zero third-party managed DLL dependencies.

4. **Dynamic UE4.27+/UE5 Reflection & Typed C# SDK Generator (`Longhouse.UE5`)**
   - `Longhouse.UE5` exposes managed wrappers over `UObject`, `UClass`, `UFunction`, `FName`, and `FProperty` using the native reflection pointers passed across the C ABI (compatible with UE 4.27's `FNamePool` / `FUObjectArray` / `FProperty` model as well as UE5).
   - An integrated SDK Dumper inspects live reflection metadata to generate strongly typed C# bindings (`Longhouse.SDK.MedievalDynasty`), giving modders IntelliSense and compile-time safety without manual offset hunting.

5. **Mod Packaging, Loading & Shared Services (`Longhouse.Core` & `Longhouse.Butter`)**
   - Mods live in `<GameBinDir>/Mods/<ModId>/` (auto-created on first launch) and declare metadata in `mod.json` (`id`, `name`, `version`, `dependencies`, `entryAssembly`, `entryType`).
   - `Longhouse.Core` validates manifests, performs topological dependency sorting, loads mod assemblies, and drives `IMod` / `ModBase` lifecycle callbacks.
   - `Longhouse.Butter` provides ButterLib-inspired shared services: `EventBus`, `ModPersistence` / save data, `Localization`, `Input` / hotkeys, and `GameLifecycle` (e.g., season/world events).

## Consequences

### Positive
- **Zero-touch installation:** Drop-in `dwmapi.dll` + `Longhouse/` directory works across Steam, GOG, and Epic builds without patching game binaries.
- **Resilience across game updates:** AOB scanning + pattern caching + runtime UE5 reflection decouple mods from brittle hardcoded struct offsets.
- **Ergonomic mod development:** Mod authors write C# (.NET 8) with dependency resolution, shared services, and typed SDKs rather than raw C++ detours.

### Trade-offs & Mitigations
- **ABI surface discipline:** Crossing the native/managed boundary requires strict blittable struct layouts and explicit lifetime rules. Mitigated by `static_assert` checks in C++ and layout tests in `Longhouse.Tests`, documented in [native-managed-abi.md](native-managed-abi.md).
- **Loader lock & thread safety:** Initializing .NET or hooking UE5 inside `DllMain` can deadlock. Mitigated by deferring initialization to a worker thread outside the loader lock.
- **ProcessEvent overhead:** Every Blueprint/UE5 RPC call passes through `ProcessEvent`. Mitigated by fast native hash/set filtering so unhooked `UFunction` calls incur minimal overhead before crossing into managed code.
