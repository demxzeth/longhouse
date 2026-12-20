# Native <-> Managed C ABI Specification

- **Header:** `native/include/longhouse/abi.h`
- **Managed Counterpart:** `managed/src/Longhouse.Interop`
- **ABI Version:** `LH_ABI_VERSION` = `0x00000100u` (introduced in v0.1.0, retained unchanged in v0.2.0)
- **Target:** Windows x64 (`Win64`), C linkage (`extern "C"`), UTF-8 null-terminated strings (`const char*` / `char*`).

---

## 1. Initialization & Shutdown Handshake

1. The native `dwmapi.dll` proxy spawns an initialization worker thread outside the `DllMain` loader lock.
2. Native discovers `hostfxr.dll`, initializes the .NET 8 runtime using `Longhouse.Runtime.runtimeconfig.json`, and resolves two `[UnmanagedCallersOnly]` entry points on `Longhouse.Runtime.Bootstrap, Longhouse.Runtime`:

```c
// Type: Longhouse.Runtime.Bootstrap, Longhouse.Runtime
// Method: Initialize
typedef int32_t (*LhManagedInitializeFn)(
    const LhHostApi* host_api,
    const char* game_root_dir,
    const char* longhouse_dir);

// Type: Longhouse.Runtime.Bootstrap, Longhouse.Runtime
// Method: Shutdown
typedef void (*LhManagedShutdownFn)(void);
```

3. Native populates `LhHostApi` with `struct_size = sizeof(LhHostApi)` and `abi_version = LH_ABI_VERSION`, then calls `Initialize(&host_api, game_root_dir, longhouse_dir)`.
4. Managed validates `host_api != nullptr`, `struct_size == sizeof(LhHostApi)`, and `abi_version == LH_ABI_VERSION`, returning `LH_OK` (`0`) on success or a negative `LhStatus` code on failure.
5. `LhManagedShutdownFn` (`Shutdown()`) is resolved for explicit teardown, while `DllMain(DLL_PROCESS_DETACH)` intentionally skips heavy shutdown work under the OS loader lock so process exit cannot deadlock.

---

## 2. Enums

All enums are `int32_t`-sized on Win64.

### `LhStatus`
| Name | Value | Meaning |
|---|---:|---|
| `LH_OK` | `0` | Success |
| `LH_ERR_INVALID_ARG` | `-1` | Invalid pointer, size, or parameter |
| `LH_ERR_NOT_FOUND` | `-2` | Target pattern, object, class, or hook not found |
| `LH_ERR_ALREADY_EXISTS` | `-3` | Duplicate registration |
| `LH_ERR_NOT_INITIALIZED` | `-4` | Subsystem not yet initialized |
| `LH_ERR_HOOK_FAILED` | `-5` | Native detour or `ProcessEvent` hook creation failed |
| `LH_ERR_INTERNAL` | `-6` | Unexpected internal error |

### `LhLogLevel`
| Name | Value |
|---|---:|
| `LH_LOG_TRACE` | `0` |
| `LH_LOG_DEBUG` | `1` |
| `LH_LOG_INFO` | `2` |
| `LH_LOG_WARN` | `3` |
| `LH_LOG_ERROR` | `4` |
| `LH_LOG_FATAL` | `5` |

### `LhHookPhase`
| Name | Value |
|---|---:|
| `LH_HOOK_PREFIX` | `0` |
| `LH_HOOK_POSTFIX` | `1` |

### `LhTextInputEventKind`
| Name | Value | Meaning |
|---|---:|---|
| `LH_TEXT_INPUT_CHAR` | `0` | Unicode character (`WM_CHAR`) |
| `LH_TEXT_INPUT_BACKSPACE` | `1` | Backspace key |
| `LH_TEXT_INPUT_ENTER` | `2` | Enter / Return key |
| `LH_TEXT_INPUT_ESCAPE` | `3` | Escape key |
| `LH_TEXT_INPUT_PASTE_UTF8` | `4` | Clipboard paste (`utf8_payload` contains UTF-8 text) |
| `LH_TEXT_INPUT_FOCUS_LOST` | `5` | Window lost focus (`WM_KILLFOCUS`) |
| `LH_TEXT_INPUT_ARROW_UP` | `6` | Up arrow key |
| `LH_TEXT_INPUT_ARROW_DOWN` | `7` | Down arrow key |

