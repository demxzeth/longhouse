#pragma once

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/**
 * Longhouse Native <-> Managed C ABI (Win64)
 * Version 0.1.0
 */
#define LH_ABI_VERSION 0x00000100u

typedef enum LhStatus {
    LH_OK = 0,
    LH_ERR_INVALID_ARG = -1,
    LH_ERR_NOT_FOUND = -2,
    LH_ERR_ALREADY_EXISTS = -3,
    LH_ERR_NOT_INITIALIZED = -4,
    LH_ERR_HOOK_FAILED = -5,
    LH_ERR_INTERNAL = -6
} LhStatus;

typedef enum LhLogLevel {
    LH_LOG_TRACE = 0,
    LH_LOG_DEBUG = 1,
    LH_LOG_INFO = 2,
    LH_LOG_WARN = 3,
    LH_LOG_ERROR = 4,
    LH_LOG_FATAL = 5
} LhLogLevel;

typedef enum LhHookPhase {
    LH_HOOK_PREFIX = 0,
    LH_HOOK_POSTFIX = 1
} LhHookPhase;

/* TODO - Coop: LhNetMode */

/**
 * Callback invoked for UObject::ProcessEvent hooks.
 *
 * For LH_HOOK_PREFIX:
 *   Return 0 to continue execution (subsequent prefixes and original ProcessEvent).
 *   Return non-zero to skip calling the original ProcessEvent (postfixes still run unless handled otherwise).
 * For LH_HOOK_POSTFIX:
 *   Return value is ignored (return 0).
 */
typedef int32_t (*LhProcessEventCallback)(
    void* uobject,
    void* ufunction,
    void* params,
    void* user_data);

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

typedef void (*LhGameThreadTaskCallback)(void* user_data);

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

typedef void (*LhModButtonCallback)(void* user_data);

typedef void (*LhModalClosedCallback)(int32_t completed_tour, void* user_data);

typedef void (*LhTickCallback)(float delta_seconds, void* user_data);

/**
 * Key event callback.
 * key_flags bitmask: bit 0 = is_down, bit 1 = Ctrl, bit 2 = Shift, bit 3 = Alt.
 * When key_flags == -1 (virtual_key == 0), signals FocusLost / release all held keys.
 */
typedef void (*LhKeyCallback)(int32_t virtual_key, int32_t key_flags, void* user_data);

/**
 * Text input capture event kinds.
 * 0=Char, 1=Backspace, 2=Enter, 3=Escape, 4=PasteUtf8, 5=FocusLost, 6=ArrowUp, 7=ArrowDown.
 */
typedef enum LhTextInputEventKind {
    LH_TEXT_INPUT_CHAR = 0,
    LH_TEXT_INPUT_BACKSPACE = 1,
    LH_TEXT_INPUT_ENTER = 2,
    LH_TEXT_INPUT_ESCAPE = 3,
    LH_TEXT_INPUT_PASTE_UTF8 = 4,
    LH_TEXT_INPUT_FOCUS_LOST = 5,
    LH_TEXT_INPUT_ARROW_UP = 6,
    LH_TEXT_INPUT_ARROW_DOWN = 7
} LhTextInputEventKind;

typedef void (*LhTextInputCallback)(
    int32_t event_kind,
    uint32_t char_or_vk,
    const char* utf8_payload,
    void* user_data);

/**
 * Host API table provided by native dwmapi.dll to Longhouse.Runtime.dll.
 * All strings are UTF-8 null-terminated.
 */
