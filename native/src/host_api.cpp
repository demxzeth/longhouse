#include "longhouse/abi.h"
#include "longhouse/aob_scanner.hpp"
#include "longhouse/hooks.hpp"
#include "longhouse/logger.hpp"
#include "longhouse/overlay.hpp"
#include "longhouse/ue5_types.hpp"
#include "longhouse/umg_menu.hpp"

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
    const int32_t full_len = static_cast<int32_t>(src.size());
    if (!buffer || buffer_size <= 0) {
        return full_len;
    }
    const int32_t max_copy = buffer_size - 1;
    const int32_t to_copy = static_cast<int32_t>(std::min<size_t>(src.size(), static_cast<size_t>(max_copy)));
    if (to_copy > 0) {
        std::memcpy(buffer, src.data(), static_cast<size_t>(to_copy));
    }
    buffer[to_copy] = '\0';
    return full_len;
}

bool seh_read_ufunction_info(
    const UFunction* fn,
    int32_t* out_parms_size,
    int32_t* out_num_parms,
    uint32_t* out_function_flags,
    int32_t* out_return_offset) {
    if (!is_valid_user_ptr(fn)) {
        return false;
    }
    __try {
        if (out_parms_size) *out_parms_size = static_cast<int32_t>(fn->ParmsSize);
        if (out_num_parms) *out_num_parms = static_cast<int32_t>(fn->NumParms);
        if (out_function_flags) *out_function_flags = fn->FunctionFlags;
        if (out_return_offset) *out_return_offset = static_cast<int32_t>(fn->ReturnValueOffset);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_get_field_class_name(const FField* field, char* out_buf, size_t out_cap) {
    if (!is_valid_user_ptr(field) || !out_buf || out_cap == 0) {
        return false;
    }
    FName cls_name{};
    bool ok = false;
    __try {
        const auto* fcls = static_cast<const FFieldClass*>(field->ClassPrivate);
        if (is_valid_user_ptr(fcls)) {
            cls_name = fcls->Name;
            ok = true;
        }
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        ok = false;
    }
    if (!ok) {
        out_buf[0] = '\0';
        return false;
    }
    return seh_read_fname_entry(UE5Context::instance().gnames(), cls_name, out_buf, out_cap);
}

bool seh_read_bool_property_meta(
    const FProperty* prop,
    uint8_t* out_field_size,
    uint8_t* out_byte_offset,
    uint8_t* out_byte_mask,
    uint8_t* out_field_mask) {
    if (!is_valid_user_ptr(prop)) {
        return false;
    }
    __try {
        const auto* bp = static_cast<const FBoolProperty*>(prop);
        if (out_field_size) *out_field_size = bp->FieldSize;
        if (out_byte_offset) *out_byte_offset = bp->ByteOffset;
        if (out_byte_mask) *out_byte_mask = bp->ByteMask;
        if (out_field_mask) *out_field_mask = bp->FieldMask;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_read_array_inner(
    const FProperty* prop,
    FProperty** out_inner,
    int32_t* out_elem_size,
    UStruct** out_inner_struct) {
    if (!is_valid_user_ptr(prop)) {
        return false;
    }
    FProperty* inner = nullptr;
    int32_t elem_size = 0;
    __try {
        inner = static_cast<const FArrayProperty*>(prop)->Inner;
        if (!is_valid_user_ptr(inner)) {
            return false;
        }
        elem_size = inner->ElementSize;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }

    UStruct* inner_struct = nullptr;
    char inner_type[128]{};
    if (seh_get_field_class_name(inner, inner_type, sizeof(inner_type)) &&
        std::strcmp(inner_type, "StructProperty") == 0) {
        __try {
            UStruct* st = static_cast<const FStructProperty*>(inner)->Struct;
            if (is_valid_user_ptr(st)) {
                inner_struct = st;
            }
        } __except (EXCEPTION_EXECUTE_HANDLER) {
            inner_struct = nullptr;
        }
    }

    if (out_inner) *out_inner = inner;
    if (out_elem_size) *out_elem_size = elem_size;
    if (out_inner_struct) *out_inner_struct = inner_struct;
    return true;
}

bool seh_read_super_struct(const UStruct* s, UStruct** out_super) {
    if (!is_valid_user_ptr(s) || !out_super) {
        return false;
    }
    __try {
        *out_super = s->SuperStruct;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *out_super = nullptr;
        return false;
    }
}

bool seh_read_uobject_fast(
    const UObject* obj,
    int32_t expected_idx,
    int32_t* out_flags,
    UClass** out_cls,
    UObject** out_outer) {
    if (!is_valid_user_ptr(obj)) {
        return false;
    }
    __try {
        void** vt = obj->VTable;
        UClass* cls = obj->ClassPrivate;
        int32_t idx = obj->InternalIndex;
        if (!is_valid_user_ptr(vt) || !is_valid_user_ptr(cls)) {
            return false;
        }
        if (expected_idx >= 0 && idx != expected_idx) {
            return false;
        }
        if (out_flags) *out_flags = obj->ObjectFlags;
        if (out_cls) *out_cls = cls;
        if (out_outer) *out_outer = obj->OuterPrivate;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_read_struct_lists(const UStruct* s, FField** out_props, UField** out_children, UStruct** out_super) {
    if (!is_valid_user_ptr(s)) {
        return false;
    }
    __try {
        if (out_props) *out_props = s->ChildProperties;
        if (out_children) *out_children = s->Children;
        if (out_super) *out_super = s->SuperStruct;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_read_fproperty_basic(
    const FField* f,
    FName* out_name,
    int32_t* out_offset,
    int32_t* out_size,
    FField** out_next) {
    if (!is_valid_user_ptr(f)) {
        return false;
    }
    __try {
        const auto* fp = static_cast<const FProperty*>(f);
        if (out_name) *out_name = fp->NamePrivate;
        if (out_offset) *out_offset = fp->Offset_Internal;
        if (out_size) *out_size = fp->ElementSize;
        if (out_next) *out_next = fp->Next;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_read_ufield_next(const UField* f, UField** out_next) {
    if (!is_valid_user_ptr(f) || !out_next) {
        return false;
    }
    __try {
        *out_next = f->Next;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *out_next = nullptr;
        return false;
    }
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
    if (!params) {
        int32_t parms_size = 0;
        if (seh_read_ufunction_info(fn, &parms_size, nullptr, nullptr, nullptr) && parms_size > 0) {
            std::vector<uint8_t> zero_params(static_cast<size_t>(parms_size), 0);
            UE5Context::instance().invoke_process_event(obj, fn, zero_params.data());
            return;
        }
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
    if (prop->Offset_Internal < 0 || prop->ElementSize <= 0) {
        return LH_ERR_INVALID_ARG;
    }

    char field_type[128]{};
    if (seh_get_field_class_name(prop, field_type, sizeof(field_type)) &&
        std::strcmp(field_type, "BoolProperty") == 0) {
        uint8_t field_size = 0;
        uint8_t byte_offset = 0;
        uint8_t byte_mask = 0;
        uint8_t field_mask = 0;
        if (seh_read_bool_property_meta(prop, &field_size, &byte_offset, &byte_mask, &field_mask) &&
            field_size > 0 && byte_mask != 0 && byte_offset < field_size) {
            uint8_t raw_byte = 0;
            const uint8_t* target = reinterpret_cast<const uint8_t*>(obj) + prop->Offset_Internal + byte_offset;
            if (!seh_read_bytes(target, &raw_byte, 1)) {
                return LH_ERR_INVALID_ARG;
            }
            const size_t clear_len = static_cast<size_t>((std::min)(buffer_size, prop->ElementSize));
            std::memset(out_buffer, 0, clear_len);
            static_cast<uint8_t*>(out_buffer)[0] = (raw_byte & byte_mask) != 0 ? 1u : 0u;
            return LH_OK;
        }
    }

    if (buffer_size < prop->ElementSize) {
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
    if (prop->Offset_Internal < 0 || prop->ElementSize <= 0) {
        return LH_ERR_INVALID_ARG;
    }

    char field_type[128]{};
    if (seh_get_field_class_name(prop, field_type, sizeof(field_type)) &&
        std::strcmp(field_type, "BoolProperty") == 0) {
        uint8_t field_size = 0;
        uint8_t byte_offset = 0;
        uint8_t byte_mask = 0;
        uint8_t field_mask = 0;
        if (seh_read_bool_property_meta(prop, &field_size, &byte_offset, &byte_mask, &field_mask) &&
            field_size > 0 && byte_mask != 0 && byte_offset < field_size) {
            const size_t check_len = static_cast<size_t>((std::min)(buffer_size, prop->ElementSize));
            const auto* in_bytes = static_cast<const uint8_t*>(in_buffer);
            bool set_true = false;
            for (size_t i = 0; i < check_len; ++i) {
                if (in_bytes[i] != 0) {
                    set_true = true;
                    break;
                }
            }
            uint8_t* target = reinterpret_cast<uint8_t*>(obj) + prop->Offset_Internal + byte_offset;
            uint8_t cur_byte = 0;
            if (!seh_read_bytes(target, &cur_byte, 1)) {
                return LH_ERR_INVALID_ARG;
            }
            if (set_true) {
                cur_byte = static_cast<uint8_t>(cur_byte | byte_mask);
            } else {
                cur_byte = static_cast<uint8_t>(cur_byte & static_cast<uint8_t>(~byte_mask));
            }
            if (!seh_write_bytes(target, &cur_byte, 1)) {
                return LH_ERR_INVALID_ARG;
            }
            return LH_OK;
        }
    }

    if (buffer_size < prop->ElementSize) {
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
    if (!wstr || wchars_with_null <= 0) {
        if (out_utf8 && buffer_size > 0) {
            out_utf8[0] = '\0';
        }
        return 0;
    }
    int32_t char_len = wchars_with_null;
    if (wstr[char_len - 1] == L'\0') {
        --char_len;
    }
    if (char_len <= 0) {
        if (out_utf8 && buffer_size > 0) {
            out_utf8[0] = '\0';
        }
        return 0;
    }
    int needed = WideCharToMultiByte(CP_UTF8, 0, wstr, char_len, nullptr, 0, nullptr, nullptr);
    if (needed <= 0) {
        if (out_utf8 && buffer_size > 0) {
            out_utf8[0] = '\0';
        }
        return 0;
    }
    if (!out_utf8 || buffer_size <= 0) {
        return needed;
    }
    if (needed >= buffer_size) {
        int written = WideCharToMultiByte(CP_UTF8, 0, wstr, char_len, out_utf8, buffer_size - 1, nullptr, nullptr);
        int32_t safe_len = (written > 0) ? written : 0;
        out_utf8[safe_len] = '\0';
        return needed;
    }
    int written = WideCharToMultiByte(CP_UTF8, 0, wstr, char_len, out_utf8, buffer_size, nullptr, nullptr);
    int32_t safe_len = (written > 0) ? written : 0;
    out_utf8[safe_len] = '\0';
    return needed;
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

bool seh_invoke_process_event_safe(UE5Context& ue, UObject* obj, UFunction* fn, void* params) {
    __try {
        ue.invoke_process_event(obj, fn, params);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

int32_t api_ftext_to_string(const void* ftext_ptr, char* out_utf8, int32_t buffer_size) {
    if (!ftext_ptr) {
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

    // Converting an arbitrary/malformed FText (e.g. read from an unknown struct
    // layout) can dereference an invalid shared pointer inside engine code.
    // Guard the engine call so bad input returns an error instead of crashing.
    if (!seh_invoke_process_event_safe(ue, ktl_cdo, fn_conv, params.data())) {
        return LH_ERR_INTERNAL;
    }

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
    if (!seh_is_live_uobject(uobj)) {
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
    if (!seh_is_live_uobject(obj) || !prop_name || !*prop_name) {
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
    if (!seh_is_live_uobject(static_cast<const UObject*>(uclass))) {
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

int32_t api_get_function_info(
    void* ufunction,
    int32_t* out_parms_size,
    int32_t* out_num_parms,
    uint32_t* out_function_flags,
    int32_t* out_return_offset) {
    auto* fn = static_cast<const UFunction*>(ufunction);
    if (!seh_is_live_uobject(fn)) {
        return LH_ERR_INVALID_ARG;
    }
    if (!seh_read_ufunction_info(fn, out_parms_size, out_num_parms, out_function_flags, out_return_offset)) {
        return LH_ERR_INVALID_ARG;
    }
    return LH_OK;
}

int32_t api_find_live_instances(
    void* target_uclass,
    int32_t require_persistent_level,
    void** out_objects,
    int32_t max_objects) {
    auto* target_cls = static_cast<const UStruct*>(target_uclass);
    if (!seh_is_live_uobject(target_cls)) {
        return LH_ERR_INVALID_ARG;
    }
    if (max_objects < 0 || (max_objects > 0 && !out_objects)) {
        return LH_ERR_INVALID_ARG;
    }

    auto& ue = UE5Context::instance();
    FUObjectArray* gobj = ue.gobjects();
    if (!gobj) {
        return 0;
    }

    constexpr int32_t kRfClassDefaultObject = 0x10;
    constexpr int32_t kRfArchetypeObject = 0x20;
    constexpr int32_t kSkipFlags = kRfClassDefaultObject | kRfArchetypeObject;

    uint32_t persistent_comp_idx = 0;
    bool have_persistent_fname = false;
    if (require_persistent_level != 0) {
        const uint64_t raw = ue.string_to_fname("PersistentLevel");
        if (raw != 0) {
            persistent_comp_idx = FName::from_raw(raw).ComparisonIndex;
            have_persistent_fname = true;
        }
    }

    const int32_t count = ue.get_object_count();
    int32_t found = 0;

    // Fast path: cache positive/negative ClassPrivate -> IsA(target_cls) decisions per scan.
    // Avoids walking SuperStruct chains 200k+ times during a single GUObjectArray sweep.
    const int32_t max_classes_cache = 256;
    const UStruct* is_a_yes[max_classes_cache]{};
    int32_t is_a_yes_count = 0;
    const UStruct* is_a_no[max_classes_cache]{};
    int32_t is_a_no_count = 0;

    for (int32_t i = 0; i < count; ++i) {
        UObject* obj = ue.get_object_by_index(i);
        if (!obj) {
            continue;
        }

        int32_t flags = 0;
        UClass* cls = nullptr;
        UObject* outer = nullptr;
        if (!seh_read_uobject_fast(obj, i, &flags, &cls, &outer)) {
            continue;
        }
        if ((flags & kSkipFlags) != 0 || !cls) {
            continue;
        }

        // Fastest possible check first: pointer equality + small per-scan IsA cache
        bool is_a = (cls == target_cls);
        if (!is_a) {
            bool known = false;
            for (int32_t k = 0; k < is_a_no_count; ++k) {
                if (is_a_no[k] == cls) { known = true; break; }
            }
            if (known) {
                continue;
            }
            for (int32_t k = 0; k < is_a_yes_count; ++k) {
                if (is_a_yes[k] == cls) { is_a = true; known = true; break; }
            }
            if (!known) {
                const UStruct* cur_cls = cls;
                for (int depth = 0; depth < 32 && is_valid_user_ptr(cur_cls); ++depth) {
                    if (cur_cls == target_cls) {
                        is_a = true;
                        break;
                    }
                    UStruct* super = nullptr;
                    if (!seh_read_super_struct(cur_cls, &super)) {
                        break;
                    }
                    cur_cls = super;
                }
                if (is_a && is_a_yes_count < max_classes_cache) {
                    is_a_yes[is_a_yes_count++] = cls;
                } else if (!is_a && is_a_no_count < max_classes_cache) {
                    is_a_no[is_a_no_count++] = cls;
                }
            }
        }
        if (!is_a) {
            continue;
        }

        if (require_persistent_level != 0) {
            bool in_persistent = false;
            const UObject* cur_outer = outer;
            for (int depth = 0; depth < 16 && is_valid_user_ptr(cur_outer); ++depth) {
                FName o_name{};
                UObject* next_outer = nullptr;
                if (!seh_read_uobject_basic(cur_outer, &o_name, nullptr, &next_outer)) {
                    break;
                }
                if (have_persistent_fname) {
                    if (o_name.ComparisonIndex == persistent_comp_idx && o_name.Number == 0) {
                        in_persistent = true;
                        break;
                    }
                } else {
                    char o_buf[128]{};
                    if (seh_read_fname_entry(ue.gnames(), o_name, o_buf, sizeof(o_buf)) &&
                        std::strcmp(o_buf, "PersistentLevel") == 0) {
                        in_persistent = true;
                        break;
                    }
                }
                cur_outer = next_outer;
            }
            if (!in_persistent) {
                continue;
            }
        }

        if (out_objects && max_objects > 0) {
            out_objects[found++] = obj;
            if (found >= max_objects) {
                break;
            }
        } else {
            ++found;
        }
    }

    return found;
}

int32_t api_get_array_element_info(
    void* uobject,
    const char* prop_name,
    int32_t* out_element_size,
    void** out_inner_ustruct) {
    auto* obj = static_cast<const UObject*>(uobject);
    if (!seh_is_live_uobject(obj) || !prop_name || !*prop_name) {
        return LH_ERR_INVALID_ARG;
    }
    FProperty* prop = UE5Context::instance().find_property(obj->ClassPrivate, prop_name);
    if (!prop) {
        return LH_ERR_NOT_FOUND;
    }
    FProperty* inner = nullptr;
    int32_t elem_size = 0;
    UStruct* inner_struct = nullptr;
    if (!seh_read_array_inner(prop, &inner, &elem_size, &inner_struct) || !inner || elem_size <= 0) {
        return LH_ERR_NOT_FOUND;
    }
    if (out_element_size) {
        *out_element_size = elem_size;
    }
    if (out_inner_ustruct) {
        *out_inner_ustruct = inner_struct;
    }
    return LH_OK;
}

int32_t api_read_array_element_raw(
    void* uobject,
    const char* prop_name,
    int32_t index,
    void* out_buffer,
    int32_t buffer_size) {
    auto* obj = static_cast<const UObject*>(uobject);
    if (!seh_is_live_uobject(obj) || !prop_name || !*prop_name || index < 0 || !out_buffer || buffer_size <= 0) {
        return LH_ERR_INVALID_ARG;
    }
    FProperty* prop = UE5Context::instance().find_property(obj->ClassPrivate, prop_name);
    if (!prop || prop->Offset_Internal < 0) {
        return LH_ERR_NOT_FOUND;
    }

    int32_t elem_size = 0;
    if (!seh_read_array_inner(prop, nullptr, &elem_size, nullptr) || elem_size <= 0) {
        elem_size = buffer_size;
    }
    if (buffer_size < elem_size) {
        return LH_ERR_INVALID_ARG;
    }

    UeTArrayRaw arr{};
    if (!seh_read_bytes(reinterpret_cast<const uint8_t*>(obj) + prop->Offset_Internal, &arr, sizeof(arr))) {
        return LH_ERR_INVALID_ARG;
    }
    if (!is_valid_user_ptr(arr.Data) || index >= arr.Num) {
        return LH_ERR_INVALID_ARG;
    }

    const uint8_t* elem_ptr = arr.Data + static_cast<size_t>(index) * static_cast<size_t>(elem_size);
    if (!seh_read_bytes(elem_ptr, out_buffer, static_cast<size_t>(elem_size))) {
        return LH_ERR_INVALID_ARG;
    }
    return LH_OK;
}

int32_t api_write_object_string_property(
    void* uobject,
    const char* prop_name,
    const char* utf8_value) {
    auto* obj = static_cast<UObject*>(uobject);
    if (!seh_is_live_uobject(obj) || !prop_name || !*prop_name || !utf8_value) {
        return LH_ERR_INVALID_ARG;
    }
    auto& ue = UE5Context::instance();
    FProperty* prop = ue.find_property(obj->ClassPrivate, prop_name);
    if (!prop || prop->Offset_Internal < 0) {
        return LH_ERR_NOT_FOUND;
    }

    char field_type[128]{};
    const bool have_type = seh_get_field_class_name(prop, field_type, sizeof(field_type));
    const bool is_ftext = (have_type && std::strcmp(field_type, "TextProperty") == 0) ||
                          (!have_type && prop->ElementSize == 24);
    const bool is_fstring = (have_type && std::strcmp(field_type, "StrProperty") == 0) ||
                            (!have_type && prop->ElementSize == 16);

    uint8_t* field_ptr = reinterpret_cast<uint8_t*>(obj) + prop->Offset_Internal;

    if (is_ftext && prop->ElementSize > 0) {
        std::vector<uint8_t> ftext_buf(static_cast<size_t>(prop->ElementSize), 0);
        const int32_t rc = api_string_to_ftext(utf8_value, ftext_buf.data(), prop->ElementSize);
        if (rc != LH_OK) {
            return rc;
        }
        if (!seh_write_bytes(field_ptr, ftext_buf.data(), ftext_buf.size())) {
            return LH_ERR_INVALID_ARG;
        }
        return LH_OK;
    }

    if (is_fstring) {
        struct UeFStringMut {
            wchar_t* Data;
            int32_t Num;
            int32_t Max;
        };

        std::wstring wide;
        const int utf8_len = static_cast<int>(std::strlen(utf8_value));
        if (utf8_len > 0) {
            const int needed = MultiByteToWideChar(CP_UTF8, 0, utf8_value, utf8_len, nullptr, 0);
            if (needed > 0) {
                wide.resize(static_cast<size_t>(needed));
                MultiByteToWideChar(CP_UTF8, 0, utf8_value, utf8_len, wide.data(), needed);
            }
        }
        const int32_t new_num = wide.empty() ? 0 : static_cast<int32_t>(wide.size()) + 1;

        UeFStringMut existing{};
        if (!seh_read_bytes(field_ptr, &existing, sizeof(existing))) {
            return LH_ERR_INVALID_ARG;
        }

        // Fast & leak-free path: existing UE buffer is large enough to overwrite in-place
        if (new_num == 0) {
            if (is_valid_user_ptr_2byte(existing.Data) && existing.Max > 0) {
                wchar_t nul = L'\0';
                seh_write_bytes(existing.Data, &nul, sizeof(nul));
            }
            existing.Num = 0;
            return seh_write_bytes(field_ptr, &existing, sizeof(existing)) ? LH_OK : LH_ERR_INVALID_ARG;
        }

        if (is_valid_user_ptr_2byte(existing.Data) && existing.Max >= new_num) {
            if (!seh_write_bytes(existing.Data, wide.c_str(), static_cast<size_t>(new_num) * sizeof(wchar_t))) {
                return LH_ERR_INVALID_ARG;
            }
            existing.Num = new_num;
            return seh_write_bytes(field_ptr, &existing, sizeof(existing)) ? LH_OK : LH_ERR_INVALID_ARG;
        }

        // Allocate a UE-owned FString via Conv_StringToText -> Conv_TextToString
        UClass* ktl_cls = ue.find_class("KismetTextLibrary");
        UObject* ktl_cdo = get_kismet_text_library_cdo();
        UFunction* fn_t2s = ktl_cls ? ue.find_function(ktl_cls, "Conv_TextToString") : nullptr;
        if (!ktl_cdo || !fn_t2s || fn_t2s->ParmsSize == 0) {
            return LH_ERR_NOT_FOUND;
        }
        FProperty* prop_in = ue.find_property(fn_t2s, "InText");
        if (!prop_in) prop_in = ue.find_property(fn_t2s, "inText");
        if (!prop_in && fn_t2s->ChildProperties) prop_in = static_cast<FProperty*>(fn_t2s->ChildProperties);
        FProperty* prop_ret = ue.find_property(fn_t2s, "ReturnValue");
        if (!prop_in || !prop_ret || prop_in->Offset_Internal < 0 || prop_in->ElementSize <= 0 || prop_ret->Offset_Internal < 0) {
            return LH_ERR_NOT_FOUND;
        }

        std::vector<uint8_t> ftext_buf(static_cast<size_t>(prop_in->ElementSize), 0);
        const int32_t rc = api_string_to_ftext(utf8_value, ftext_buf.data(), prop_in->ElementSize);
        if (rc != LH_OK) {
            return rc;
        }

        std::vector<uint8_t> params(fn_t2s->ParmsSize, 0);
        std::memcpy(params.data() + prop_in->Offset_Internal, ftext_buf.data(), ftext_buf.size());
        ue.invoke_process_event(ktl_cdo, fn_t2s, params.data());

        UeFStringMut new_fstr{};
        std::memcpy(&new_fstr, params.data() + prop_ret->Offset_Internal, sizeof(new_fstr));
        if (!seh_write_bytes(field_ptr, &new_fstr, sizeof(new_fstr))) {
            return LH_ERR_INVALID_ARG;
        }
        return LH_OK;
    }

    return LH_ERR_INVALID_ARG;
}

bool seh_find_datatable_row_impl(
    const void* udatatable,
    uint64_t row_fname,
    void** out_row_data_ptr,
    void** out_row_ustruct) {
    struct UeTBitArray {
        uint32_t InlineData[4];
        uint32_t* SecondaryData;
        int32_t NumBits;
        int32_t MaxBits;
    };
    struct UeTSparseArrayHeader {
        uint8_t* Data;
        int32_t Num;
        int32_t Max;
        UeTBitArray AllocationFlags;
    };
    struct UeRowSetElement {
        FName Key;
        uint8_t* Value;
        int32_t HashNextId;
        int32_t HashIndex;
    };
    static_assert(sizeof(UeRowSetElement) == 24, "TSetElement<TPair<FName, uint8*>> must be 24 bytes");

    const auto* base = static_cast<const uint8_t*>(udatatable);
    __try {
        void* row_struct = nullptr;
        std::memcpy(&row_struct, base + 0x28, sizeof(row_struct));

        UeTSparseArrayHeader sparse{};
        std::memcpy(&sparse, base + 0x30, sizeof(sparse));

        if (!is_valid_user_ptr(sparse.Data) || sparse.Num <= 0 || sparse.Num > 1000000) {
            return false;
        }

        const uint32_t* flag_words = sparse.AllocationFlags.SecondaryData
            ? sparse.AllocationFlags.SecondaryData
            : sparse.AllocationFlags.InlineData;
        if (sparse.AllocationFlags.SecondaryData && !is_valid_user_ptr(flag_words)) {
            return false;
        }

        const int32_t limit = (std::min)(sparse.Num, sparse.AllocationFlags.NumBits);
        for (int32_t i = 0; i < limit; ++i) {
            const uint32_t word = flag_words[i >> 5];
            if ((word & (1u << (i & 31))) == 0) {
                continue;
            }
            UeRowSetElement elem{};
            std::memcpy(&elem, sparse.Data + static_cast<size_t>(i) * sizeof(UeRowSetElement), sizeof(elem));
            if (elem.Key.to_raw() == row_fname && is_valid_user_ptr(elem.Value)) {
                *out_row_data_ptr = elem.Value;
                if (out_row_ustruct) {
                    *out_row_ustruct = row_struct;
                }
                return true;
            }
        }
        return false;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

int32_t api_find_datatable_row(
    void* udatatable,
    uint64_t row_fname,
    void** out_row_data_ptr,
    void** out_row_ustruct) {
    if (!seh_is_live_uobject(static_cast<const UObject*>(udatatable)) || !out_row_data_ptr) {
        return LH_ERR_INVALID_ARG;
    }
    *out_row_data_ptr = nullptr;
    if (out_row_ustruct) {
        *out_row_ustruct = nullptr;
    }
    if (!seh_find_datatable_row_impl(udatatable, row_fname, out_row_data_ptr, out_row_ustruct)) {
        return LH_ERR_NOT_FOUND;
    }
    return LH_OK;
}

int32_t api_set_text_input_capture(
    int32_t enabled,
    LhTextInputCallback callback,
    void* user_data) {
    return HookManager::instance().set_text_input_capture(enabled != 0, callback, user_data);
}

bool seh_invoke_process_event(UE5Context& ue, UObject* obj, UFunction* fn, void* params) {
    if (!seh_is_live_uobject(obj) || !seh_is_live_uobject(fn)) {
        return false;
    }
    __try {
        ue.invoke_process_event(obj, fn, params);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

uint64_t api_fname_find_or_add(const char* utf8_name, int32_t allow_create) {
    if (!utf8_name || !*utf8_name) {
        return 0;
    }
    auto& ue = UE5Context::instance();
    const uint64_t existing = ue.string_to_fname(utf8_name);
    if (existing != 0 || allow_create == 0) {
        return existing;
    }

    UClass* ksl_cls = ue.find_class("KismetStringLibrary");
    if (!ksl_cls) {
        return 0;
    }
    static UObject* s_ksl_cdo = nullptr;
    if (s_ksl_cdo && !seh_is_live_uobject(s_ksl_cdo)) {
        s_ksl_cdo = nullptr;
    }
    if (!s_ksl_cdo) {
        const int32_t count = ue.get_object_count();
        for (int32_t i = 0; i < count; ++i) {
            UObject* obj = ue.get_object_by_index(i);
            if (obj && ue.get_object_name(obj) == "Default__KismetStringLibrary") {
                s_ksl_cdo = obj;
                break;
            }
        }
    }
    UFunction* fn_conv = ue.find_function(ksl_cls, "Conv_StringToName");
    if (!s_ksl_cdo || !fn_conv || fn_conv->ParmsSize == 0) {
        return 0;
    }
    FProperty* prop_in = ue.find_property(fn_conv, "InString");
    if (!prop_in) prop_in = ue.find_property(fn_conv, "inString");
    if (!prop_in && fn_conv->ChildProperties) prop_in = static_cast<FProperty*>(fn_conv->ChildProperties);
    FProperty* prop_ret = ue.find_property(fn_conv, "ReturnValue");
    if (!prop_in || !prop_ret || prop_in->Offset_Internal < 0 || prop_ret->Offset_Internal < 0) {
        return 0;
    }

    std::wstring wide;
    const int utf8_len = static_cast<int>(std::strlen(utf8_name));
    if (utf8_len > 0) {
        const int needed = MultiByteToWideChar(CP_UTF8, 0, utf8_name, utf8_len, nullptr, 0);
        if (needed > 0) {
            wide.resize(static_cast<size_t>(needed));
            MultiByteToWideChar(CP_UTF8, 0, utf8_name, utf8_len, wide.data(), needed);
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
    if (static_cast<size_t>(prop_in->Offset_Internal) + sizeof(fstr) > params.size() ||
        static_cast<size_t>(prop_ret->Offset_Internal) + sizeof(FName) > params.size()) {
        return 0;
    }
    std::memcpy(params.data() + prop_in->Offset_Internal, &fstr, sizeof(fstr));
    if (!seh_invoke_process_event(ue, s_ksl_cdo, fn_conv, params.data())) {
        return 0;
    }

    FName result{};
    std::memcpy(&result, params.data() + prop_ret->Offset_Internal, sizeof(result));
    return result.to_raw();
}

int32_t api_export_class_metadata_ex(
    void* uclass,
    int32_t include_super,
    char* out_json,
    int32_t buffer_size) {
    auto* root_cls = static_cast<UStruct*>(uclass);
    if (!seh_is_live_uobject(root_cls)) {
        return LH_ERR_INVALID_ARG;
    }

    auto& ue = UE5Context::instance();
    char name_buf[256]{};
    auto safe_obj_name = [&](const UObject* o) -> std::string {
        FName fn{};
        if (!seh_read_uobject_basic(o, &fn, nullptr, nullptr)) return {};
        if (!seh_read_fname_entry(ue.gnames(), fn, name_buf, sizeof(name_buf))) return {};
        return std::string(name_buf);
    };

    std::string cls_name = safe_obj_name(root_cls);
    UStruct* first_super = nullptr;
    seh_read_super_struct(root_cls, &first_super);
    std::string super_name = first_super ? safe_obj_name(first_super) : "";

    // Build SuperStruct chain
    std::vector<UStruct*> chain;
    chain.push_back(root_cls);
    std::vector<std::string> super_names;
    {
        UStruct* cur = first_super;
        for (int depth = 0; depth < 32 && seh_is_live_uobject(cur); ++depth) {
            super_names.push_back(safe_obj_name(cur));
            if (include_super != 0) {
                chain.push_back(cur);
            }
            UStruct* next_super = nullptr;
            if (!seh_read_super_struct(cur, &next_super)) break;
            cur = next_super;
        }
    }

    std::ostringstream oss;
    oss << "{\"name\":\"" << json_escape(cls_name)
        << "\",\"super\":\"" << json_escape(super_name)
        << "\",\"supers\":[";
    for (size_t i = 0; i < super_names.size(); ++i) {
        if (i > 0) oss << ",";
        oss << "\"" << json_escape(super_names[i]) << "\"";
    }

    oss << "],\"properties\":[";
    bool first_prop = true;
    for (UStruct* s : chain) {
        const std::string owner_name = safe_obj_name(s);
        FField* props = nullptr;
        if (!seh_read_struct_lists(s, &props, nullptr, nullptr)) continue;
        for (FField* f = props; is_valid_user_ptr(f);) {
            FName pname{};
            int32_t offset = 0;
            int32_t elem_size = 0;
            FField* next_f = nullptr;
            if (!seh_read_fproperty_basic(f, &pname, &offset, &elem_size, &next_f)) break;

            char pbuf[256]{};
            seh_read_fname_entry(ue.gnames(), pname, pbuf, sizeof(pbuf));
            char tbuf[128]{};
            seh_get_field_class_name(f, tbuf, sizeof(tbuf));

            if (!first_prop) oss << ",";
            first_prop = false;
            oss << "{\"name\":\"" << json_escape(pbuf)
                << "\",\"type\":\"" << json_escape(tbuf)
                << "\",\"offset\":" << offset
                << ",\"size\":" << elem_size
                << ",\"owner\":\"" << json_escape(owner_name) << "\"}";
            f = next_f;
        }
    }

    oss << "],\"functions\":[";
    bool first_fn = true;
    for (UStruct* s : chain) {
        const std::string owner_name = safe_obj_name(s);
        UField* children = nullptr;
        if (!seh_read_struct_lists(s, nullptr, &children, nullptr)) continue;
        for (UField* c = children; is_valid_user_ptr(c);) {
            UField* next_c = nullptr;
            if (!seh_read_ufield_next(c, &next_c)) break;

            std::string fn_name = safe_obj_name(c);
            auto* ufn = static_cast<const UFunction*>(c);
            int32_t parms_size = 0;
            int32_t num_parms = 0;
            uint32_t fn_flags = 0;
            int32_t ret_offset = 0;
            seh_read_ufunction_info(ufn, &parms_size, &num_parms, &fn_flags, &ret_offset);

            if (!first_fn) oss << ",";
            first_fn = false;
            oss << "{\"name\":\"" << json_escape(fn_name)
                << "\",\"parmsSize\":" << parms_size
                << ",\"numParms\":" << num_parms
                << ",\"flags\":" << fn_flags
                << ",\"returnOffset\":" << ret_offset
                << ",\"owner\":\"" << json_escape(owner_name)
                << "\",\"params\":[";

            FField* fn_props = nullptr;
            if (seh_read_struct_lists(ufn, &fn_props, nullptr, nullptr)) {
                bool first_param = true;
                for (FField* pf = fn_props; is_valid_user_ptr(pf);) {
                    FName ppname{};
                    int32_t poff = 0;
                    int32_t psize = 0;
                    FField* pnext = nullptr;
                    if (!seh_read_fproperty_basic(pf, &ppname, &poff, &psize, &pnext)) break;

                    char ppbuf[256]{};
                    seh_read_fname_entry(ue.gnames(), ppname, ppbuf, sizeof(ppbuf));
                    char ptbuf[128]{};
                    seh_get_field_class_name(pf, ptbuf, sizeof(ptbuf));

                    if (!first_param) oss << ",";
                    first_param = false;
                    oss << "{\"name\":\"" << json_escape(ppbuf)
                        << "\",\"type\":\"" << json_escape(ptbuf)
                        << "\",\"offset\":" << poff
                        << ",\"size\":" << psize << "}";
                    pf = pnext;
                }
            }

            oss << "]}";
            c = next_c;
        }
    }
    oss << "]}";

    return copy_string_to_buffer(oss.str(), out_json, buffer_size);
}

void api_show_overlay_toast(const char* utf8_text, int32_t severity, float duration_seconds) {
    OverlayManager::instance().show_toast(utf8_text ? utf8_text : "", severity, duration_seconds);
}

void api_set_overlay_banner(const char* utf8_text, int32_t visible) {
    OverlayManager::instance().set_banner(utf8_text ? utf8_text : "", visible != 0);
}

LhStatus api_register_mod_button_setting(
    const char* mod_id,
    const char* key,
    const char* label,
    const char* category,
    const char* tooltip,
    LhModButtonCallback callback,
    void* user_data) {
    if (!mod_id || !*mod_id || !key || !*key || !label || !*label || !callback) {
        return LH_ERR_INVALID_ARG;
    }
    return UmgMenuManager::instance().register_button_setting(
        mod_id,
        key,
        label,
        category ? category : "",
        tooltip ? tooltip : "",
        callback,
        user_data);
}

void api_upsert_overlay_toast(
    const char* key_utf8,
    const char* text_utf8,
    int32_t severity,
    float duration_sec) {
    OverlayManager::instance().upsert_toast(
        key_utf8 ? key_utf8 : "",
        text_utf8 ? text_utf8 : "",
        severity,
        duration_sec);
}

void api_dismiss_overlay_toast(const char* key_utf8) {
    OverlayManager::instance().dismiss_toast(key_utf8 ? key_utf8 : "");
}

int32_t api_show_overlay_modal(
    const char* id_utf8,
    const char* title_utf8,
    const char* pages_delimited_utf8,
    const char* primary_btn_utf8,
    const char* close_btn_utf8,
    LhModalClosedCallback on_closed,
    void* user_data) {
    return OverlayManager::instance().show_modal(
        id_utf8 ? id_utf8 : "",
        title_utf8 ? title_utf8 : "",
        pages_delimited_utf8 ? pages_delimited_utf8 : "",
        primary_btn_utf8 ? primary_btn_utf8 : "",
        close_btn_utf8 ? close_btn_utf8 : "",
        on_closed,
        user_data);
}

void api_close_overlay_modal(void) {
    OverlayManager::instance().close_modal(0);
}

int32_t api_set_mod_setting_category(
    const char* mod_id,
    const char* key,
    const char* category_utf8) {
    if (!mod_id || !*mod_id || !key || !*key) {
        return LH_ERR_INVALID_ARG;
    }
    return OverlayManager::instance().set_setting_category(
        mod_id,
        key,
        category_utf8 ? category_utf8 : "");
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
    &api_register_key_callback,
    &api_get_function_info,
    &api_find_live_instances,
    &api_get_array_element_info,
    &api_read_array_element_raw,
    &api_write_object_string_property,
    &api_find_datatable_row,
    &api_set_text_input_capture,
    &api_fname_find_or_add,
    &api_export_class_metadata_ex,
    &api_show_overlay_toast,
    &api_set_overlay_banner,
    &api_register_mod_button_setting,
    &api_upsert_overlay_toast,
    &api_dismiss_overlay_toast,
    &api_show_overlay_modal,
    &api_close_overlay_modal,
    &api_set_mod_setting_category
};

} // namespace

const LhHostApi* get_host_api() {
    return &g_host_api;
}

} // namespace longhouse