---

## 3. `LhHostApi` Table (`464` bytes on Win64)

`LhHostApi` is verified at compile time with:
```c
static_assert(sizeof(LhHostApi) == 8 + 57 * sizeof(void*),
    "LhHostApi layout must have no unexpected padding on Win64");
```

### UTF-8 Buffer Return Semantics (`snprintf`-style)
Functions that write a null-terminated UTF-8 string into a caller-supplied `(char* buffer, int32_t buffer_size)` (such as `get_object_name`, `get_object_full_name`, `fname_to_string`, `ftext_to_string`, `get_widget_text`, `read_object_string_property`, `export_class_metadata`, and `export_class_metadata_ex`) follow `snprintf` length semantics:
- On success, they return the **full untruncated UTF-8 byte length** (excluding the null terminator), or `< 0` (`LhStatus`) on error.
- If the return value `needed >= buffer_size`, the output was truncated to fit `buffer_size - 1` bytes + NUL; callers (such as `NativeHostBridge.ReadUtf8Buffer`) allocate `needed + 1` bytes and re-invoke to retrieve the complete string.

### Header Fields
| Field | Type | Description |
|---|---|---|
| `struct_size` | `uint32_t` | `sizeof(LhHostApi)` (`464` on Win64) |
| `abi_version` | `uint32_t` | `LH_ABI_VERSION` (`0x00000100u`) |

### Logging
| Field | Signature | Description |
|---|---|---|
| `log` | `void (*)(int32_t level, const char* category, const char* message)` | Emit a log message to the native logger |

### Module & AOB / Address Registry
| Field | Signature | Description |
|---|---|---|
| `get_game_base_address` | `uintptr_t (*)(void)` | Base address of the main game module |
| `find_pattern` | `uintptr_t (*)(const char* module_name, const char* ida_pattern)` | Scan module memory using IDA-style pattern (e.g. `"48 8B 05 ? ? ? ?"`) |
| `register_address` | `int32_t (*)(const char* name, uintptr_t address)` | Register a named resolved address in the native cache |
| `get_address` | `uintptr_t (*)(const char* name)` | Retrieve a previously registered address (`0` if not found) |

### UE5 Core Globals & Reflection
| Field | Signature | Description |
|---|---|---|
| `get_gobjects` | `void* (*)(void)` | Pointer to UE5 `GUObjectArray` |
| `get_gnames` | `void* (*)(void)` | Pointer to UE5 `FNamePool` |
| `get_object_count` | `int32_t (*)(void)` | Total number of objects in `GUObjectArray` |
| `get_object_by_index` | `void* (*)(int32_t index)` | `UObject*` at index (`nullptr` if invalid/null) |
| `get_object_name` | `int32_t (*)(void* uobject, char* buffer, int32_t buffer_size)` | Write short `UObject` name as UTF-8; returns bytes written or `< 0` on error |
| `get_object_full_name` | `int32_t (*)(void* uobject, char* buffer, int32_t buffer_size)` | Write full `UObject` path/name as UTF-8; returns bytes written or `< 0` on error |
| `get_object_class` | `void* (*)(void* uobject)` | Return `UClass*` of `uobject` |
| `get_class_super` | `void* (*)(void* uclass)` | Return super `UClass*` (`UStruct*`) of `uclass` |
| `find_object` | `void* (*)(const char* full_name)` | Find `UObject*` by full name |
| `find_class` | `void* (*)(const char* class_name)` | Find `UClass*` by name |
| `find_function` | `void* (*)(void* uclass, const char* func_name)` | Find `UFunction*` on `uclass` |
| `fname_to_string` | `int32_t (*)(uint64_t fname_raw, char* buffer, int32_t buffer_size)` | Convert packed `FName` (`uint64_t`) to UTF-8 |
| `string_to_fname` | `uint64_t (*)(const char* name)` | Look up or create packed `FName` (`uint64_t`) from UTF-8 |
| `process_event` | `void (*)(void* uobject, void* ufunction, void* params)` | Invoke `UObject::ProcessEvent` directly |