typedef struct LhHostApi {
    uint32_t struct_size;
    uint32_t abi_version;

    /* Logging */
    void (*log)(int32_t level, const char* category, const char* message);

    /* Module & AOB / Address Registry */
    uintptr_t (*get_game_base_address)(void);
    uintptr_t (*find_pattern)(const char* module_name, const char* ida_pattern);
    int32_t (*register_address)(const char* name, uintptr_t address);
    uintptr_t (*get_address)(const char* name);

    /* UE5 Core Globals & Reflection */
    void* (*get_gobjects)(void);
    void* (*get_gnames)(void);
    int32_t (*get_object_count)(void);
    void* (*get_object_by_index)(int32_t index);
    int32_t (*get_object_name)(void* uobject, char* buffer, int32_t buffer_size);
    int32_t (*get_object_full_name)(void* uobject, char* buffer, int32_t buffer_size);
    void* (*get_object_class)(void* uobject);
    void* (*get_class_super)(void* uclass);
    void* (*find_object)(const char* full_name);
    void* (*find_class)(const char* class_name);
    void* (*find_function)(void* uclass, const char* func_name);
    int32_t (*fname_to_string)(uint64_t fname_raw, char* buffer, int32_t buffer_size);
    uint64_t (*string_to_fname)(const char* name);
    void (*process_event)(void* uobject, void* ufunction, void* params);

    /* ProcessEvent UFunction Hooking */
    int32_t (*register_ufunction_hook)(
        const char* full_function_name,
        int32_t phase,
        int32_t priority,
        LhProcessEventCallback callback,
        void* user_data,
        uint64_t* out_handle);
    int32_t (*unregister_ufunction_hook)(uint64_t handle);

    /* Native Function Hooking */
    int32_t (*create_native_hook)(
        uintptr_t target_address,
        void* detour_fn,
        void** out_trampoline,
        uint64_t* out_handle);
    int32_t (*enable_native_hook)(uint64_t handle);
    int32_t (*disable_native_hook)(uint64_t handle);
    int32_t (*remove_native_hook)(uint64_t handle);

    /* In-Game Overlay (0.1.0) */
    int32_t (*register_overlay_mod)(
        const char* id,
        const char* name,
        const char* version,
        const char* author);
    void (*set_overlay_status)(const char* status_text);

    /* Mod Configuration Menu Settings (0.1.0) */
    int32_t (*register_mod_bool_setting)(
        const char* mod_id,
        const char* key,
        const char* label,
        int32_t default_value,
        LhModBoolChangedCallback on_changed,
        void* user_data);
    int32_t (*register_mod_float_setting)(
        const char* mod_id,
        const char* key,
        const char* label,
        float default_value,
        float min_value,
        float max_value,
        float step,
        LhModFloatChangedCallback on_changed,
        void* user_data);

    /* FProperty, FText & GameThread Dispatcher (0.1.0) */
    int32_t (*get_property_offset)(
        void* ustruct,
        const char* prop_name,
        int32_t* out_offset,
        int32_t* out_element_size);
    int32_t (*read_object_property)(
        void* uobject,
        const char* prop_name,
        void* out_buffer,
        int32_t buffer_size);
    int32_t (*write_object_property)(
        void* uobject,
        const char* prop_name,
        const void* in_buffer,
        int32_t buffer_size);
    int32_t (*string_to_ftext)(
        const char* utf8_text,
        void* out_ftext_buffer,
        int32_t buffer_size);
    int32_t (*set_widget_text)(
        void* text_block_or_widget,
        const char* utf8_text);
    int32_t (*enqueue_game_thread_task)(
        LhGameThreadTaskCallback callback,
        void* user_data);

    /* Extended MCM Settings & String/FText Inspection (0.1.0) */
    int32_t (*register_mod_string_setting)(
        const char* mod_id,
        const char* key,
        const char* label,
        const char* default_value,
        int32_t is_password,
        LhModStringChangedCallback on_changed,
        void* user_data);
    int32_t (*register_mod_dropdown_setting)(
        const char* mod_id,
        const char* key,
        const char* label,
        const char* options_pipe_delimited,
        int32_t default_index,
        LhModDropdownChangedCallback on_changed,
        void* user_data);
    int32_t (*ftext_to_string)(
        const void* ftext_ptr,
        char* out_utf8,
        int32_t buffer_size);
    int32_t (*get_widget_text)(
        void* widget,
        char* out_utf8,
        int32_t buffer_size);
    int32_t (*read_object_string_property)(
        void* uobject,
        const char* prop_name,
        char* out_utf8,
        int32_t buffer_size);

    /* UMG Creation, TArray Inspection, Diagnostics & Metadata (0.1.0) */
    void* (*create_widget)(
        void* world_context,
        void* widget_class,
        void* owning_player);
    void* (*add_child_to_panel)(
        void* panel_widget,
        void* child_widget);
    int32_t (*get_array_property_count)(
        void* uobject,
        const char* prop_name);
    void* (*get_array_property_element)(
        void* uobject,
        const char* prop_name,
        int32_t index,
        int32_t element_size);
    int32_t (*register_mod_diagnostic)(
        const char* mod_id,
        const char* mod_name,
        const char* version,
        const char* status,
        const char* error_message);
    int32_t (*export_class_metadata)(
        void* uclass,
        char* out_json,
        int32_t buffer_size);

    /* TODO - Coop: get_net_mode, get_player_count, send_inband_chat_message */

    /* Tick & Key Callbacks (0.1.0) */
    int32_t (*register_tick_callback)(LhTickCallback callback, void* user_data);
    int32_t (*register_key_callback)(LhKeyCallback callback, void* user_data);

    /* Wave 1+2 Extended Reflection, DataTable & Text Input Capture (0.1.0) */
    int32_t (*get_function_info)(
        void* ufunction,
        int32_t* out_parms_size,
        int32_t* out_num_parms,
        uint32_t* out_function_flags,
        int32_t* out_return_offset);
    int32_t (*find_live_instances)(
        void* target_uclass,
        int32_t require_persistent_level,
        void** out_objects,
        int32_t max_objects);
    int32_t (*get_array_element_info)(
        void* uobject,
        const char* prop_name,
        int32_t* out_element_size,
        void** out_inner_ustruct);
    int32_t (*read_array_element_raw)(
        void* uobject,
        const char* prop_name,
        int32_t index,
        void* out_buffer,
        int32_t buffer_size);
    int32_t (*write_object_string_property)(
        void* uobject,
        const char* prop_name,
        const char* utf8_value);
    int32_t (*find_datatable_row)(
        void* udatatable,
        uint64_t row_fname,
        void** out_row_data_ptr,
        void** out_row_ustruct);
    int32_t (*set_text_input_capture)(
        int32_t enabled,
        LhTextInputCallback callback,
        void* user_data);
    uint64_t (*fname_find_or_add)(
        const char* utf8_name,
        int32_t allow_create);
    int32_t (*export_class_metadata_ex)(
        void* uclass,
        int32_t include_super,
        char* out_json,
        int32_t buffer_size);

    /* Overlay Notifications & Banner (0.1.0) */
    void (*show_overlay_toast)(
        const char* utf8_text,
        int32_t severity,
        float duration_seconds);
    void (*set_overlay_banner)(
        const char* utf8_text,
        int32_t visible);

    /* Mod Action Buttons (0.1.0) */
    LhStatus (*register_mod_button_setting)(
        const char* mod_id,
        const char* key,
        const char* label,
        const char* category,
        const char* tooltip,
        LhModButtonCallback callback,
        void* user_data);

    /* Keyed Toasts, Modal Wizard & MCM Categories */
    void (*upsert_overlay_toast)(
        const char* key_utf8,
        const char* text_utf8,
        int32_t severity,
        float duration_sec);
    void (*dismiss_overlay_toast)(
        const char* key_utf8);
    int32_t (*show_overlay_modal)(
        const char* id_utf8,
        const char* title_utf8,
        const char* pages_delimited_utf8,
        const char* primary_btn_utf8,
        const char* close_btn_utf8,
        LhModalClosedCallback on_closed,
        void* user_data);
    void (*close_overlay_modal)(void);
    int32_t (*set_mod_setting_category)(
        const char* mod_id,
        const char* key,
        const char* category_utf8);
} LhHostApi;

/**
 * Managed entry point signatures resolved via hostfxr (UNMANAGEDCALLERSONLY_METHOD).
 *
 * Type:   Longhouse.Runtime.Bootstrap, Longhouse.Runtime
 * Method: Initialize
 */
typedef int32_t (*LhManagedInitializeFn)(
    const LhHostApi* host_api,
    const char* game_root_dir,
    const char* longhouse_dir);

/**
 * Type:   Longhouse.Runtime.Bootstrap, Longhouse.Runtime
 * Method: Shutdown
 */
typedef void (*LhManagedShutdownFn)(void);

#ifdef __cplusplus
}

static_assert(sizeof(LhHostApi) == 8 + 65 * sizeof(void*), "LhHostApi layout must have no unexpected padding on Win64");
#endif
