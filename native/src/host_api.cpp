#include "longhouse/abi.h"
#include "longhouse/aob_scanner.hpp"
#include "longhouse/hooks.hpp"
#include "longhouse/logger.hpp"
#include "longhouse/overlay.hpp"
#include "longhouse/ue5_types.hpp"

#include <Windows.h>
#include <algorithm>
#include <cstdio>
#include <cstring>
#include <sstream>
#include <string>
#include <vector>

namespace longhouse {

namespace {

bool is_valid_user_ptr(const void* ptr) {
    const auto addr = reinterpret_cast<uintptr_t>(ptr);
    return addr > 0x10000ULL && addr < 0x7FFFFFFFFFFFULL && (addr & 0x7ULL) == 0;
}

bool is_valid_user_ptr_2byte(const void* ptr) {
    const auto addr = reinterpret_cast<uintptr_t>(ptr);
    return addr > 0x10000ULL && addr < 0x7FFFFFFFFFFFULL && (addr & 0x1ULL) == 0;
}

bool seh_is_live_uobject(const UObject* obj) {
    if (!is_valid_user_ptr(obj)) {
        return false;
    }
    void** vt = nullptr;
    UClass* cls = nullptr;
    int32_t idx = -1;
    __try {
        vt = obj->VTable;
        cls = obj->ClassPrivate;
        idx = obj->InternalIndex;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
    if (!is_valid_user_ptr(vt) || !is_valid_user_ptr(cls)) {
        return false;
    }
    auto& ue = UE5Context::instance();
    if (FUObjectArray* gobj = ue.gobjects()) {
        int32_t count = 0;
        UObject* at_idx = nullptr;
        __try {
            count = gobj->ObjObjects.NumElements;
            if (idx >= 0 && idx < count) {
                at_idx = gobj->ObjObjects.get_by_index(idx);
            }
        } __except (EXCEPTION_EXECUTE_HANDLER) {
            return false;
        }
        if (count > 0 && at_idx != obj) {
            return false;
        }
    }
    return true;
}

bool seh_read_uobject_basic(const UObject* obj, FName* out_name, UClass** out_cls, UObject** out_outer) {
    if (!is_valid_user_ptr(obj)) {
        return false;
    }
    __try {
        if (out_name) *out_name = obj->NamePrivate;
        if (out_cls) *out_cls = obj->ClassPrivate;
        if (out_outer) *out_outer = obj->OuterPrivate;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_read_fname_entry(const FNamePool* pool, FName name, char* out_buf, size_t out_cap) {
    if (!is_valid_user_ptr(pool) || !out_buf || out_cap == 0) {
        return false;
    }
    FNameEntryHeader hdr{};
    char ansi_tmp[1024]{};
    wchar_t wide_tmp[1024]{};
    bool ok = false;
    __try {
        const FNameEntry* entry = pool->get_entry(name.ComparisonIndex);
        if (is_valid_user_ptr_2byte(entry)) {
            hdr = entry->Header;
            if (hdr.Len > 0 && hdr.Len < 1024) {
                if (!hdr.bIsWide) {
                    std::memcpy(ansi_tmp, entry->AnsiName, hdr.Len);
                } else {
                    std::memcpy(wide_tmp, entry->WideName, static_cast<size_t>(hdr.Len) * sizeof(wchar_t));
                }
                ok = true;
            }
        }
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        ok = false;
    }
    if (!ok) {
        out_buf[0] = '\0';
        return false;
    }
    size_t written = 0;
    if (!hdr.bIsWide) {
        written = (std::min)(static_cast<size_t>(hdr.Len), out_cap - 1);
        std::memcpy(out_buf, ansi_tmp, written);
        out_buf[written] = '\0';
    } else {
        int n = WideCharToMultiByte(CP_UTF8, 0, wide_tmp, static_cast<int>(hdr.Len), out_buf, static_cast<int>(out_cap - 1), nullptr, nullptr);
        if (n <= 0) {
            out_buf[0] = '\0';
            return false;
        }
        written = static_cast<size_t>(n);
        out_buf[written] = '\0';
    }
    if (name.Number > 0 && written + 12 < out_cap) {
        std::snprintf(out_buf + written, out_cap - written, "_%u", name.Number - 1);
    }
    return true;
}

bool seh_read_bytes(const void* src, void* dst, size_t size) {
    if (!src || !dst || size == 0) return false;
    __try {
        std::memcpy(dst, src, size);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_write_bytes(void* dst, const void* src, size_t size) {
    if (!dst || !src || size == 0) return false;
    __try {
        std::memcpy(dst, src, size);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_read_fstring_wide(const void* field_ptr, wchar_t* out_wbuf, int32_t cap_chars, int32_t* out_num) {
    if (!field_ptr || !out_wbuf || cap_chars <= 0 || !out_num) return false;
    struct UeFString {
        const wchar_t* Data;
        int32_t Num;
        int32_t Max;
    };
    UeFString fstr{};
    __try {
        std::memcpy(&fstr, field_ptr, sizeof(fstr));
        if (!is_valid_user_ptr_2byte(fstr.Data) || fstr.Num <= 0) {
            *out_num = 0;
            return true;
        }
        int32_t to_copy = (std::min)(fstr.Num, cap_chars);
        std::memcpy(out_wbuf, fstr.Data, static_cast<size_t>(to_copy) * sizeof(wchar_t));
        *out_num = to_copy;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

int32_t copy_string_to_buffer(const std::string& src, char* buffer, int32_t buffer_size) {
    if (!buffer || buffer_size <= 0) {
        return LH_ERR_INVALID_ARG;
    }
    const int32_t max_copy = buffer_size - 1;
    const int32_t to_copy = static_cast<int32_t>(std::min<size_t>(src.size(), static_cast<size_t>(max_copy)));
    if (to_copy > 0) {
        std::memcpy(buffer, src.data(), static_cast<size_t>(to_copy));
    }
    buffer[to_copy] = '\0';
    return to_copy;
}

void api_log(int32_t level, const char* category, const char* message) {
    Logger::instance().log(
        static_cast<LhLogLevel>(level),
        category ? category : "Managed",
        message ? message : "");
}

uintptr_t api_get_game_base_address() {
    return reinterpret_cast<uintptr_t>(GetModuleHandleA(nullptr));
}

uintptr_t api_find_pattern(const char* module_name, const char* ida_pattern) {
    if (!ida_pattern) {
        return 0;
    }
    return scan_module(module_name, ida_pattern);
}

int32_t api_register_address(const char* name, uintptr_t address) {
    if (!name || !*name) {
        return LH_ERR_INVALID_ARG;
    }
    AddressLibrary::instance().register_address(name, address);
    return LH_OK;
}

uintptr_t api_get_address(const char* name) {
    if (!name || !*name) {
        return 0;
    }
    return AddressLibrary::instance().get_address(name);
}

void* api_get_gobjects() {
    return UE5Context::instance().gobjects();
}

void* api_get_gnames() {
    return UE5Context::instance().gnames();
}

int32_t api_get_object_count() {
    return UE5Context::instance().get_object_count();
}

void* api_get_object_by_index(int32_t index) {
    return UE5Context::instance().get_object_by_index(index);
}

int32_t api_get_object_name(void* uobject, char* buffer, int32_t buffer_size) {
    auto* obj = static_cast<const UObject*>(uobject);
    if (!seh_is_live_uobject(obj)) {
        return LH_ERR_INVALID_ARG;
    }
    FName name{};
    if (!seh_read_uobject_basic(obj, &name, nullptr, nullptr)) {
        return LH_ERR_INVALID_ARG;
    }
    char tmp[512]{};
    if (!seh_read_fname_entry(UE5Context::instance().gnames(), name, tmp, sizeof(tmp))) {
        return copy_string_to_buffer("", buffer, buffer_size);
    }
    return copy_string_to_buffer(tmp, buffer, buffer_size);
}

int32_t api_get_object_full_name(void* uobject, char* buffer, int32_t buffer_size) {
    auto* obj = static_cast<const UObject*>(uobject);
    if (!seh_is_live_uobject(obj)) {
        return LH_ERR_INVALID_ARG;
    }
    auto& ue = UE5Context::instance();
    FName self_name{};
    UClass* cls = nullptr;
    UObject* outer = nullptr;
    if (!seh_read_uobject_basic(obj, &self_name, &cls, &outer) || !seh_is_live_uobject(cls)) {
        return LH_ERR_INVALID_ARG;
    }
    FName cls_fname{};
    if (!seh_read_uobject_basic(cls, &cls_fname, nullptr, nullptr)) {
        return LH_ERR_INVALID_ARG;
    }
    char cls_buf[256]{};
    char self_buf[256]{};
    if (!seh_read_fname_entry(ue.gnames(), cls_fname, cls_buf, sizeof(cls_buf)) ||
        !seh_read_fname_entry(ue.gnames(), self_name, self_buf, sizeof(self_buf))) {
        return copy_string_to_buffer("", buffer, buffer_size);
    }

    std::string outers;
    UObject* cur = outer;
    for (int depth = 0; depth < 12 && seh_is_live_uobject(cur); ++depth) {
        FName o_name{};
        UObject* o_next = nullptr;
        if (!seh_read_uobject_basic(cur, &o_name, nullptr, &o_next)) break;
        char o_buf[256]{};
        if (!seh_read_fname_entry(ue.gnames(), o_name, o_buf, sizeof(o_buf))) break;
        outers = std::string(o_buf) + "." + outers;
        cur = o_next;
    }

    std::string full = std::string(cls_buf) + " " + outers + self_buf;
    return copy_string_to_buffer(full, buffer, buffer_size);
}

void* api_get_object_class(void* uobject) {
    auto* obj = static_cast<const UObject*>(uobject);
    if (!seh_is_live_uobject(obj)) {
        return nullptr;
    }
    UClass* cls = nullptr;
    return seh_read_uobject_basic(obj, nullptr, &cls, nullptr) ? cls : nullptr;
}

void* api_get_class_super(void* uclass) {
    auto* cls = static_cast<const UStruct*>(uclass);
    if (!seh_is_live_uobject(cls)) {
        return nullptr;
    }
    UStruct* super = nullptr;
    __try {
        super = cls->SuperStruct;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return nullptr;
    }
    return super;
}

void* api_find_object(const char* full_name) {
    if (!full_name) {
        return nullptr;
    }
    return UE5Context::instance().find_object(full_name);
}

void* api_find_class(const char* class_name) {
    if (!class_name) {
        return nullptr;
    }
    return UE5Context::instance().find_class(class_name);
}

void* api_find_function(void* uclass, const char* func_name) {
    auto* cls = static_cast<UClass*>(uclass);
    if (!seh_is_live_uobject(cls) || !func_name) {
        return nullptr;
    }
    return UE5Context::instance().find_function(cls, func_name);
}

int32_t api_fname_to_string(uint64_t fname_raw, char* buffer, int32_t buffer_size) {
    return copy_string_to_buffer(
        UE5Context::instance().fname_to_string(fname_raw),
        buffer,
        buffer_size);
}

uint64_t api_string_to_fname(const char* name) {
    if (!name) {
        return 0;
    }
    return UE5Context::instance().string_to_fname(name);
}

void api_process_event(void* uobject, void* ufunction, void* params) {
    auto* obj = static_cast<UObject*>(uobject);
    auto* fn = static_cast<UFunction*>(ufunction);
    if (!seh_is_live_uobject(obj) || !seh_is_live_uobject(fn)) {
        return;
    }
    UE5Context::instance().invoke_process_event(obj, fn, params);
}

int32_t api_register_ufunction_hook(
    const char* full_function_name,
    int32_t phase,
    int32_t priority,
    LhProcessEventCallback callback,
    void* user_data,
    uint64_t* out_handle) {
    if (!full_function_name) {
        return LH_ERR_INVALID_ARG;
    }
    return HookManager::instance().register_ufunction_hook(
        full_function_name,
        static_cast<LhHookPhase>(phase),
        priority,
        callback,
        user_data,
        out_handle);
}

int32_t api_unregister_ufunction_hook(uint64_t handle) {
    return HookManager::instance().unregister_ufunction_hook(handle);
}

int32_t api_create_native_hook(
    uintptr_t target_address,
    void* detour_fn,
    void** out_trampoline,
    uint64_t* out_handle) {
    return HookManager::instance().create_native_hook(
        target_address,
        detour_fn,
        out_trampoline,
        out_handle);
}

int32_t api_enable_native_hook(uint64_t handle) {
    return HookManager::instance().enable_native_hook(handle);
}

int32_t api_disable_native_hook(uint64_t handle) {
    return HookManager::instance().disable_native_hook(handle);
}

int32_t api_remove_native_hook(uint64_t handle) {
    return HookManager::instance().remove_native_hook(handle);
}

int32_t api_register_overlay_mod(
    const char* id,
    const char* name,
    const char* version,
    const char* author) {
    if (!id || !*id || !name || !*name) {
        return LH_ERR_INVALID_ARG;
    }
    OverlayManager::instance().register_mod(
        id,
        name,
        version ? version : "0.0.0",
        author ? author : "");
    return LH_OK;
}

void api_set_overlay_status(const char* status_text) {
    OverlayManager::instance().set_status(status_text ? status_text : "");
}

int32_t api_register_mod_bool_setting(
    const char* mod_id,
    const char* key,
    const char* label,
    int32_t default_value,
    LhModBoolChangedCallback on_changed,
    void* user_data) {
    if (!mod_id || !*mod_id || !key || !*key || !label || !*label) {
        return LH_ERR_INVALID_ARG;
    }
    OverlayManager::instance().register_bool_setting(
        mod_id,
        key,
        label,
        default_value != 0,
        on_changed,
        user_data);
    return LH_OK;
}

int32_t api_register_mod_float_setting(
    const char* mod_id,
    const char* key,
    const char* label,
    float default_value,
    float min_value,
    float max_value,
    float step,
    LhModFloatChangedCallback on_changed,
    void* user_data) {
    if (!mod_id || !*mod_id || !key || !*key || !label || !*label) {
        return LH_ERR_INVALID_ARG;
    }
    OverlayManager::instance().register_float_setting(
        mod_id,
        key,
        label,
        default_value,
        min_value,
        max_value,
        step,
        on_changed,
        user_data);
    return LH_OK;
}

int32_t api_get_property_offset(
    void* ustruct,
    const char* prop_name,
    int32_t* out_offset,
    int32_t* out_element_size) {
    if (!seh_is_live_uobject(static_cast<const UObject*>(ustruct)) || !prop_name || !*prop_name || !out_offset) {
        return LH_ERR_INVALID_ARG;
    }
    FProperty* prop = UE5Context::instance().find_property(static_cast<UStruct*>(ustruct), prop_name);
    if (!prop) {
        return LH_ERR_NOT_FOUND;
    }
    *out_offset = prop->Offset_Internal;
    if (out_element_size) {
        *out_element_size = prop->ElementSize;
    }
    return LH_OK;
}

int32_t api_read_object_property(
    void* uobject,
    const char* prop_name,
    void* out_buffer,
    int32_t buffer_size) {
    auto* obj = static_cast<const UObject*>(uobject);
    if (!seh_is_live_uobject(obj) || !prop_name || !*prop_name || !out_buffer || buffer_size <= 0) {
        return LH_ERR_INVALID_ARG;
    }
    FProperty* prop = UE5Context::instance().find_property(obj->ClassPrivate, prop_name);
    if (!prop) {
        return LH_ERR_NOT_FOUND;
    }
    if (prop->Offset_Internal < 0 || prop->ElementSize <= 0 || buffer_size < prop->ElementSize) {
        return LH_ERR_INVALID_ARG;
    }
    if (!seh_read_bytes(
            reinterpret_cast<const uint8_t*>(obj) + prop->Offset_Internal,
            out_buffer,
            static_cast<size_t>(prop->ElementSize))) {
        return LH_ERR_INVALID_ARG;
    }
    return LH_OK;
}

int32_t api_write_object_property(
    void* uobject,
    const char* prop_name,
    const void* in_buffer,
    int32_t buffer_size) {
    auto* obj = static_cast<UObject*>(uobject);
    if (!seh_is_live_uobject(obj) || !prop_name || !*prop_name || !in_buffer || buffer_size <= 0) {
        return LH_ERR_INVALID_ARG;
    }
    FProperty* prop = UE5Context::instance().find_property(obj->ClassPrivate, prop_name);
    if (!prop) {
        return LH_ERR_NOT_FOUND;
    }
    if (prop->Offset_Internal < 0 || prop->ElementSize <= 0 || buffer_size < prop->ElementSize) {
        return LH_ERR_INVALID_ARG;
    }
    if (!seh_write_bytes(
            reinterpret_cast<uint8_t*>(obj) + prop->Offset_Internal,
            in_buffer,
            static_cast<size_t>(prop->ElementSize))) {
        return LH_ERR_INVALID_ARG;
    }
    return LH_OK;
}

int32_t api_string_to_ftext(
    const char* utf8_text,
    void* out_ftext_buffer,
    int32_t buffer_size) {
    if (!utf8_text || !out_ftext_buffer || buffer_size <= 0) {
        return LH_ERR_INVALID_ARG;
    }

    auto& ue = UE5Context::instance();
    UClass* ktl_cls = ue.find_class("KismetTextLibrary");
    if (!ktl_cls) {
        return LH_ERR_NOT_FOUND;
    }

    static UObject* s_ktl_cdo = nullptr;
    if (!s_ktl_cdo) {
        const int32_t count = ue.get_object_count();
        for (int32_t i = 0; i < count; ++i) {
            UObject* obj = ue.get_object_by_index(i);
            if (obj && ue.get_object_name(obj) == "Default__KismetTextLibrary") {
                s_ktl_cdo = obj;
                break;
            }
        }
    }
    UFunction* fn_conv = ue.find_function(ktl_cls, "Conv_StringToText");
    if (!s_ktl_cdo || !fn_conv || fn_conv->ParmsSize == 0) {
        return LH_ERR_NOT_FOUND;
    }

    FProperty* prop_in = ue.find_property(fn_conv, "inString");
    if (!prop_in) prop_in = ue.find_property(fn_conv, "InString");
    if (!prop_in && fn_conv->ChildProperties) prop_in = static_cast<FProperty*>(fn_conv->ChildProperties);
    FProperty* prop_ret = ue.find_property(fn_conv, "ReturnValue");
    if (!prop_in || !prop_ret || prop_ret->ElementSize <= 0 || buffer_size < prop_ret->ElementSize) {
        return LH_ERR_INVALID_ARG;
    }

    std::wstring wide;
    const int utf8_len = static_cast<int>(std::strlen(utf8_text));
    if (utf8_len > 0) {
        int needed = MultiByteToWideChar(CP_UTF8, 0, utf8_text, utf8_len, nullptr, 0);
        if (needed > 0) {
            wide.resize(static_cast<size_t>(needed));
            MultiByteToWideChar(CP_UTF8, 0, utf8_text, utf8_len, wide.data(), needed);
        }
    }

    struct UeFString {
        const wchar_t* Data;
        int32_t Num;
        int32_t Max;
    };
    std::vector<uint8_t> params(fn_conv->ParmsSize, 0);
    const wchar_t* wptr = wide.empty() ? L"" : wide.c_str();
    const int32_t wnum = static_cast<int32_t>(wide.size()) + 1;
    UeFString fstr{wptr, wnum, wnum};
    std::memcpy(params.data() + prop_in->Offset_Internal, &fstr, sizeof(fstr));
    ue.invoke_process_event(s_ktl_cdo, fn_conv, params.data());

    std::memcpy(
        out_ftext_buffer,
        params.data() + prop_ret->Offset_Internal,
        static_cast<size_t>(prop_ret->ElementSize));
    return LH_OK;
}

int32_t api_set_widget_text(void* text_block_or_widget, const char* utf8_text) {
    auto* widget = static_cast<UObject*>(text_block_or_widget);
    if (!seh_is_live_uobject(widget) || !utf8_text) {
        return LH_ERR_INVALID_ARG;
    }

    auto& ue = UE5Context::instance();
    UFunction* fn_set = ue.find_function(widget->ClassPrivate, "SetText");
    if (!fn_set) {
        fn_set = ue.find_function(widget->ClassPrivate, "SetNPCText");
    }
    if (!fn_set || fn_set->ParmsSize == 0) {
        return LH_ERR_NOT_FOUND;
    }

    FProperty* prop_in = ue.find_property(fn_set, "InText");
    if (!prop_in) prop_in = ue.find_property(fn_set, "inText");
    if (!prop_in && fn_set->ChildProperties) prop_in = static_cast<FProperty*>(fn_set->ChildProperties);
    if (!prop_in || prop_in->Offset_Internal < 0 || prop_in->ElementSize <= 0) {
        return LH_ERR_NOT_FOUND;
    }

    std::vector<uint8_t> ftext_buf(static_cast<size_t>(prop_in->ElementSize), 0);
    int32_t rc = api_string_to_ftext(utf8_text, ftext_buf.data(), prop_in->ElementSize);
    if (rc != LH_OK) {
        return rc;
    }

    std::vector<uint8_t> params(fn_set->ParmsSize, 0);
    std::memcpy(
        params.data() + prop_in->Offset_Internal,
        ftext_buf.data(),
        static_cast<size_t>(prop_in->ElementSize));
    ue.invoke_process_event(widget, fn_set, params.data());
    return LH_OK;
}

int32_t api_enqueue_game_thread_task(LhGameThreadTaskCallback callback, void* user_data) {
    return HookManager::instance().enqueue_game_thread_task(callback, user_data);
}

int32_t api_register_mod_string_setting(
    const char* mod_id,
    const char* key,
    const char* label,
    const char* default_value,
    int32_t is_password,
    LhModStringChangedCallback on_changed,
    void* user_data) {
    if (!mod_id || !*mod_id || !key || !*key || !label || !*label) {
        return LH_ERR_INVALID_ARG;
    }
    OverlayManager::instance().register_string_setting(
        mod_id,
        key,
        label,
        default_value ? default_value : "",
        is_password != 0,
        on_changed,
        user_data);
    return LH_OK;
}

int32_t api_register_mod_dropdown_setting(
    const char* mod_id,
    const char* key,
    const char* label,
    const char* options_pipe_delimited,
    int32_t default_index,
    LhModDropdownChangedCallback on_changed,
    void* user_data) {
    if (!mod_id || !*mod_id || !key || !*key || !label || !*label || !options_pipe_delimited) {
        return LH_ERR_INVALID_ARG;
    }
    OverlayManager::instance().register_dropdown_setting(
        mod_id,
        key,
        label,
        options_pipe_delimited,
        default_index,
        on_changed,
        user_data);
    return LH_OK;
}

int32_t wide_to_utf8_buf(const wchar_t* wstr, int32_t wchars_with_null, char* out_utf8, int32_t buffer_size) {
    if (!out_utf8 || buffer_size <= 0) {
        return LH_ERR_INVALID_ARG;
    }
    if (!wstr || wchars_with_null <= 0) {
        out_utf8[0] = '\0';
        return 0;
    }
    int32_t char_len = wchars_with_null;
    if (wstr[char_len - 1] == L'\0') {
        --char_len;
    }
    if (char_len <= 0) {
        out_utf8[0] = '\0';
        return 0;
    }
    int needed = WideCharToMultiByte(CP_UTF8, 0, wstr, char_len, nullptr, 0, nullptr, nullptr);
    if (needed <= 0) {
        out_utf8[0] = '\0';
        return 0;
    }
    if (needed >= buffer_size) {
        int written = WideCharToMultiByte(CP_UTF8, 0, wstr, char_len, out_utf8, buffer_size - 1, nullptr, nullptr);
        int32_t safe_len = (written > 0) ? written : 0;
        out_utf8[safe_len] = '\0';
        return safe_len;
    }
    int written = WideCharToMultiByte(CP_UTF8, 0, wstr, char_len, out_utf8, buffer_size, nullptr, nullptr);
    int32_t safe_len = (written > 0) ? written : 0;
    out_utf8[safe_len] = '\0';
    return safe_len;
}

UObject* get_kismet_text_library_cdo() {
    auto& ue = UE5Context::instance();
    static UObject* s_ktl_cdo = nullptr;
    if (!s_ktl_cdo) {
        const int32_t count = ue.get_object_count();
        for (int32_t i = 0; i < count; ++i) {
            UObject* obj = ue.get_object_by_index(i);
            if (obj && ue.get_object_name(obj) == "Default__KismetTextLibrary") {
                s_ktl_cdo = obj;
                break;
            }
        }
    }
    return s_ktl_cdo;
}

int32_t api_ftext_to_string(const void* ftext_ptr, char* out_utf8, int32_t buffer_size) {
    if (!ftext_ptr || !out_utf8 || buffer_size <= 0) {
        return LH_ERR_INVALID_ARG;
    }
    auto& ue = UE5Context::instance();
    UClass* ktl_cls = ue.find_class("KismetTextLibrary");
    UObject* ktl_cdo = get_kismet_text_library_cdo();
    UFunction* fn_conv = ktl_cls ? ue.find_function(ktl_cls, "Conv_TextToString") : nullptr;
    if (!ktl_cdo || !fn_conv || fn_conv->ParmsSize == 0) {
        return LH_ERR_NOT_FOUND;
    }

    FProperty* prop_in = ue.find_property(fn_conv, "InText");
    if (!prop_in) prop_in = ue.find_property(fn_conv, "inText");
    if (!prop_in && fn_conv->ChildProperties) prop_in = static_cast<FProperty*>(fn_conv->ChildProperties);
    FProperty* prop_ret = ue.find_property(fn_conv, "ReturnValue");
    if (!prop_in || !prop_ret || prop_in->Offset_Internal < 0 || prop_in->ElementSize <= 0 || prop_ret->Offset_Internal < 0) {
        return LH_ERR_NOT_FOUND;
    }

    std::vector<uint8_t> params(fn_conv->ParmsSize, 0);
    std::memcpy(
        params.data() + prop_in->Offset_Internal,
        ftext_ptr,
        static_cast<size_t>(prop_in->ElementSize));
    ue.invoke_process_event(ktl_cdo, fn_conv, params.data());

    struct UeFString {
        const wchar_t* Data;
        int32_t Num;
        int32_t Max;
    };
    UeFString fstr{};
    std::memcpy(&fstr, params.data() + prop_ret->Offset_Internal, sizeof(fstr));
    return wide_to_utf8_buf(fstr.Data, fstr.Num, out_utf8, buffer_size);
}

int32_t api_get_widget_text(void* widget, char* out_utf8, int32_t buffer_size) {
    auto* uobj = static_cast<UObject*>(widget);
    if (!seh_is_live_uobject(uobj) || !out_utf8 || buffer_size <= 0) {
        return LH_ERR_INVALID_ARG;
    }
    auto& ue = UE5Context::instance();
    UFunction* fn_get = ue.find_function(uobj->ClassPrivate, "GetText");
    if (!fn_get || fn_get->ParmsSize == 0) {
        return LH_ERR_NOT_FOUND;
    }
    FProperty* prop_ret = ue.find_property(fn_get, "ReturnValue");
    if (!prop_ret || prop_ret->Offset_Internal < 0 || prop_ret->ElementSize <= 0) {
        return LH_ERR_NOT_FOUND;
    }

    std::vector<uint8_t> params(fn_get->ParmsSize, 0);
    ue.invoke_process_event(uobj, fn_get, params.data());
    return api_ftext_to_string(params.data() + prop_ret->Offset_Internal, out_utf8, buffer_size);
}

int32_t api_read_object_string_property(
    void* uobject,
    const char* prop_name,
    char* out_utf8,
    int32_t buffer_size) {
    auto* obj = static_cast<const UObject*>(uobject);
    if (!seh_is_live_uobject(obj) || !prop_name || !*prop_name || !out_utf8 || buffer_size <= 0) {
        return LH_ERR_INVALID_ARG;
    }
    FProperty* prop = UE5Context::instance().find_property(obj->ClassPrivate, prop_name);
    if (!prop || prop->Offset_Internal < 0) {
        return LH_ERR_NOT_FOUND;
    }
    const uint8_t* field_ptr = reinterpret_cast<const uint8_t*>(obj) + prop->Offset_Internal;
    if (prop->ElementSize == 24) {
        return api_ftext_to_string(field_ptr, out_utf8, buffer_size);
    }
    if (prop->ElementSize == 16) {
        wchar_t wbuf[2048]{};
        int32_t wnum = 0;
        if (!seh_read_fstring_wide(field_ptr, wbuf, 2048, &wnum)) {
            return LH_ERR_INVALID_ARG;
        }
        return wide_to_utf8_buf(wbuf, wnum, out_utf8, buffer_size);
    }
    return LH_ERR_INVALID_ARG;
}

void* api_create_widget(void* world_context, void* widget_class, void* owning_player) {
    if (!seh_is_live_uobject(static_cast<const UObject*>(world_context)) ||
        !seh_is_live_uobject(static_cast<const UObject*>(widget_class))) {
        return nullptr;
    }
    auto& ue = UE5Context::instance();
    UClass* wbl_cls = ue.find_class("WidgetBlueprintLibrary");
    UFunction* fn_create = wbl_cls ? ue.find_function(wbl_cls, "Create") : nullptr;
    if (!fn_create || fn_create->ParmsSize == 0) {
        return nullptr;
    }

    static UObject* s_wbl_cdo = nullptr;
    if (!s_wbl_cdo) {
        const int32_t count = ue.get_object_count();
        for (int32_t i = 0; i < count; ++i) {
            UObject* obj = ue.get_object_by_index(i);
            if (obj && ue.get_object_name(obj) == "Default__WidgetBlueprintLibrary") {
                s_wbl_cdo = obj;
                break;
            }
        }
    }
    if (!s_wbl_cdo) {
        return nullptr;
    }

    std::vector<uint8_t> params(fn_create->ParmsSize, 0);
    auto write_ptr = [&](const char* pname, void* val) {
        if (FProperty* p = ue.find_property(fn_create, pname)) {
            if (p->Offset_Internal >= 0 && static_cast<size_t>(p->Offset_Internal) + sizeof(void*) <= params.size()) {
                std::memcpy(params.data() + p->Offset_Internal, &val, sizeof(void*));
            }
        }
    };
    write_ptr("WorldContextObject", world_context);
    write_ptr("WidgetType", widget_class);
    write_ptr("OwningPlayer", owning_player);

    ue.invoke_process_event(s_wbl_cdo, fn_create, params.data());

    void* ret = nullptr;
    if (FProperty* p_ret = ue.find_property(fn_create, "ReturnValue")) {
        if (p_ret->Offset_Internal >= 0 && static_cast<size_t>(p_ret->Offset_Internal) + sizeof(void*) <= params.size()) {
            std::memcpy(&ret, params.data() + p_ret->Offset_Internal, sizeof(void*));
        }
    }
    return ret;
}

void* api_add_child_to_panel(void* panel_widget, void* child_widget) {
    auto* panel = static_cast<UObject*>(panel_widget);
    auto* child = static_cast<UObject*>(child_widget);
    if (!seh_is_live_uobject(panel) || !seh_is_live_uobject(child)) {
        return nullptr;
    }
    auto& ue = UE5Context::instance();
    UFunction* fn_add = ue.find_function(panel->ClassPrivate, "AddChildToVerticalBox");
    if (!fn_add) fn_add = ue.find_function(panel->ClassPrivate, "AddChildToCanvas");
    if (!fn_add) fn_add = ue.find_function(panel->ClassPrivate, "AddChild");
    if (!fn_add || fn_add->ParmsSize == 0) {
        return nullptr;
    }

    std::vector<uint8_t> params(fn_add->ParmsSize, 0);
    FProperty* p_content = ue.find_property(fn_add, "Content");
    if (!p_content && fn_add->ChildProperties) {
        p_content = static_cast<FProperty*>(fn_add->ChildProperties);
    }
    if (p_content && p_content->Offset_Internal >= 0 &&
        static_cast<size_t>(p_content->Offset_Internal) + sizeof(void*) <= params.size()) {
        std::memcpy(params.data() + p_content->Offset_Internal, &child_widget, sizeof(void*));
    }

    ue.invoke_process_event(panel, fn_add, params.data());

    void* ret_slot = nullptr;
    if (FProperty* p_ret = ue.find_property(fn_add, "ReturnValue")) {
        if (p_ret->Offset_Internal >= 0 && static_cast<size_t>(p_ret->Offset_Internal) + sizeof(void*) <= params.size()) {
            std::memcpy(&ret_slot, params.data() + p_ret->Offset_Internal, sizeof(void*));
        }
    }
    return ret_slot;
}

struct UeTArrayRaw {
    uint8_t* Data;
    int32_t Num;
    int32_t Max;
};

int32_t api_get_array_property_count(void* uobject, const char* prop_name) {
    auto* obj = static_cast<const UObject*>(uobject);
    if (!seh_is_live_uobject(obj) || !prop_name || !*prop_name) {
        return LH_ERR_INVALID_ARG;
    }
    FProperty* prop = UE5Context::instance().find_property(obj->ClassPrivate, prop_name);
    if (!prop || prop->Offset_Internal < 0) {
        return LH_ERR_NOT_FOUND;
    }
    UeTArrayRaw arr{};
    std::memcpy(&arr, reinterpret_cast<const uint8_t*>(obj) + prop->Offset_Internal, sizeof(arr));
    return arr.Num >= 0 ? arr.Num : 0;
}

void* api_get_array_property_element(void* uobject, const char* prop_name, int32_t index, int32_t element_size) {
    auto* obj = static_cast<const UObject*>(uobject);
    if (!seh_is_live_uobject(obj) || !prop_name || !*prop_name || index < 0 || element_size <= 0) {
        return nullptr;
    }
    FProperty* prop = UE5Context::instance().find_property(obj->ClassPrivate, prop_name);
    if (!prop || prop->Offset_Internal < 0) {
        return nullptr;
    }
    UeTArrayRaw arr{};
    std::memcpy(&arr, reinterpret_cast<const uint8_t*>(obj) + prop->Offset_Internal, sizeof(arr));
    if (!arr.Data || index >= arr.Num) {
        return nullptr;
    }
    uint8_t* elem_ptr = arr.Data + static_cast<size_t>(index) * static_cast<size_t>(element_size);
    if (element_size == static_cast<int32_t>(sizeof(void*))) {
        void* deref = nullptr;
        std::memcpy(&deref, elem_ptr, sizeof(void*));
        return deref;
    }
    return elem_ptr;
}

int32_t api_register_mod_diagnostic(
    const char* mod_id,
    const char* mod_name,
    const char* version,
    const char* status,
    const char* error_message) {
    if (!mod_id || !*mod_id) {
        return LH_ERR_INVALID_ARG;
    }
    OverlayManager::instance().register_diagnostic(
        mod_id,
        mod_name ? mod_name : mod_id,
        version ? version : "0.0.0",
        status ? status : "Unknown",
        error_message ? error_message : "");
    return LH_OK;
}

std::string json_escape(const std::string& s) {
    std::string out;
    out.reserve(s.size() + 8);
    for (char c : s) {
        switch (c) {
            case '"':  out += "\\\""; break;
            case '\\': out += "\\\\"; break;
            case '\n': out += "\\n"; break;
            case '\r': out += "\\r"; break;
            case '\t': out += "\\t"; break;
            default:   out += c; break;
        }
    }
    return out;
}

int32_t api_export_class_metadata(void* uclass, char* out_json, int32_t buffer_size) {
    if (!seh_is_live_uobject(static_cast<const UObject*>(uclass)) || !out_json || buffer_size <= 0) {
        return LH_ERR_INVALID_ARG;
    }
    auto& ue = UE5Context::instance();
    auto* cls = static_cast<UStruct*>(uclass);
    std::string cls_name = ue.get_object_name(cls);
    std::string super_name = cls->SuperStruct ? ue.get_object_name(cls->SuperStruct) : "";

    std::ostringstream oss;
    oss << "{\"name\":\"" << json_escape(cls_name)
        << "\",\"super\":\"" << json_escape(super_name)
        << "\",\"properties\":[";

    bool first_prop = true;
    for (FField* f = cls->ChildProperties; f != nullptr; f = f->Next) {
        auto* fp = static_cast<FProperty*>(f);
        std::string pname = ue.gnames() ? ue.gnames()->to_string(fp->NamePrivate) : "";
        if (!first_prop) oss << ",";
        first_prop = false;
        oss << "{\"name\":\"" << json_escape(pname)
            << "\",\"offset\":" << fp->Offset_Internal
            << ",\"size\":" << fp->ElementSize << "}";
    }

    oss << "],\"functions\":[";
    bool first_fn = true;
    for (UField* c = cls->Children; c != nullptr; c = c->Next) {
        std::string fname = ue.get_object_name(c);
        if (!first_fn) oss << ",";
        first_fn = false;
        oss << "\"" << json_escape(fname) << "\"";
    }
    oss << "]}";

    return copy_string_to_buffer(oss.str(), out_json, buffer_size);
}

/* TODO - Coop: get_net_mode, get_player_count, send_inband_chat_message */

int32_t api_register_tick_callback(LhTickCallback callback, void* user_data) {
    return HookManager::instance().register_tick_callback(callback, user_data);
}

int32_t api_register_key_callback(LhKeyCallback callback, void* user_data) {
    return HookManager::instance().register_key_callback(callback, user_data);
}

const LhHostApi g_host_api = {
    sizeof(LhHostApi),
    LH_ABI_VERSION,
    &api_log,
    &api_get_game_base_address,
    &api_find_pattern,
    &api_register_address,
    &api_get_address,
    &api_get_gobjects,
    &api_get_gnames,
    &api_get_object_count,
    &api_get_object_by_index,
    &api_get_object_name,
    &api_get_object_full_name,
    &api_get_object_class,
    &api_get_class_super,
    &api_find_object,
    &api_find_class,
    &api_find_function,
    &api_fname_to_string,
    &api_string_to_fname,
    &api_process_event,
    &api_register_ufunction_hook,
    &api_unregister_ufunction_hook,
    &api_create_native_hook,
    &api_enable_native_hook,
    &api_disable_native_hook,
    &api_remove_native_hook,
    &api_register_overlay_mod,
    &api_set_overlay_status,
    &api_register_mod_bool_setting,
    &api_register_mod_float_setting,
    &api_get_property_offset,
    &api_read_object_property,
    &api_write_object_property,
    &api_string_to_ftext,
    &api_set_widget_text,
    &api_enqueue_game_thread_task,
    &api_register_mod_string_setting,
    &api_register_mod_dropdown_setting,
    &api_ftext_to_string,
    &api_get_widget_text,
    &api_read_object_string_property,
    &api_create_widget,
    &api_add_child_to_panel,
    &api_get_array_property_count,
    &api_get_array_property_element,
    &api_register_mod_diagnostic,
    &api_export_class_metadata,
    &api_register_tick_callback,
    &api_register_key_callback
};

} // namespace

const LhHostApi* get_host_api() {
    return &g_host_api;
}

} // namespace longhouse