### `UObject::ProcessEvent` Hooks
```c
typedef int32_t (*LhProcessEventCallback)(
    void* uobject,
    void* ufunction,
    void* params,
    void* user_data);
```
- **`LH_HOOK_PREFIX` (`0`):** Return `0` to continue to subsequent prefix hooks and the original `ProcessEvent`. Return non-zero to skip the original `ProcessEvent` call (postfixes still run unless handled otherwise).
- **`LH_HOOK_POSTFIX` (`1`):** Return value is ignored (return `0`).

| Field | Signature | Description |
|---|---|---|
| `register_ufunction_hook` | `int32_t (*)(const char* full_function_name, int32_t phase, int32_t priority, LhProcessEventCallback callback, void* user_data, uint64_t* out_handle)` | Register a `ProcessEvent` hook on a `UFunction` |
| `unregister_ufunction_hook` | `int32_t (*)(uint64_t handle)` | Unregister a `UFunction` hook by handle |

### Native Function Hooks
| Field | Signature | Description |
|---|---|---|
| `create_native_hook` | `int32_t (*)(uintptr_t target_address, void* detour_fn, void** out_trampoline, uint64_t* out_handle)` | Create a native detour at `target_address` |
| `enable_native_hook` | `int32_t (*)(uint64_t handle)` | Enable a created native hook |
| `disable_native_hook` | `int32_t (*)(uint64_t handle)` | Disable an active native hook |
| `remove_native_hook` | `int32_t (*)(uint64_t handle)` | Disable and destroy a native hook |

### In-Game Overlay
| Field | Signature | Description |
|---|---|---|
| `register_overlay_mod` | `int32_t (*)(const char* id, const char* name, const char* version, const char* author)` | Register a loaded mod for display in the in-game DX11/D3D11On12 Mods overlay |
| `set_overlay_status` | `void (*)(const char* status_text)` | Set the status line displayed in the in-game Mods overlay |

### Mod Configuration Menu Settings
```c
typedef void (*LhModBoolChangedCallback)(
    const char* mod_id,
    const char* key,
    int32_t new_value,
    void* user_data);

typedef void (*LhModFloatChangedCallback)(
    const char* mod_id,
    const char* key,
    float new_value,
    void* user_data);
```

| Field | Signature | Description |
|---|---|---|
| `register_mod_bool_setting` | `int32_t (*)(const char* mod_id, const char* key, const char* label, int32_t default_value, LhModBoolChangedCallback on_changed, void* user_data)` | Register a boolean (checkbox) setting for a mod in the UMG Mod Menu |
| `register_mod_float_setting` | `int32_t (*)(const char* mod_id, const char* key, const char* label, float default_value, float min_value, float max_value, float step, LhModFloatChangedCallback on_changed, void* user_data)` | Register a float (slider) setting for a mod in the UMG Mod Menu |

### `FProperty`, `FText` & GameThread Dispatcher
```c
typedef void (*LhGameThreadTaskCallback)(void* user_data);
```

| Field | Signature | Description |
|---|---|---|
| `get_property_offset` | `int32_t (*)(void* ustruct, const char* prop_name, int32_t* out_offset, int32_t* out_element_size)` | Look up `FProperty` offset and element size on a `UStruct` / `UClass` |
| `read_object_property` | `int32_t (*)(void* uobject, const char* prop_name, void* out_buffer, int32_t buffer_size)` | Read a property value from `uobject` into `out_buffer` (handles `FBoolProperty` bitfields safely via `ByteOffset` / `FieldMask`) |
| `write_object_property` | `int32_t (*)(void* uobject, const char* prop_name, const void* in_buffer, int32_t buffer_size)` | Write a property value from `in_buffer` into `uobject` (preserves sibling bits on `FBoolProperty` bitfields) |
| `string_to_ftext` | `int32_t (*)(const char* utf8_text, void* out_ftext_buffer, int32_t buffer_size)` | Convert UTF-8 text into a 24-byte UE4.27/UE5 `FText` via `UKismetTextLibrary::Conv_StringToText` |
| `set_widget_text` | `int32_t (*)(void* text_block_or_widget, const char* utf8_text)` | Set UTF-8 text on a `UTextBlock` or widget exposing `SetText` / `SetNPCText` |
| `enqueue_game_thread_task` | `int32_t (*)(LhGameThreadTaskCallback callback, void* user_data)` | Queue a callback to be drained safely on the UE Game Thread during `ProcessEvent` |

### Extended MCM Settings & String/FText Inspection
```c
typedef void (*LhModStringChangedCallback)(
    const char* mod_id,
    const char* key,
    const char* new_value,
    void* user_data);

typedef void (*LhModDropdownChangedCallback)(
    const char* mod_id,
    const char* key,
    int32_t new_index,
    const char* new_option,
    void* user_data);
```

| Field | Signature | Description |
|---|---|---|
| `register_mod_string_setting` | `int32_t (*)(const char* mod_id, const char* key, const char* label, const char* default_value, int32_t is_password, LhModStringChangedCallback on_changed, void* user_data)` | Register a string setting (with optional password masking) in the UMG Mod Menu |
| `register_mod_dropdown_setting` | `int32_t (*)(const char* mod_id, const char* key, const char* label, const char* options_pipe_delimited, int32_t default_index, LhModDropdownChangedCallback on_changed, void* user_data)` | Register a pipe-delimited dropdown/selector setting in the UMG Mod Menu |
| `ftext_to_string` | `int32_t (*)(const void* ftext_ptr, char* out_utf8, int32_t buffer_size)` | Convert a 24-byte UE `FText` into UTF-8 via `UKismetTextLibrary::Conv_TextToString` |
| `get_widget_text` | `int32_t (*)(void* widget, char* out_utf8, int32_t buffer_size)` | Read UTF-8 text from a widget exposing `GetText` (`UTextBlock`, `UEditableTextBox`, etc.) |
| `read_object_string_property` | `int32_t (*)(void* uobject, const char* prop_name, char* out_utf8, int32_t buffer_size)` | Read an `FText` (24B) or `FString` (16B) `FProperty` from `uobject` as UTF-8 |

### UMG Creation, `TArray` Inspection, Diagnostics & Metadata
| Field | Signature | Description |
|---|---|---|
| `create_widget` | `void* (*)(void* world_context, void* widget_class, void* owning_player)` | Instantiate a UMG `UUserWidget` via `UWidgetBlueprintLibrary::Create` |
| `add_child_to_panel` | `void* (*)(void* panel_widget, void* child_widget)` | Add a child widget to a `UPanelWidget` (`AddChildToVerticalBox` / `AddChildToCanvas` / `AddChild`) and return the `UPanelSlot*` |
| `get_array_property_count` | `int32_t (*)(void* uobject, const char* prop_name)` | Read `TArray::Num` at `prop_offset + 8` |
| `get_array_property_element` | `void* (*)(void* uobject, const char* prop_name, int32_t index, int32_t element_size)` | Return element pointer `Data + index * element_size` (or dereferenced `void*` when `element_size == 8`) |
| `register_mod_diagnostic` | `int32_t (*)(const char* mod_id, const char* mod_name, const char* version, const char* status, const char* error_message)` | Report mod load status (`Loaded`, `MissingDependency`, `CycleDetected`, `Failed`) to the UMG Mod Menu |
| `export_class_metadata` | `int32_t (*)(void* uclass, char* out_json, int32_t buffer_size)` | Export `UClass` metadata (`name`, `super`, `properties`, `functions`) as UTF-8 JSON |

<!-- TODO - Coop: get_net_mode, get_player_count, send_inband_chat_message -->

### Tick & Key Callbacks
```c
typedef void (*LhTickCallback)(float delta_seconds, void* user_data);

// key_flags bitmask: bit 0 = is_down, bit 1 = Ctrl, bit 2 = Shift, bit 3 = Alt.
// When key_flags == -1 (virtual_key == 0), signals FocusLost / release all held keys.
typedef void (*LhKeyCallback)(int32_t virtual_key, int32_t key_flags, void* user_data);
```

| Field | Signature | Description |
|---|---|---|
| `register_tick_callback` | `int32_t (*)(LhTickCallback callback, void* user_data)` | Register a ~60 Hz Game Thread tick callback invoked from `ProcessEvent` |
| `register_key_callback` | `int32_t (*)(LhKeyCallback callback, void* user_data)` | Register a keyboard event callback (`WM_KEYDOWN` / `WM_KEYUP` with `key_flags` bitmask, plus `WM_KILLFOCUS` with `key_flags == -1`) |

### Wave 1+2 Extended Reflection, DataTable & Text Input Capture
```c
typedef void (*LhTextInputCallback)(
    int32_t event_kind,
    uint32_t char_or_vk,
    const char* utf8_payload,
    void* user_data);
```

| Field | Signature | Description |
|---|---|---|
| `get_function_info` | `int32_t (*)(void* ufunction, int32_t* out_parms_size, int32_t* out_num_parms, uint32_t* out_function_flags, int32_t* out_return_offset)` | Inspect a `UFunction` to query auto-computed `ParmsSize` (for safe `ProcessEvent` parameter buffers), parameter count, `FunctionFlags`, and `ReturnValueOffset` |
| `find_live_instances` | `int32_t (*)(void* target_uclass, int32_t require_persistent_level, void** out_objects, int32_t max_objects)` | Enumerate live non-CDO `UObject*` instances of `target_uclass` (optionally filtered to `PersistentLevel`), returning total count found |
| `get_array_element_info` | `int32_t (*)(void* uobject, const char* prop_name, int32_t* out_element_size, void** out_inner_ustruct)` | Query `FArrayProperty::Inner` element byte size and inner `UStruct*` (when elements are `FStructProperty`) |
| `read_array_element_raw` | `int32_t (*)(void* uobject, const char* prop_name, int32_t index, void* out_buffer, int32_t buffer_size)` | Copy raw bytes of element `index` from a `TArray` property into `out_buffer` |
| `write_object_string_property` | `int32_t (*)(void* uobject, const char* prop_name, const char* utf8_value)` | Write a UTF-8 string into an `FText` or `FString` `FProperty` on `uobject` |
| `find_datatable_row` | `int32_t (*)(void* udatatable, uint64_t row_fname, void** out_row_data_ptr, void** out_row_ustruct)` | Look up a row by packed `FName` in a `UDataTable` (`RowMap`), returning the raw row struct pointer and `RowStruct` `UStruct*` |
| `set_text_input_capture` | `int32_t (*)(int32_t enabled, LhTextInputCallback callback, void* user_data)` | Enable or disable exclusive `WndProc` text-input capture (`WM_CHAR`, `WM_KEYDOWN`, Ctrl+V paste, `WM_KILLFOCUS`) |
| `fname_find_or_add` | `uint64_t (*)(const char* utf8_name, int32_t allow_create)` | Look up a packed `FName` (`uint64_t`) from UTF-8; when `allow_create != 0`, allocates in `FNamePool` if absent |
| `export_class_metadata_ex` | `int32_t (*)(void* uclass, int32_t include_super, char* out_json, int32_t buffer_size)` | Export `UClass` metadata as UTF-8 JSON (`snprintf` length semantics), optionally walking the full `SuperStruct` inheritance chain when `include_super != 0` |
