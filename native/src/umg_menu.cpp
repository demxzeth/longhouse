#include "longhouse/umg_menu.hpp"

#include "longhouse/hooks.hpp"
#include "longhouse/logger.hpp"
#include "longhouse/overlay.hpp"
#include "longhouse/ue5_types.hpp"

#include <Windows.h>
#include <algorithm>
#include <atomic>
#include <cctype>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

namespace longhouse {

namespace {

struct UeFString {
    const wchar_t* Data = nullptr;
    int32_t Num = 0;
    int32_t Max = 0;
};

struct UeVector2D {
    float X = 0.0f;
    float Y = 0.0f;
};

struct UeAnchors {
    UeVector2D Minimum;
    UeVector2D Maximum;
};

struct ModTabBinding {
    UObject* button = nullptr;
    std::string mod_id;
};

struct BoolOptionBinding {
    UObject* option_widget = nullptr;
    UObject* checkbox_widget = nullptr;
    std::string mod_id;
    std::string key;
};

struct FloatOptionBinding {
    UObject* option_widget = nullptr;
    UObject* slider_widget = nullptr;
    UObject* text_value_widget = nullptr;
    std::string mod_id;
    std::string key;
};

struct DropdownOptionBinding {
    UObject* option_widget = nullptr;
    UObject* left_btn = nullptr;
    UObject* right_btn = nullptr;
    UObject* text_right_widget = nullptr;
    std::string mod_id;
    std::string key;
    std::vector<std::string> options;
    int32_t selected_index = 0;
};

struct StringOptionBinding {
    UObject* option_widget = nullptr;
    UObject* text_right_widget = nullptr;
    std::string mod_id;
    std::string key;
    std::string value;
    bool is_password = false;
};

struct DropdownChoiceButton {
    UObject* button = nullptr;
    std::string mod_id;
    std::string key;
    int32_t option_index = -1; // -1 = Cancel
};

struct ModButtonSetting {
    std::string mod_id;
    std::string key;
    std::string label;
    std::string category;
    std::string tooltip;
    LhModButtonCallback callback = nullptr;
    void* user_data = nullptr;
};

struct ModButtonBinding {
    UObject* button = nullptr;
    LhModButtonCallback callback = nullptr;
    void* user_data = nullptr;
};

struct CategoryHeaderBinding {
    UObject* button = nullptr;
    std::string mod_id;
    std::string category;
};

std::atomic<UObject*> g_injected_menu{nullptr};
std::atomic<UObject*> g_mods_button{nullptr};
std::atomic<UObject*> g_pause_menu{nullptr};
std::atomic<UObject*> g_pause_mods_button{nullptr};
std::atomic<UObject*> g_active_host_menu{nullptr};
std::atomic<bool> g_active_host_is_pause{false};
std::atomic<UObject*> g_credits_template{nullptr};
std::atomic<UObject*> g_active_template{nullptr};
std::atomic<UObject*> g_mods_screen{nullptr};
std::atomic<UObject*> g_reset_button{nullptr};
std::atomic<UObject*> g_back_button{nullptr};
std::atomic<bool> g_close_requested{false};
std::atomic<bool> g_edit_active{false};

std::mutex g_edit_mutex;
std::wstring g_edit_buffer;
std::string g_edit_mod_id;
std::string g_edit_key;
bool g_edit_is_password = false;
UObject* g_edit_option_widget = nullptr;
UObject* g_edit_text_right = nullptr;

std::mutex g_bindings_mutex;
std::string g_selected_mod_id;
UObject* g_game_panel = nullptr;
UObject* g_game_settings_panel = nullptr;
std::vector<ModTabBinding> g_mod_tab_buttons;
std::vector<BoolOptionBinding> g_bool_bindings;
std::vector<FloatOptionBinding> g_float_bindings;
std::vector<DropdownOptionBinding> g_dropdown_bindings;
std::vector<StringOptionBinding> g_string_bindings;
std::vector<DropdownChoiceButton> g_dropdown_choice_buttons;
std::vector<ModButtonSetting> g_registered_button_settings;
std::vector<ModButtonBinding> g_button_bindings;
std::vector<CategoryHeaderBinding> g_category_header_bindings;
std::unordered_map<std::string, bool> g_category_expanded;
std::vector<uint64_t> g_dynamic_hook_handles;
bool g_option_hooks_registered = false;

std::string wide_to_utf8(const std::wstring& wide) {
    if (wide.empty()) return {};
    int needed = WideCharToMultiByte(CP_UTF8, 0, wide.data(), static_cast<int>(wide.size()), nullptr, 0, nullptr, nullptr);
    if (needed <= 0) return {};
    std::string out(static_cast<size_t>(needed), '\0');
    WideCharToMultiByte(CP_UTF8, 0, wide.data(), static_cast<int>(wide.size()), out.data(), needed, nullptr, nullptr);
    return out;
}

bool contains_ci(std::string_view haystack, std::string_view needle) {
    if (needle.empty() || haystack.size() < needle.size()) return false;
    auto it = std::search(
        haystack.begin(), haystack.end(),
        needle.begin(), needle.end(),
        [](char a, char b) {
            return std::tolower(static_cast<unsigned char>(a)) ==
                   std::tolower(static_cast<unsigned char>(b));
        });
    return it != haystack.end();
}

std::wstring utf8_to_wide(std::string_view utf8) {
    if (utf8.empty()) return {};
    int needed = MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), nullptr, 0);
    if (needed <= 0) return {};
    std::wstring out(static_cast<size_t>(needed), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), out.data(), needed);
    return out;
}

UObject* find_object_by_short_name(std::string_view short_name) {
    auto& ue = UE5Context::instance();
    const int32_t count = ue.get_object_count();
    for (int32_t i = 0; i < count; ++i) {
        UObject* obj = ue.get_object_by_index(i);
        if (obj && ue.get_object_name(obj) == short_name) {
            return obj;
        }
    }
    return nullptr;
}

template <typename T>
bool read_prop(UObject* obj, UClass* cls, std::string_view prop_name, T& out_val) {
    if (!obj || !cls) return false;
    FProperty* prop = UE5Context::instance().find_property(cls, prop_name);
    if (!prop || prop->Offset_Internal <= 0) return false;
    std::memcpy(&out_val, reinterpret_cast<const uint8_t*>(obj) + prop->Offset_Internal, sizeof(T));
    return true;
}

template <typename T>
bool write_prop(UObject* obj, UClass* cls, std::string_view prop_name, const T& val) {
    if (!obj || !cls) return false;
    FProperty* prop = UE5Context::instance().find_property(cls, prop_name);
    if (!prop || prop->Offset_Internal <= 0 || static_cast<size_t>(prop->ElementSize) < sizeof(T)) {
        return false;
    }
    std::memcpy(reinterpret_cast<uint8_t*>(obj) + prop->Offset_Internal, &val, sizeof(T));
    return true;
}

void copy_prop_bytes(UObject* dst, UObject* src, UClass* cls, std::string_view prop_name, size_t expected_size) {
    if (!dst || !src || !cls) return;
    FProperty* prop = UE5Context::instance().find_property(cls, prop_name);
    if (prop && prop->Offset_Internal > 0 && static_cast<size_t>(prop->ElementSize) == expected_size) {
        std::memcpy(
            reinterpret_cast<uint8_t*>(dst) + prop->Offset_Internal,
            reinterpret_cast<const uint8_t*>(src) + prop->Offset_Internal,
            expected_size);
    }
}

FProperty* find_param_or_first(UFunction* fn, std::initializer_list<std::string_view> names) {
    auto& ue = UE5Context::instance();
    for (auto n : names) {
        if (FProperty* p = ue.find_property(fn, n)) return p;
    }
    return fn && fn->ChildProperties ? static_cast<FProperty*>(fn->ChildProperties) : nullptr;
}

template <typename T>
void write_param(std::vector<uint8_t>& buf, UFunction* fn, std::initializer_list<std::string_view> names, const T& val) {
    if (FProperty* prop = find_param_or_first(fn, names)) {
        if (prop->Offset_Internal >= 0 &&
            static_cast<size_t>(prop->Offset_Internal) + sizeof(T) <= buf.size()) {
            std::memcpy(buf.data() + prop->Offset_Internal, &val, sizeof(T));
        }
    }
}

template <typename T>
bool read_return(const std::vector<uint8_t>& buf, UFunction* fn, T& out_val) {
    if (FProperty* ret_p = UE5Context::instance().find_property(fn, "ReturnValue")) {
        if (ret_p->Offset_Internal >= 0 &&
            static_cast<size_t>(ret_p->Offset_Internal) + sizeof(T) <= buf.size()) {
            std::memcpy(&out_val, buf.data() + ret_p->Offset_Internal, sizeof(T));
            return true;
        }
    }
    return false;
}

template <typename T>
bool invoke_getter(UObject* target, const char* fn_name, T& out_val) {
    if (!target || !target->ClassPrivate) return false;
    auto& ue = UE5Context::instance();
    UFunction* fn = ue.find_function(target->ClassPrivate, fn_name);
    if (!fn || fn->ParmsSize < sizeof(T)) return false;
    std::vector<uint8_t> params(fn->ParmsSize, 0);
    ue.invoke_process_event(target, fn, params.data());
    return read_return(params, fn, out_val);
}

template <typename T>
void invoke_setter(UObject* target, const char* fn_name, std::initializer_list<std::string_view> param_names, const T& val) {
    if (!target || !target->ClassPrivate) return;
    auto& ue = UE5Context::instance();
    UFunction* fn = ue.find_function(target->ClassPrivate, fn_name);
    if (!fn || fn->ParmsSize < sizeof(T)) return;
    std::vector<uint8_t> params(fn->ParmsSize, 0);
    write_param(params, fn, param_names, val);
    ue.invoke_process_event(target, fn, params.data());
}

void set_widget_render_opacity(UObject* widget, float opacity) {
    if (!widget || !widget->ClassPrivate) return;
    invoke_setter(widget, "SetRenderOpacity", {"InOpacity"}, opacity);
}

void set_widget_visibility(UObject* widget, uint8_t vis) {
    if (!widget || !widget->ClassPrivate) return;
    auto& ue = UE5Context::instance();
    if (UFunction* fn = ue.find_function(widget->ClassPrivate, "SetVisibility")) {
        if (fn->ParmsSize >= 1) {
            std::vector<uint8_t> p(fn->ParmsSize, 0);
            p[0] = vis; // 0 = Visible, 1 = Collapsed
            ue.invoke_process_event(widget, fn, p.data());
        }
    }
}

bool convert_and_set_ftext(
    UObject* owner_widget,
    UClass* owner_cls,
    std::string_view owner_ftext_prop,
    UObject* text_block,
    const std::wstring& label) {
    auto& ue = UE5Context::instance();
    UClass* ktl_cls = ue.find_class("KismetTextLibrary");
    UObject* ktl_cdo = find_object_by_short_name("Default__KismetTextLibrary");
    UFunction* fn_conv = ktl_cls ? ue.find_function(ktl_cls, "Conv_StringToText") : nullptr;
    if (!ktl_cdo || !fn_conv || fn_conv->ParmsSize == 0) return false;

    FProperty* prop_in_str = find_param_or_first(fn_conv, {"inString", "InString"});
    FProperty* prop_conv_ret = ue.find_property(fn_conv, "ReturnValue");
    if (!prop_in_str || !prop_conv_ret || prop_conv_ret->ElementSize <= 0) return false;

    std::vector<uint8_t> conv_params(fn_conv->ParmsSize, 0);
    const int32_t str_len = static_cast<int32_t>(label.size()) + 1;
    UeFString fstr{label.c_str(), str_len, str_len};
    std::memcpy(conv_params.data() + prop_in_str->Offset_Internal, &fstr, sizeof(fstr));
    ue.invoke_process_event(ktl_cdo, fn_conv, conv_params.data());

    const uint8_t* ftext_ptr = conv_params.data() + prop_conv_ret->Offset_Internal;
    const size_t ftext_sz = static_cast<size_t>(prop_conv_ret->ElementSize);

    if (owner_widget && owner_cls && !owner_ftext_prop.empty()) {
        if (FProperty* prop_owner = ue.find_property(owner_cls, owner_ftext_prop)) {
            if (prop_owner->Offset_Internal > 0 && prop_owner->ElementSize == static_cast<int32_t>(ftext_sz)) {
                std::memcpy(reinterpret_cast<uint8_t*>(owner_widget) + prop_owner->Offset_Internal, ftext_ptr, ftext_sz);
            }
        }
    }

    if (text_block && text_block->ClassPrivate) {
        if (UFunction* fn_set_text = ue.find_function(text_block->ClassPrivate, "SetText")) {
            if (FProperty* prop_in_text = find_param_or_first(fn_set_text, {"InText", "inText"})) {
                if (prop_in_text->ElementSize == static_cast<int32_t>(ftext_sz) && fn_set_text->ParmsSize > 0) {
                    std::vector<uint8_t> set_params(fn_set_text->ParmsSize, 0);
                    std::memcpy(set_params.data() + prop_in_text->Offset_Internal, ftext_ptr, ftext_sz);
                    ue.invoke_process_event(text_block, fn_set_text, set_params.data());
                    return true;
                }
            }
        }

        // UI_AdvancedTextBlock_C wraps a TextBlock named TextToAnimate and exposes ChangeText(FText).
        bool updated = false;
        if (UFunction* fn_change_text = ue.find_function(text_block->ClassPrivate, "ChangeText")) {
            if (FProperty* prop_in = find_param_or_first(fn_change_text, {"NewText", "Text", "InText", "inText"})) {
                if (prop_in->ElementSize == static_cast<int32_t>(ftext_sz) && fn_change_text->ParmsSize > 0) {
                    std::vector<uint8_t> ch_params(fn_change_text->ParmsSize, 0);
                    std::memcpy(ch_params.data() + prop_in->Offset_Internal, ftext_ptr, ftext_sz);
                    ue.invoke_process_event(text_block, fn_change_text, ch_params.data());
                    updated = true;
                }
            }
        }

        UObject* inner_tb = nullptr;
        if (read_prop(text_block, text_block->ClassPrivate, "TextToAnimate", inner_tb) && inner_tb && inner_tb->ClassPrivate) {
            if (UFunction* fn_set_inner = ue.find_function(inner_tb->ClassPrivate, "SetText")) {
                if (FProperty* prop_in_text = find_param_or_first(fn_set_inner, {"InText", "inText"})) {
                    if (prop_in_text->ElementSize == static_cast<int32_t>(ftext_sz) && fn_set_inner->ParmsSize > 0) {
                        std::vector<uint8_t> set_params(fn_set_inner->ParmsSize, 0);
                        std::memcpy(set_params.data() + prop_in_text->Offset_Internal, ftext_ptr, ftext_sz);
                        ue.invoke_process_event(inner_tb, fn_set_inner, set_params.data());
                        updated = true;
                    }
                }
            }
        }

        if (updated) {
            return true;
        }
    }
    return false;
}

UObject* create_widget_instance(UObject* world_ctx, UClass* widget_cls) {
    if (!world_ctx || !widget_cls) return nullptr;
    auto& ue = UE5Context::instance();
    UClass* wbl_cls = ue.find_class("WidgetBlueprintLibrary");
    UObject* wbl_cdo = find_object_by_short_name("Default__WidgetBlueprintLibrary");
    UFunction* fn_create = wbl_cls ? ue.find_function(wbl_cls, "Create") : nullptr;
    if (!wbl_cdo || !fn_create || fn_create->ParmsSize == 0) return nullptr;

    std::vector<uint8_t> params(fn_create->ParmsSize, 0);
    write_param(params, fn_create, {"WorldContextObject"}, world_ctx);
    write_param(params, fn_create, {"WidgetType"}, widget_cls);
    void* null_pc = nullptr;
    write_param(params, fn_create, {"OwningPlayer"}, null_pc);
    ue.invoke_process_event(wbl_cdo, fn_create, params.data());

    UObject* out = nullptr;
    read_return(params, fn_create, out);
    return out;
}

void add_child_to_panel(UObject* panel, UObject* child) {
    if (!panel || !panel->ClassPrivate || !child) return;
    auto& ue = UE5Context::instance();
    UFunction* fn_add = ue.find_function(panel->ClassPrivate, "AddChildToVerticalBox");
    if (!fn_add) fn_add = ue.find_function(panel->ClassPrivate, "AddChild");
    if (fn_add && fn_add->ParmsSize > 0) {
        std::vector<uint8_t> p(fn_add->ParmsSize, 0);
        write_param(p, fn_add, {"Content"}, child);
        ue.invoke_process_event(panel, fn_add, p.data());
    }
}

UObject* create_vanilla_menu_button(
    UObject* world_ctx,
    UObject* parent_panel,
    UObject* target_vbox,
    const std::wstring& label,
    UObject* style_template,
    int32_t index,
    bool interactive) {
    auto& ue = UE5Context::instance();
    UClass* btn_cls = ue.find_class("UI_MenuButton_C");
    UObject* new_btn = create_widget_instance(world_ctx, btn_cls);
    if (!new_btn) return nullptr;

    if (target_vbox) {
        add_child_to_panel(target_vbox, new_btn);
    }

    if (style_template) {
        copy_prop_bytes(new_btn, style_template, btn_cls, "SelectedColorText", 40);
        copy_prop_bytes(new_btn, style_template, btn_cls, "UnSelectedColorText", 40);
        copy_prop_bytes(new_btn, style_template, btn_cls, "Justification", 1);
        copy_prop_bytes(new_btn, style_template, btn_cls, "ButtonNormal", 136);
        copy_prop_bytes(new_btn, style_template, btn_cls, "ButtonHovered", 136);
        copy_prop_bytes(new_btn, style_template, btn_cls, "ButtonSelected", 136);
    }

    UObject* text_field = nullptr;
    read_prop(new_btn, btn_cls, "TextField", text_field);
    convert_and_set_ftext(new_btn, btn_cls, "Text", text_field, label);

    auto call_void = [&](const char* fn_name) {
        if (UFunction* fn = ue.find_function(btn_cls, fn_name)) {
            std::vector<uint8_t> p(fn->ParmsSize, 0);
            ue.invoke_process_event(new_btn, fn, p.empty() ? nullptr : p.data());
        }
    };
    if (interactive) {
        call_void("MakeActive");
        call_void("Unselect");
    } else {
        call_void("Disable");
    }

    if (parent_panel) {
        invoke_setter(new_btn, "SetupParentPanel", {"ParentPanel"}, parent_panel);
    }
    invoke_setter(new_btn, "SetupIndex", {"Index"}, index);
    set_widget_visibility(new_btn, 0);
    return new_btn;
}

int32_t on_checkbox_event_postfix(void* uobject, void* /*ufunction*/, void* /*params*/, void* /*user_data*/) {
    BoolOptionBinding matched;
    bool found = false;
    {
        std::lock_guard<std::mutex> lock(g_bindings_mutex);
        for (const auto& b : g_bool_bindings) {
            if (b.option_widget == uobject || b.checkbox_widget == uobject) {
                matched = b;
                found = true;
                break;
            }
        }
    }
    if (found && matched.checkbox_widget) {
        bool is_checked = false;
        if (invoke_getter(matched.checkbox_widget, "IsChecked", is_checked)) {
            OverlayManager::instance().update_bool_setting(matched.mod_id, matched.key, is_checked);
            Logger::instance().info("MCM", matched.mod_id + "." + matched.key + " = " + (is_checked ? "true" : "false"));
        }
    }
    return 0;
}

int32_t on_slider_event_postfix(void* uobject, void* /*ufunction*/, void* /*params*/, void* /*user_data*/) {
    FloatOptionBinding matched;
    bool found = false;
    {
        std::lock_guard<std::mutex> lock(g_bindings_mutex);
        for (const auto& b : g_float_bindings) {
            if (b.option_widget == uobject || b.slider_widget == uobject) {
                matched = b;
                found = true;
                break;
            }
        }
    }
    if (found && matched.slider_widget) {
        float val = 0.0f;
        if (invoke_getter(matched.slider_widget, "GetValue", val)) {
            wchar_t wbuf[32]{};
            std::swprintf(wbuf, 32, L"%.2f", val);
            convert_and_set_ftext(nullptr, nullptr, "", matched.text_value_widget, wbuf);
            OverlayManager::instance().update_float_setting(matched.mod_id, matched.key, val);
            Logger::instance().info("MCM", matched.mod_id + "." + matched.key + " = " + std::to_string(val));
        }
    }
    return 0;
}

void populate_settings_panel(UObject* main_menu, UObject* scroll_box, const std::string& mod_id);

void update_game_panel_header(UObject* screen, UObject* game_panel, const std::string& mod_name) {
    if (!screen || !screen->ClassPrivate) return;
    auto& ue = UE5Context::instance();
    const std::wstring wname = utf8_to_wide(mod_name);

    const char* tb_props[] = {"TextBlock_1", "TextBlock_2", "TitleText", "HeaderText"};
    for (const char* pn : tb_props) {
        UObject* tb = nullptr;
        if (read_prop(screen, screen->ClassPrivate, pn, tb) && tb) {
            if (convert_and_set_ftext(nullptr, nullptr, "", tb, wname)) {
                return;
            }
        }
    }

    if (game_panel && game_panel->ClassPrivate) {
        if (UFunction* fn_child = ue.find_function(game_panel->ClassPrivate, "GetChildAt")) {
            if (fn_child->ParmsSize >= sizeof(int32_t) + sizeof(void*)) {
                std::vector<uint8_t> p(fn_child->ParmsSize, 0);
                write_param(p, fn_child, {"Index"}, int32_t{0});
                ue.invoke_process_event(game_panel, fn_child, p.data());
                UObject* child0 = nullptr;
                if (read_return(p, fn_child, child0) && child0) {
                    convert_and_set_ftext(nullptr, nullptr, "", child0, wname);
                }
            }
        }
    }
}

std::string find_mod_display_name(const std::string& mod_id) {
    for (const auto& m : OverlayManager::instance().mods()) {
        if (m.id == mod_id) return m.name;
    }
    return mod_id;
}

void refresh_string_edit_ui_game_thread(void* /*user_data*/) {
    std::wstring preview;
    UObject* opt = nullptr;
    UObject* tr = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_edit_mutex);
        if (!g_edit_active.load(std::memory_order_acquire)) {
            return;
        }
        opt = g_edit_option_widget;
        tr = g_edit_text_right;
        if (g_edit_buffer.empty()) {
            preview = L"<\u0432\u0432\u0435\u0434\u0438\u0442\u0435 \u0442\u0435\u043A\u0441\u0442>|"; // "<введите текст>|"
        } else if (g_edit_is_password) {
            preview = std::wstring(g_edit_buffer.size(), L'*') + L"|";
        } else {
            preview = L"[" + g_edit_buffer + L"]|";
        }
    }
    if (opt && tr) {
        convert_and_set_ftext(opt, opt->ClassPrivate, "TextRight", tr, preview);
    }
}

void commit_string_edit_game_thread(void* /*user_data*/) {
    std::string mod_id;
    std::string key;
    std::string new_val;
    bool is_pwd = false;
    UObject* opt = nullptr;
    UObject* tr = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_edit_mutex);
        mod_id = g_edit_mod_id;
        key = g_edit_key;
        new_val = wide_to_utf8(g_edit_buffer);
        is_pwd = g_edit_is_password;
        opt = g_edit_option_widget;
        tr = g_edit_text_right;
    }

    {
        std::lock_guard<std::mutex> lock(g_bindings_mutex);
        for (auto& s : g_string_bindings) {
            if (s.option_widget == opt) {
                s.value = new_val;
                break;
            }
        }
    }

    OverlayManager::instance().update_string_setting(mod_id, key, new_val);
    if (opt && tr) {
        const std::string display = is_pwd ? (new_val.empty() ? "<empty>" : "********") : new_val;
        convert_and_set_ftext(opt, opt->ClassPrivate, "TextRight", tr, utf8_to_wide(display));
    }
    Logger::instance().info("MCM", "Committed string " + mod_id + "." + key);
}

void cancel_string_edit_game_thread(void* /*user_data*/) {
    std::string orig_val;
    bool is_pwd = false;
    UObject* opt = nullptr;
    UObject* tr = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_edit_mutex);
        is_pwd = g_edit_is_password;
        opt = g_edit_option_widget;
        tr = g_edit_text_right;
    }
    {
        std::lock_guard<std::mutex> lock(g_bindings_mutex);
        for (const auto& s : g_string_bindings) {
            if (s.option_widget == opt) {
                orig_val = s.value;
                break;
            }
        }
    }
    if (opt && tr) {
        const std::string display = is_pwd ? (orig_val.empty() ? "<empty>" : "********") : orig_val;
        convert_and_set_ftext(opt, opt->ClassPrivate, "TextRight", tr, utf8_to_wide(display));
    }
}

void open_dropdown_selector(const DropdownOptionBinding& binding) {
    UObject* host_menu = g_active_host_menu.load(std::memory_order_acquire);
    UObject* screen = g_mods_screen.load(std::memory_order_acquire);
    UObject* scroll_box = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_bindings_mutex);
        scroll_box = g_game_settings_panel;
    }
    if (!host_menu || !scroll_box || !scroll_box->ClassPrivate) return;

    auto& ue = UE5Context::instance();
    if (UFunction* fn_clear = ue.find_function(scroll_box->ClassPrivate, "ClearChildren")) {
        std::vector<uint8_t> p(fn_clear->ParmsSize, 0);
        ue.invoke_process_event(scroll_box, fn_clear, p.empty() ? nullptr : p.data());
    }

    std::string label_utf8 = binding.key;
    for (const auto& s : OverlayManager::instance().settings_for_mod(binding.mod_id)) {
        if (s.key == binding.key) {
            label_utf8 = s.label;
            break;
        }
    }

    UObject* tmpl = g_active_template.load(std::memory_order_acquire);
    int32_t idx = 0;
    create_vanilla_menu_button(
        host_menu, screen, scroll_box,
        L"[\u0412\u044B\u0431\u043E\u0440] " + utf8_to_wide(label_utf8),
        tmpl, idx++, false);

    std::vector<DropdownChoiceButton> choices;
    for (int32_t i = 0; i < static_cast<int32_t>(binding.options.size()); ++i) {
        std::wstring opt_w = utf8_to_wide(binding.options[static_cast<size_t>(i)]);
        if (i == binding.selected_index) {
            opt_w = L"> " + opt_w;
        }
        UObject* btn = create_vanilla_menu_button(host_menu, screen, scroll_box, opt_w, tmpl, idx++, true);
        if (btn) {
            choices.push_back(DropdownChoiceButton{btn, binding.mod_id, binding.key, i});
        }
    }

    UObject* cancel_btn = create_vanilla_menu_button(
        host_menu, screen, scroll_box, L"\u041E\u0442\u043C\u0435\u043D\u0430", tmpl, idx++, true);
    if (cancel_btn) {
        choices.push_back(DropdownChoiceButton{cancel_btn, binding.mod_id, binding.key, -1});
    }

    std::lock_guard<std::mutex> lock(g_bindings_mutex);
    g_dropdown_choice_buttons = std::move(choices);
}

int32_t on_horizontal_option_event_postfix(void* uobject, void* ufunction, void* /*params*/, void* /*user_data*/) {
    std::string fn_name = ufunction ? UE5Context::instance().get_object_name(static_cast<const UObject*>(ufunction)) : "";
    const bool is_left = contains_ci(fn_name, "Left") || contains_ci(fn_name, "Prev");
    const bool is_right = contains_ci(fn_name, "Right") || contains_ci(fn_name, "Next");

    DropdownOptionBinding open_dd_copy;
    DropdownOptionBinding cycle_dd_copy;
    bool should_open_dd = false;
    bool should_cycle_dd = false;
    {
        std::lock_guard<std::mutex> lock(g_bindings_mutex);
        for (auto& b : g_dropdown_bindings) {
            if (b.option_widget == uobject || b.left_btn == uobject || b.right_btn == uobject) {
                if (b.left_btn == uobject || b.right_btn == uobject || is_left || is_right) {
                    if (!b.options.empty()) {
                        const int32_t n = static_cast<int32_t>(b.options.size());
                        const int32_t delta = (b.left_btn == uobject || is_left) ? -1 : 1;
                        b.selected_index = ((b.selected_index + delta) % n + n) % n;
                        cycle_dd_copy = b;
                        should_cycle_dd = true;
                    }
                    break;
                }
                open_dd_copy = b;
                should_open_dd = true;
                break;
            }
        }
    }
    if (should_cycle_dd) {
        const std::string& opt = cycle_dd_copy.options[static_cast<size_t>(cycle_dd_copy.selected_index)];
        convert_and_set_ftext(
            cycle_dd_copy.option_widget,
            cycle_dd_copy.option_widget->ClassPrivate,
            "TextRight",
            cycle_dd_copy.text_right_widget,
            utf8_to_wide("< " + opt + " >"));
        OverlayManager::instance().update_dropdown_setting(
            cycle_dd_copy.mod_id, cycle_dd_copy.key, cycle_dd_copy.selected_index);
        Logger::instance().info(
            "MCM",
            cycle_dd_copy.mod_id + "." + cycle_dd_copy.key + " = [" +
            std::to_string(cycle_dd_copy.selected_index) + "] " + opt);
        return 0;
    }
    if (should_open_dd) {
        open_dropdown_selector(open_dd_copy);
        return 0;
    }

    StringOptionBinding str_copy;
    bool found_str = false;
    {
        std::lock_guard<std::mutex> lock(g_bindings_mutex);
        for (const auto& s : g_string_bindings) {
            if (s.option_widget == uobject) {
                str_copy = s;
                found_str = true;
                break;
            }
        }
    }
    if (found_str) {
        {
            std::lock_guard<std::mutex> lock(g_edit_mutex);
            g_edit_mod_id = str_copy.mod_id;
            g_edit_key = str_copy.key;
            g_edit_is_password = str_copy.is_password;
            g_edit_option_widget = str_copy.option_widget;
            g_edit_text_right = str_copy.text_right_widget;
            g_edit_buffer = utf8_to_wide(str_copy.value);
            g_edit_active.store(true, std::memory_order_release);
        }
        refresh_string_edit_ui_game_thread(nullptr);
        Logger::instance().info("MCM", "Started editing string " + str_copy.mod_id + "." + str_copy.key);
    }
    return 0;
}

void ensure_option_hooks_registered(UClass* cb_cls, UClass* slider_cls, UClass* opt_cls) {
    if (g_option_hooks_registered) return;
    g_option_hooks_registered = true;

    auto& ue = UE5Context::instance();
    auto& hooks = HookManager::instance();

    if (cb_cls) {
        for (UField* ch = cb_cls->Children; ch != nullptr; ch = ch->Next) {
            std::string name = ue.get_object_name(ch);
            if (contains_ci(name, "CheckState") || contains_ci(name, "Clicked") || contains_ci(name, "Change")) {
                uint64_t h = 0;
                if (hooks.register_ufunction_hook(name, LH_HOOK_POSTFIX, 0, &on_checkbox_event_postfix, nullptr, &h) == LH_OK) {
                    g_dynamic_hook_handles.push_back(h);
                }
            }
        }
    }
    if (slider_cls) {
        for (UField* ch = slider_cls->Children; ch != nullptr; ch = ch->Next) {
            std::string name = ue.get_object_name(ch);
            if (contains_ci(name, "ValueChanged") || contains_ci(name, "SliderChange")) {
                uint64_t h = 0;
                if (hooks.register_ufunction_hook(name, LH_HOOK_POSTFIX, 0, &on_slider_event_postfix, nullptr, &h) == LH_OK) {
                    g_dynamic_hook_handles.push_back(h);
                }
            }
        }
    }
    if (opt_cls) {
        for (UField* ch = opt_cls->Children; ch != nullptr; ch = ch->Next) {
            std::string name = ue.get_object_name(ch);
            if (contains_ci(name, "ButtonLeft") || contains_ci(name, "ButtonRight") ||
                contains_ci(name, "Clicked") || contains_ci(name, "Change")) {
                uint64_t h = 0;
                if (hooks.register_ufunction_hook(name, LH_HOOK_POSTFIX, 0, &on_horizontal_option_event_postfix, nullptr, &h) == LH_OK) {
                    g_dynamic_hook_handles.push_back(h);
                }
            }
        }
    }
}

void populate_settings_panel(UObject* main_menu, UObject* scroll_box, const std::string& mod_id) {
    if (!main_menu || !scroll_box || !scroll_box->ClassPrivate) return;
    auto& ue = UE5Context::instance();

    if (UFunction* fn_clear = ue.find_function(scroll_box->ClassPrivate, "ClearChildren")) {
        std::vector<uint8_t> p(fn_clear->ParmsSize, 0);
        ue.invoke_process_event(scroll_box, fn_clear, p.empty() ? nullptr : p.data());
    }

    {
        std::lock_guard<std::mutex> lock(g_bindings_mutex);
        g_bool_bindings.clear();
        g_float_bindings.clear();
        g_dropdown_bindings.clear();
        g_string_bindings.clear();
        g_dropdown_choice_buttons.clear();
        g_button_bindings.clear();
        g_category_header_bindings.clear();
        g_selected_mod_id = mod_id;
    }
    g_edit_active.store(false, std::memory_order_release);

    UClass* cb_cls = ue.find_class("UI_HorizontalOptionButton_Checkbox_C");
    UClass* sl_cls = ue.find_class("UI_HorizontalOptionButton_Slider_C");
    UClass* opt_cls = ue.find_class("UI_HorizontalOptionButton_C");
    ensure_option_hooks_registered(cb_cls, sl_cls, opt_cls);

    const auto diagnostics = OverlayManager::instance().diagnostics();
    UObject* active_tmpl = g_active_template.load(std::memory_order_acquire);
    for (const auto& d : diagnostics) {
        if (d.id == mod_id && d.status != "Loaded") {
            create_vanilla_menu_button(
                main_menu,
                g_mods_screen.load(std::memory_order_acquire),
                scroll_box,
                L"[!] \u0421\u0442\u0430\u0442\u0443\u0441: " + utf8_to_wide(d.status),
                active_tmpl,
                0,
                false);
            if (!d.error_message.empty()) {
                create_vanilla_menu_button(
                    main_menu,
                    g_mods_screen.load(std::memory_order_acquire),
                    scroll_box,
                    utf8_to_wide(d.error_message),
                    active_tmpl,
                    1,
                    false);
            }
            return;
        }
    }

    const auto settings = OverlayManager::instance().settings_for_mod(mod_id);
    std::vector<ModButtonSetting> mod_buttons;
    {
        std::lock_guard<std::mutex> lock(g_bindings_mutex);
        for (const auto& b : g_registered_button_settings) {
            if (b.mod_id == mod_id) {
                mod_buttons.push_back(b);
            }
        }
    }
    if (settings.empty() && mod_buttons.empty()) {
        create_vanilla_menu_button(
            main_menu,
            g_mods_screen.load(std::memory_order_acquire),
            scroll_box,
            L"\u0423 \u044D\u0442\u043E\u0433\u043E \u043C\u043E\u0434\u0430 \u043D\u0435\u0442 \u043D\u0430\u0441\u0442\u0440\u0430\u0438\u0432\u0430\u0435\u043C\u044B\u0445 \u043F\u0430\u0440\u0430\u043C\u0435\u0442\u0440\u043E\u0432",
            active_tmpl,
            0,
            false);
        return;
    }

    auto render_setting_item = [&](const ModSettingEntry& s) {
        if (s.kind == ModSettingKind::Bool && cb_cls) {
            UObject* opt = create_widget_instance(main_menu, cb_cls);
            if (!opt) return;
            add_child_to_panel(scroll_box, opt);

            UObject* tl_obj = nullptr;
            read_prop(opt, cb_cls, "TextLeftObject", tl_obj);
            convert_and_set_ftext(opt, cb_cls, "TextLeft", tl_obj, utf8_to_wide(s.label));

            UObject* cb_obj = nullptr;
            if (read_prop(opt, cb_cls, "CheckBox", cb_obj) && cb_obj) {
                uint8_t checked = s.bool_value ? 1 : 0;
                invoke_setter(cb_obj, "SetIsChecked", {"InIsChecked"}, checked);
            }
            set_widget_visibility(opt, 0);

            std::lock_guard<std::mutex> lock(g_bindings_mutex);
            g_bool_bindings.push_back(BoolOptionBinding{opt, cb_obj, s.mod_id, s.key});
        } else if (s.kind == ModSettingKind::Float && sl_cls) {
            UObject* opt = create_widget_instance(main_menu, sl_cls);
            if (!opt) return;
            add_child_to_panel(scroll_box, opt);

            UObject* tl_obj = nullptr;
            read_prop(opt, sl_cls, "TextLeftObject", tl_obj);
            convert_and_set_ftext(opt, sl_cls, "TextLeft", tl_obj, utf8_to_wide(s.label));

            write_prop(opt, sl_cls, "UsePercent", uint8_t{0});
            write_prop(opt, sl_cls, "MinSliderValue", s.min_value);
            write_prop(opt, sl_cls, "MaxSliderValue", s.max_value);
            write_prop(opt, sl_cls, "StepSize", s.step);

            UObject* sl_obj = nullptr;
            if (read_prop(opt, sl_cls, "ValueSlider", sl_obj) && sl_obj) {
                invoke_setter(sl_obj, "SetMinValue", {"InValue"}, s.min_value);
                invoke_setter(sl_obj, "SetMaxValue", {"InValue"}, s.max_value);
                invoke_setter(sl_obj, "SetStepSize", {"InValue"}, s.step);
                invoke_setter(sl_obj, "SetValue", {"InValue"}, s.float_value);
            }

            UObject* txt_val = nullptr;
            if (read_prop(opt, sl_cls, "txt_SliderValue", txt_val) && txt_val) {
                wchar_t wbuf[32]{};
                std::swprintf(wbuf, 32, L"%.2f", s.float_value);
                convert_and_set_ftext(nullptr, nullptr, "", txt_val, wbuf);
            }
            set_widget_visibility(opt, 0);

            std::lock_guard<std::mutex> lock(g_bindings_mutex);
            g_float_bindings.push_back(FloatOptionBinding{opt, sl_obj, txt_val, s.mod_id, s.key});
        } else if (s.kind == ModSettingKind::Dropdown && opt_cls) {
            UObject* opt = create_widget_instance(main_menu, opt_cls);
            if (!opt) return;
            add_child_to_panel(scroll_box, opt);

            UObject* tl_obj = nullptr;
            UObject* tr_obj = nullptr;
            UObject* l_btn = nullptr;
            UObject* r_btn = nullptr;
            if (!read_prop(opt, opt_cls, "UI_AdvancedTextBlock_Left", tl_obj)) {
                read_prop(opt, opt_cls, "TextLeftObject", tl_obj);
            }
            if (!read_prop(opt, opt_cls, "UI_AdvancedTextBlock_Right", tr_obj)) {
                read_prop(opt, opt_cls, "TextRightObject", tr_obj);
            }
            read_prop(opt, opt_cls, "ButtonLeft", l_btn);
            read_prop(opt, opt_cls, "ButtonRight", r_btn);

            convert_and_set_ftext(opt, opt_cls, "TextLeft", tl_obj, utf8_to_wide(s.label));
            std::string cur_opt = (!s.options.empty() && s.selected_index >= 0 && static_cast<size_t>(s.selected_index) < s.options.size())
                ? ("< " + s.options[static_cast<size_t>(s.selected_index)] + " >")
                : "< >";
            convert_and_set_ftext(opt, opt_cls, "TextRight", tr_obj, utf8_to_wide(cur_opt));
            set_widget_visibility(opt, 0);

            std::lock_guard<std::mutex> lock(g_bindings_mutex);
            g_dropdown_bindings.push_back(DropdownOptionBinding{
                opt, l_btn, r_btn, tr_obj, s.mod_id, s.key, s.options, s.selected_index
            });
        } else if (s.kind == ModSettingKind::String && opt_cls) {
            UObject* opt = create_widget_instance(main_menu, opt_cls);
            if (!opt) return;
            add_child_to_panel(scroll_box, opt);

            UObject* tl_obj = nullptr;
            UObject* tr_obj = nullptr;
            if (!read_prop(opt, opt_cls, "UI_AdvancedTextBlock_Left", tl_obj)) {
                read_prop(opt, opt_cls, "TextLeftObject", tl_obj);
            }
            if (!read_prop(opt, opt_cls, "UI_AdvancedTextBlock_Right", tr_obj)) {
                read_prop(opt, opt_cls, "TextRightObject", tr_obj);
            }

            convert_and_set_ftext(opt, opt_cls, "TextLeft", tl_obj, utf8_to_wide(s.label));
            auto truncate_utf8_display = [](const std::string& val, size_t max_chars = 26) -> std::string {
                std::wstring w = utf8_to_wide(val);
                if (w.size() <= max_chars) {
                    return val;
                }
                w.resize(max_chars > 3 ? (max_chars - 3) : max_chars);
                return wide_to_utf8(w) + "...";
            };
            const std::string display = s.is_password
                ? (s.string_value.empty() ? "<empty>" : "********")
                : truncate_utf8_display(s.string_value, 26);
            convert_and_set_ftext(opt, opt_cls, "TextRight", tr_obj, utf8_to_wide(display));
            set_widget_visibility(opt, 0);

            std::lock_guard<std::mutex> lock(g_bindings_mutex);
            g_string_bindings.push_back(StringOptionBinding{
                opt, tr_obj, s.mod_id, s.key, s.string_value, s.is_password
            });
        }
    };

    // Determine if this mod uses categories at all
    bool has_any_category = false;
    for (const auto& s : settings) {
        if (!s.category.empty()) { has_any_category = true; break; }
    }
    if (!has_any_category) {
        for (const auto& b : mod_buttons) {
            if (!b.category.empty()) { has_any_category = true; break; }
        }
    }

    UObject* screen_obj = g_mods_screen.load(std::memory_order_acquire);
    int32_t btn_idx = 0;

    if (!has_any_category) {
        for (const auto& s : settings) {
            render_setting_item(s);
        }
        btn_idx = static_cast<int32_t>(settings.size());
        for (const auto& b : mod_buttons) {
            UObject* btn = create_vanilla_menu_button(
                main_menu,
                screen_obj,
                scroll_box,
                utf8_to_wide(b.label),
                active_tmpl,
                btn_idx++,
                true);
            if (btn) {
                std::lock_guard<std::mutex> lock(g_bindings_mutex);
                g_button_bindings.push_back(ModButtonBinding{btn, b.callback, b.user_data});
            }
        }
    } else {
        // Group settings and buttons by category in order of first appearance.
        std::vector<std::string> category_order;
        auto ensure_cat = [&](const std::string& cat) {
            const std::string key = cat.empty() ? std::string("\x01") : cat;
            if (std::find(category_order.begin(), category_order.end(), key) == category_order.end()) {
                category_order.push_back(key);
            }
        };
        for (const auto& s : settings) ensure_cat(s.category);
        for (const auto& b : mod_buttons) ensure_cat(b.category);

        bool first_named = true;
        for (const auto& cat_key : category_order) {
            const bool is_unnamed = (cat_key == "\x01");
            const std::string cat_label = is_unnamed ? std::string() : cat_key;
            bool expanded = true;

            if (!is_unnamed) {
                const std::string state_key = mod_id + ":" + cat_label;
                {
                    std::lock_guard<std::mutex> lock(g_bindings_mutex);
                    auto it = g_category_expanded.find(state_key);
                    if (it == g_category_expanded.end()) {
                        expanded = first_named;
                        g_category_expanded[state_key] = expanded;
                    } else {
                        expanded = it->second;
                    }
                }
                first_named = false;

                const std::wstring header_w = (expanded ? L"\u25BC  " : L"\u25B6  ") + utf8_to_wide(cat_label);
                UObject* hdr_btn = create_vanilla_menu_button(
                    main_menu,
                    screen_obj,
                    scroll_box,
                    header_w,
                    active_tmpl,
                    btn_idx++,
                    true);
                if (hdr_btn) {
                    std::lock_guard<std::mutex> lock(g_bindings_mutex);
                    g_category_header_bindings.push_back(CategoryHeaderBinding{hdr_btn, mod_id, cat_label});
                }
            }

            if (!expanded) {
                continue;
            }

            for (const auto& s : settings) {
                const bool match = is_unnamed ? s.category.empty() : (s.category == cat_label);
                if (match) {
                    render_setting_item(s);
                }
            }
            for (const auto& b : mod_buttons) {
                const bool match = is_unnamed ? b.category.empty() : (b.category == cat_label);
                if (!match) continue;
                UObject* btn = create_vanilla_menu_button(
                    main_menu,
                    screen_obj,
                    scroll_box,
                    utf8_to_wide(b.label),
                    active_tmpl,
                    btn_idx++,
                    true);
                if (btn) {
                    std::lock_guard<std::mutex> lock(g_bindings_mutex);
                    g_button_bindings.push_back(ModButtonBinding{btn, b.callback, b.user_data});
                }
            }
        }
    }
}

void set_main_menu_foreground_visibility(UObject* main_menu, uint8_t vis) {
    if (!main_menu || !main_menu->ClassPrivate) return;
    UClass* cls = main_menu->ClassPrivate;
    const char* prop_names[] = {"MainBorder", "UI_NewsfeedPanel", "UI_SocialPanel", "InputButtons"};
    for (const char* pn : prop_names) {
        UObject* panel = nullptr;
        if (read_prop(main_menu, cls, pn, panel) && panel) {
            set_widget_visibility(panel, vis);
        }
    }
    if (UObject* btn = g_mods_button.load(std::memory_order_acquire)) {
        set_widget_visibility(btn, vis);
    }
}

void set_pause_menu_foreground_visibility(UObject* pause_menu, uint8_t vis) {
    if (!pause_menu || !pause_menu->ClassPrivate) return;
    UObject* main_view = nullptr;
    if (read_prop(pause_menu, pause_menu->ClassPrivate, "MainView", main_view) && main_view) {
        set_widget_visibility(main_view, vis);
    }
}

void close_mods_screen(bool restore_host_visibility = true) {
    g_close_requested.store(false, std::memory_order_release);
    g_edit_active.store(false, std::memory_order_release);
    UObject* screen = g_mods_screen.exchange(nullptr, std::memory_order_acq_rel);
    g_active_template.store(nullptr, std::memory_order_release);
    g_reset_button.store(nullptr, std::memory_order_release);
    g_back_button.store(nullptr, std::memory_order_release);
    {
        std::lock_guard<std::mutex> lock(g_bindings_mutex);
        g_mod_tab_buttons.clear();
        g_bool_bindings.clear();
        g_float_bindings.clear();
        g_dropdown_bindings.clear();
        g_string_bindings.clear();
        g_dropdown_choice_buttons.clear();
        g_button_bindings.clear();
        g_category_header_bindings.clear();
        g_game_panel = nullptr;
        g_game_settings_panel = nullptr;
    }

    if (screen && screen->ClassPrivate) {
        set_widget_visibility(screen, 1); // Collapsed immediately
        auto& ue = UE5Context::instance();
        if (UFunction* fn_rem = ue.find_function(screen->ClassPrivate, "RemoveFromParent")) {
            std::vector<uint8_t> p(fn_rem->ParmsSize, 0);
            ue.invoke_process_event(screen, fn_rem, p.empty() ? nullptr : p.data());
        } else if (UFunction* fn_rem_vp = ue.find_function(screen->ClassPrivate, "RemoveFromViewport")) {
            std::vector<uint8_t> p(fn_rem_vp->ParmsSize, 0);
            ue.invoke_process_event(screen, fn_rem_vp, p.empty() ? nullptr : p.data());
        }
        Logger::instance().info("UMG", "Closed UI_OptionsVerticalMenu_C Mods screen.");
    }

    UObject* host = g_active_host_menu.exchange(nullptr, std::memory_order_acq_rel);
    const bool was_pause = g_active_host_is_pause.exchange(false, std::memory_order_acq_rel);
    if (restore_host_visibility && host) {
        if (was_pause) {
            set_pause_menu_foreground_visibility(host, 0);
        } else {
            set_main_menu_foreground_visibility(host, 0);
        }
    }
}

void open_mods_screen(UObject* host_menu, bool is_pause_menu) {
    if (g_mods_screen.load(std::memory_order_acquire)) {
        close_mods_screen();
        return;
    }

    if (!host_menu) return;

    auto& ue = UE5Context::instance();
    UClass* opts_cls = ue.find_class("UI_OptionsVerticalMenu_C");
    UObject* screen = opts_cls ? create_widget_instance(host_menu, opts_cls) : nullptr;
    if (!screen) {
        Logger::instance().warn("UMG", "Failed to instantiate UI_OptionsVerticalMenu_C; toggling F10 overlay.");
        OverlayManager::instance().toggle_panel();
        return;
    }

    // AddToViewport(50) FIRST so UI_OptionsVerticalMenu_C::Construct runs
    invoke_setter(screen, "AddToViewport", {"ZOrder"}, int32_t{50});

    UObject* left_main = nullptr;
    UObject* right_panel = nullptr;
    UObject* game_panel = nullptr;
    UObject* switcher = nullptr;
    read_prop(screen, opts_cls, "Main", left_main);
    read_prop(screen, opts_cls, "GameSettingsPanel", right_panel);
    read_prop(screen, opts_cls, "GamePanel", game_panel);
    read_prop(screen, opts_cls, "WidgetSwitcher", switcher);

    if (!left_main || !right_panel) {
        Logger::instance().warn("UMG", "UI_OptionsVerticalMenu_C missing Main or GameSettingsPanel.");
        return;
    }

    if (switcher) {
        invoke_setter(switcher, "SetActiveWidgetIndex", {"Index"}, int32_t{0});
        set_widget_visibility(switcher, 0);
        set_widget_render_opacity(switcher, 1.0f);
    }
    if (game_panel) {
        set_widget_visibility(game_panel, 0);
        set_widget_render_opacity(game_panel, 1.0f);
    }
    set_widget_visibility(right_panel, 0);
    set_widget_render_opacity(right_panel, 1.0f);

    if (UFunction* fn_clear = ue.find_function(left_main->ClassPrivate, "ClearChildren")) {
        std::vector<uint8_t> p(fn_clear->ParmsSize, 0);
        ue.invoke_process_event(left_main, fn_clear, p.empty() ? nullptr : p.data());
    }

    UObject* tmpl = nullptr;
    if (host_menu->ClassPrivate) {
        read_prop(host_menu, host_menu->ClassPrivate, is_pause_menu ? "btn_Settings" : "btn_Credits", tmpl);
    }
    g_active_template.store(tmpl, std::memory_order_release);
    const auto mods = OverlayManager::instance().mods();
    const auto diagnostics = OverlayManager::instance().diagnostics();
    std::string initial_mod_id;
    int32_t idx = 0;

    {
        std::lock_guard<std::mutex> lock(g_bindings_mutex);
        g_mod_tab_buttons.clear();
        g_game_panel = game_panel;
        g_game_settings_panel = right_panel;
    }

    auto has_warning_diag = [&](const std::string& id) {
        for (const auto& d : diagnostics) {
            if (d.id == id && d.status != "Loaded") return true;
        }
        return false;
    };

    std::vector<std::string> listed_ids;
    for (const auto& m : mods) {
        listed_ids.push_back(m.id);
        if (initial_mod_id.empty()) initial_mod_id = m.id;
        std::string label = has_warning_diag(m.id) ? ("[!] " + m.name) : m.name;
        UObject* tab_btn = create_vanilla_menu_button(
            host_menu, screen, left_main, utf8_to_wide(label), tmpl, idx++, true);
        if (tab_btn) {
            std::lock_guard<std::mutex> lock(g_bindings_mutex);
            g_mod_tab_buttons.push_back(ModTabBinding{tab_btn, m.id});
        }
    }

    for (const auto& d : diagnostics) {
        if (std::find(listed_ids.begin(), listed_ids.end(), d.id) != listed_ids.end()) continue;
        if (initial_mod_id.empty()) initial_mod_id = d.id;
        std::string label = (d.status != "Loaded") ? ("[!] " + d.name) : d.name;
        UObject* tab_btn = create_vanilla_menu_button(
            host_menu, screen, left_main, utf8_to_wide(label), tmpl, idx++, true);
        if (tab_btn) {
            std::lock_guard<std::mutex> lock(g_bindings_mutex);
            g_mod_tab_buttons.push_back(ModTabBinding{tab_btn, d.id});
        }
    }

    UObject* reset_btn = create_vanilla_menu_button(
        host_menu, screen, left_main, L"\u041F\u043E \u0443\u043C\u043E\u043B\u0447\u0430\u043D\u0438\u044E", tmpl, idx++, true); // "По умолчанию"
    g_reset_button.store(reset_btn, std::memory_order_release);

    UObject* back_btn = create_vanilla_menu_button(
        host_menu, screen, left_main, L"\u041D\u0430\u0437\u0430\u0434", tmpl, idx++, true);
    g_back_button.store(back_btn, std::memory_order_release);

    g_active_host_menu.store(host_menu, std::memory_order_release);
    g_active_host_is_pause.store(is_pause_menu, std::memory_order_release);
    g_mods_screen.store(screen, std::memory_order_release);
    if (is_pause_menu) {
        set_pause_menu_foreground_visibility(host_menu, 1);
    } else {
        set_main_menu_foreground_visibility(host_menu, 1);
    }

    if (!initial_mod_id.empty()) {
        update_game_panel_header(screen, game_panel, find_mod_display_name(initial_mod_id));
        populate_settings_panel(host_menu, right_panel, initial_mod_id);
        const size_t scount = OverlayManager::instance().settings_for_mod(initial_mod_id).size();
        Logger::instance().info(
            "MCM",
            "Populated " + std::to_string(scount) + " settings for mod '" + initial_mod_id +
            "' (GamePanel=" + (game_panel ? "ok" : "null") +
            ", GameSettingsPanel=" + (right_panel ? "ok" : "null") + ").");
    }

    Logger::instance().info("UMG", "Opened UI_OptionsVerticalMenu_C Mods screen (" + std::to_string(mods.size()) + " mods).");
}

void clear_cross_level_menu_state() {
    g_mods_screen.store(nullptr, std::memory_order_release);
    g_active_host_menu.store(nullptr, std::memory_order_release);
    g_active_host_is_pause.store(false, std::memory_order_release);
    g_active_template.store(nullptr, std::memory_order_release);
    g_reset_button.store(nullptr, std::memory_order_release);
    g_back_button.store(nullptr, std::memory_order_release);
    g_close_requested.store(false, std::memory_order_release);
    g_edit_active.store(false, std::memory_order_release);
    {
        std::lock_guard<std::mutex> lock(g_edit_mutex);
        g_edit_buffer.clear();
        g_edit_option_widget = nullptr;
        g_edit_text_right = nullptr;
    }
    {
        std::lock_guard<std::mutex> lock(g_bindings_mutex);
        g_mod_tab_buttons.clear();
        g_bool_bindings.clear();
        g_float_bindings.clear();
        g_dropdown_bindings.clear();
        g_string_bindings.clear();
        g_dropdown_choice_buttons.clear();
        g_button_bindings.clear();
        g_category_header_bindings.clear();
        g_game_panel = nullptr;
        g_game_settings_panel = nullptr;
    }
}

void inject_mods_button(UObject* main_menu_obj) {
    if (!main_menu_obj || !main_menu_obj->ClassPrivate) return;
    if (g_injected_menu.load(std::memory_order_relaxed) == main_menu_obj) return;

    // Clear stale Pause Menu & MCM pointers from any previous level/session
    g_pause_menu.store(nullptr, std::memory_order_release);
    g_pause_mods_button.store(nullptr, std::memory_order_release);
    clear_cross_level_menu_state();

    auto& ue = UE5Context::instance();
    UClass* menu_cls = main_menu_obj->ClassPrivate;

    UObject* social_panel = nullptr;
    UObject* social_slot = nullptr;
    UObject* canvas_panel = nullptr;
    read_prop(main_menu_obj, menu_cls, "UI_SocialPanel", social_panel);
    if (social_panel && social_panel->ClassPrivate) {
        read_prop(social_panel, social_panel->ClassPrivate, "Slot", social_slot);
    }
    if (social_slot && social_slot->ClassPrivate) {
        read_prop(social_slot, social_slot->ClassPrivate, "Parent", canvas_panel);
    }

    UObject* social_box = nullptr;
    UObject* box_slot = nullptr;
    UObject* box_parent = nullptr;
    if (social_panel && social_panel->ClassPrivate) {
        read_prop(social_panel, social_panel->ClassPrivate, "SocialMediaButtonsBox", social_box);
        if (social_box && social_box->ClassPrivate) {
            read_prop(social_box, social_box->ClassPrivate, "Slot", box_slot);
            if (box_slot && box_slot->ClassPrivate) {
                read_prop(box_slot, box_slot->ClassPrivate, "Parent", box_parent);
            }
        }
    }

    UObject* credits_btn = nullptr;
    read_prop(main_menu_obj, menu_cls, "btn_Credits", credits_btn);
    g_credits_template.store(credits_btn, std::memory_order_release);

    UClass* btn_cls = ue.find_class("UI_MenuButton_C");
    UObject* new_btn = create_widget_instance(main_menu_obj, btn_cls);
    if (!new_btn) {
        Logger::instance().warn("UMG", "Failed to instantiate UI_MenuButton_C for Mods button.");
        return;
    }

    bool anchored_to_canvas = false;
    UObject* target_canvas = nullptr;
    UeAnchors final_anchors{{0.0f, 1.0f}, {0.0f, 1.0f}};
    UeVector2D final_align{0.0f, 1.0f};
    UeVector2D final_pos{325.0f, -144.0f};
    UeVector2D final_size{840.0f, 48.0f};

    // Match width of the vanilla main menu column if available.
    UObject* main_vbox = nullptr;
    UObject* main_slot = nullptr;
    if (read_prop(main_menu_obj, menu_cls, "Main", main_vbox) && main_vbox && main_vbox->ClassPrivate &&
        read_prop(main_vbox, main_vbox->ClassPrivate, "Slot", main_slot) && main_slot) {
        UeVector2D main_sz{};
        if (invoke_getter(main_slot, "GetSize", main_sz) && main_sz.X > 400.0f) {
            final_size.X = main_sz.X;
        }
    }

    if (box_parent && box_parent->ClassPrivate && box_slot &&
        ue.find_function(box_parent->ClassPrivate, "AddChildToCanvas") != nullptr) {
        UeAnchors box_anchors{};
        UeVector2D box_align{};
        UeVector2D box_pos{};
        if (invoke_getter(box_slot, "GetAnchors", box_anchors) &&
            box_anchors.Minimum.X == box_anchors.Maximum.X &&
            box_anchors.Minimum.Y == box_anchors.Maximum.Y) {
            invoke_getter(box_slot, "GetAlignment", box_align);
            invoke_getter(box_slot, "GetPosition", box_pos);
            target_canvas = box_parent;
            final_anchors = box_anchors;
            final_align = box_align;
            final_pos = UeVector2D{box_pos.X, box_pos.Y - 88.0f};
        }
    }

    if (!target_canvas && canvas_panel && canvas_panel->ClassPrivate &&
        ue.find_function(canvas_panel->ClassPrivate, "AddChildToCanvas") != nullptr) {
        target_canvas = canvas_panel;
    }

    if (target_canvas) {
        UObject* new_slot = nullptr;
        if (UFunction* fn_add_canvas = ue.find_function(target_canvas->ClassPrivate, "AddChildToCanvas")) {
            if (fn_add_canvas->ParmsSize > 0) {
                std::vector<uint8_t> p(fn_add_canvas->ParmsSize, 0);
                write_param(p, fn_add_canvas, {"Content"}, new_btn);
                ue.invoke_process_event(target_canvas, fn_add_canvas, p.data());
                read_return(p, fn_add_canvas, new_slot);
            }
        }

        if (new_slot) {
            invoke_setter(new_slot, "SetAnchors", {"InAnchors"}, final_anchors);
            invoke_setter(new_slot, "SetAlignment", {"InAlignment"}, final_align);
            invoke_setter(new_slot, "SetPosition", {"InPosition"}, final_pos);
            uint8_t auto_sz = 0;
            invoke_setter(new_slot, "SetAutoSize", {"InbAutoSize"}, auto_sz);
            invoke_setter(new_slot, "SetSize", {"InSize"}, final_size);
            anchored_to_canvas = true;

            std::string box_parent_cls = (box_parent && box_parent->ClassPrivate)
                ? ue.get_object_name(box_parent->ClassPrivate)
                : "<null>";
            char msg[320]{};
            std::snprintf(
                msg,
                sizeof(msg),
                "Anchored btn_Mods (social_box=%p, box_slot=%p, box_parent_cls=%s, anchors=(%.2f,%.2f)-(%.2f,%.2f), align=(%.2f,%.2f), pos=(%.1f,%.1f), size=(%.1f,%.1f)).",
                static_cast<void*>(social_box),
                static_cast<void*>(box_slot),
                box_parent_cls.c_str(),
                final_anchors.Minimum.X, final_anchors.Minimum.Y, final_anchors.Maximum.X, final_anchors.Maximum.Y,
                final_align.X, final_align.Y,
                final_pos.X, final_pos.Y,
                final_size.X, final_size.Y);
            Logger::instance().info("UMG", msg);
        }
    }

    if (!anchored_to_canvas) {
        // Fallback to Main VerticalBox if CanvasPanel / UI_SocialPanel->Slot->Parent not found
        Logger::instance().warn("UMG", "Canvas anchor fallback to Main VerticalBox.");
        UObject* main_vbox = nullptr;
        if (read_prop(main_menu_obj, menu_cls, "Main", main_vbox) && main_vbox) {
            add_child_to_panel(main_vbox, new_btn);
        }
    }

    if (credits_btn) {
        copy_prop_bytes(new_btn, credits_btn, btn_cls, "SelectedColorText", 40);
        copy_prop_bytes(new_btn, credits_btn, btn_cls, "UnSelectedColorText", 40);
        copy_prop_bytes(new_btn, credits_btn, btn_cls, "Justification", 1);
        copy_prop_bytes(new_btn, credits_btn, btn_cls, "ButtonNormal", 136);
        copy_prop_bytes(new_btn, credits_btn, btn_cls, "ButtonHovered", 136);
        copy_prop_bytes(new_btn, credits_btn, btn_cls, "ButtonSelected", 136);
    }

    UObject* text_field = nullptr;
    read_prop(new_btn, btn_cls, "TextField", text_field);
    convert_and_set_ftext(new_btn, btn_cls, "Text", text_field, L"\u041C\u043E\u0434\u044B");

    auto call_void = [&](const char* fn_name) {
        if (UFunction* fn = ue.find_function(btn_cls, fn_name)) {
            std::vector<uint8_t> p(fn->ParmsSize, 0);
            ue.invoke_process_event(new_btn, fn, p.empty() ? nullptr : p.data());
        }
    };
    call_void("MakeActive");
    call_void("Unselect");
    invoke_setter(new_btn, "SetupParentPanel", {"ParentPanel"}, main_menu_obj);
    invoke_setter(new_btn, "SetupIndex", {"Index"}, int32_t{99});
    set_widget_visibility(new_btn, 0);

    g_mods_button.store(new_btn, std::memory_order_release);
    g_injected_menu.store(main_menu_obj, std::memory_order_release);
    Logger::instance().info("UMG", "Injected anchored 'Mods' button above UI_SocialPanel.");
}

void inject_pause_mods_button(UObject* pause_menu_obj) {
    if (!pause_menu_obj || !pause_menu_obj->ClassPrivate) return;
    if (g_pause_menu.load(std::memory_order_relaxed) == pause_menu_obj) return;

    // Clear stale Main Menu & MCM pointers (UI_MainMenu_C & btn_Credits are GC'd when loading a save)
    g_injected_menu.store(nullptr, std::memory_order_release);
    g_mods_button.store(nullptr, std::memory_order_release);
    g_credits_template.store(nullptr, std::memory_order_release);
    clear_cross_level_menu_state();

    UClass* cls = pause_menu_obj->ClassPrivate;
    UObject* main_vbox = nullptr;
    UObject* settings_btn = nullptr;
    read_prop(pause_menu_obj, cls, "Main", main_vbox);
    read_prop(pause_menu_obj, cls, "btn_Settings", settings_btn);
    if (!main_vbox) return;

    int32_t idx = 0;
    invoke_getter(main_vbox, "GetChildrenCount", idx);
    idx = (std::max)(0, idx);
    UObject* new_btn = create_vanilla_menu_button(
        pause_menu_obj,
        pause_menu_obj,
        main_vbox,
        L"\u041C\u043E\u0434\u044B", // "Моды"
        settings_btn,
        idx,
        true);

    if (new_btn) {
        g_pause_mods_button.store(new_btn, std::memory_order_release);
        g_pause_menu.store(pause_menu_obj, std::memory_order_release);
        Logger::instance().info("UMG", "Injected 'Mods' button into Pause Menu (UI_GameMenu_C).");
    }
}

int32_t on_construct_postfix(void* uobject, void* /*ufunction*/, void* /*params*/, void* /*user_data*/) {
    auto* obj = static_cast<UObject*>(uobject);
    if (obj && obj->ClassPrivate) {
        const std::string cls_name = UE5Context::instance().get_object_name(obj->ClassPrivate);
        if (cls_name == "UI_MainMenu_C") {
            HookManager::instance().set_game_thread_id(GetCurrentThreadId());
            inject_mods_button(obj);
        } else if (cls_name == "UI_GameMenu_C") {
            HookManager::instance().set_game_thread_id(GetCurrentThreadId());
            inject_pause_mods_button(obj);
        }
    }
    return 0;
}

int32_t on_destruct_postfix(void* uobject, void* /*ufunction*/, void* /*params*/, void* /*user_data*/) {
    auto* obj = static_cast<UObject*>(uobject);
    if (!obj) return 0;

    if (obj == g_pause_menu.load(std::memory_order_acquire) ||
        obj == g_injected_menu.load(std::memory_order_acquire) ||
        obj == g_active_host_menu.load(std::memory_order_acquire)) {
        if (g_mods_screen.load(std::memory_order_acquire)) {
            Logger::instance().info("UMG", "Host menu destructed while Mods screen open; closing MCM.");
            close_mods_screen(false);
        }
        if (obj == g_pause_menu.load(std::memory_order_acquire)) {
            g_pause_menu.store(nullptr, std::memory_order_release);
            g_pause_mods_button.store(nullptr, std::memory_order_release);
        }
        if (obj == g_injected_menu.load(std::memory_order_acquire)) {
            g_injected_menu.store(nullptr, std::memory_order_release);
            g_mods_button.store(nullptr, std::memory_order_release);
        }
    }
    return 0;
}

int32_t on_button_clicked_postfix(void* uobject, void* /*ufunction*/, void* /*params*/, void* /*user_data*/) {
    if (!uobject) return 0;

    if (uobject == g_mods_button.load(std::memory_order_acquire)) {
        Logger::instance().info("UMG", "Anchored 'Mods' button clicked.");
        open_mods_screen(g_injected_menu.load(std::memory_order_acquire), false);
        return 0;
    }
    if (uobject == g_pause_mods_button.load(std::memory_order_acquire)) {
        Logger::instance().info("UMG", "Pause Menu 'Mods' button clicked.");
        open_mods_screen(g_pause_menu.load(std::memory_order_acquire), true);
        return 0;
    }
    if (uobject == g_reset_button.load(std::memory_order_acquire)) {
        std::string cur_mod;
        UObject* scroll_box = nullptr;
        {
            std::lock_guard<std::mutex> lock(g_bindings_mutex);
            cur_mod = g_selected_mod_id;
            scroll_box = g_game_settings_panel;
        }
        if (!cur_mod.empty()) {
            OverlayManager::instance().reset_mod_settings_to_defaults(cur_mod);
            if (scroll_box) {
                UObject* host = g_active_host_menu.load(std::memory_order_acquire);
                populate_settings_panel(host ? host : g_injected_menu.load(std::memory_order_acquire), scroll_box, cur_mod);
            }
            Logger::instance().info("MCM", "Reset settings to defaults for mod '" + cur_mod + "'.");
        }
        return 0;
    }
    if (uobject == g_back_button.load(std::memory_order_acquire)) {
        Logger::instance().info("UMG", "Mod Menu 'Back' button clicked.");
        close_mods_screen();
        return 0;
    }

    std::string clicked_mod_id;
    UObject* scroll_box = nullptr;
    UObject* game_panel = nullptr;
    DropdownChoiceButton dd_choice;
    bool is_dd_choice = false;
    LhModButtonCallback button_cb = nullptr;
    void* button_ud = nullptr;
    bool is_mod_button = false;
    bool is_cat_header = false;
    CategoryHeaderBinding cat_hdr_copy;
    {
        std::lock_guard<std::mutex> lock(g_bindings_mutex);
        for (const auto& ch : g_category_header_bindings) {
            if (ch.button == uobject) {
                cat_hdr_copy = ch;
                is_cat_header = true;
                scroll_box = g_game_settings_panel;
                break;
            }
        }
        if (!is_cat_header) {
            for (const auto& bb : g_button_bindings) {
                if (bb.button == uobject) {
                    button_cb = bb.callback;
                    button_ud = bb.user_data;
                    is_mod_button = true;
                    break;
                }
            }
        }
        if (!is_cat_header && !is_mod_button) {
            for (const auto& dc : g_dropdown_choice_buttons) {
                if (dc.button == uobject) {
                    dd_choice = dc;
                    is_dd_choice = true;
                    scroll_box = g_game_settings_panel;
                    break;
                }
            }
        }
        if (!is_cat_header && !is_mod_button && !is_dd_choice) {
            for (const auto& tab : g_mod_tab_buttons) {
                if (tab.button == uobject) {
                    clicked_mod_id = tab.mod_id;
                    scroll_box = g_game_settings_panel;
                    game_panel = g_game_panel;
                    break;
                }
            }
        }
    }
    if (is_cat_header && scroll_box) {
        const std::string state_key = cat_hdr_copy.mod_id + ":" + cat_hdr_copy.category;
        {
            std::lock_guard<std::mutex> lock(g_bindings_mutex);
            g_category_expanded[state_key] = !g_category_expanded[state_key];
        }
        if (UObject* host = g_active_host_menu.load(std::memory_order_acquire)) {
            populate_settings_panel(host, scroll_box, cat_hdr_copy.mod_id);
        }
        return 0;
    }
    if (is_mod_button) {
        if (button_cb) {
            button_cb(button_ud);
        }
        return 0;
    }
    if (is_dd_choice && scroll_box) {
        if (dd_choice.option_index >= 0) {
            OverlayManager::instance().update_dropdown_setting(dd_choice.mod_id, dd_choice.key, dd_choice.option_index);
        }
        if (UObject* host = g_active_host_menu.load(std::memory_order_acquire)) {
            populate_settings_panel(host, scroll_box, dd_choice.mod_id);
        }
        return 0;
    }
    if (!clicked_mod_id.empty() && scroll_box) {
        if (UObject* screen = g_mods_screen.load(std::memory_order_acquire)) {
            update_game_panel_header(screen, game_panel, find_mod_display_name(clicked_mod_id));
        }
        if (UObject* host = g_active_host_menu.load(std::memory_order_acquire)) {
            populate_settings_panel(host, scroll_box, clicked_mod_id);
        }
    }
    return 0;
}

int32_t on_button_hovered_postfix(void* uobject, void* /*ufunction*/, void* /*params*/, void* /*user_data*/) {
    if (uobject && (uobject == g_mods_button.load(std::memory_order_acquire) ||
                    uobject == g_pause_mods_button.load(std::memory_order_acquire))) {
        auto* btn = static_cast<UObject*>(uobject);
        if (btn->ClassPrivate) {
            if (UFunction* fn_sel = UE5Context::instance().find_function(btn->ClassPrivate, "Select")) {
                std::vector<uint8_t> p(fn_sel->ParmsSize, 0);
                UE5Context::instance().invoke_process_event(btn, fn_sel, p.empty() ? nullptr : p.data());
            }
        }
    }
    return 0;
}

int32_t on_button_unhovered_postfix(void* uobject, void* /*ufunction*/, void* /*params*/, void* /*user_data*/) {
    if (uobject && (uobject == g_mods_button.load(std::memory_order_acquire) ||
                    uobject == g_pause_mods_button.load(std::memory_order_acquire))) {
        auto* btn = static_cast<UObject*>(uobject);
        if (btn->ClassPrivate) {
            if (UFunction* fn_unsel = UE5Context::instance().find_function(btn->ClassPrivate, "Unselect")) {
                std::vector<uint8_t> p(fn_unsel->ParmsSize, 0);
                UE5Context::instance().invoke_process_event(btn, fn_unsel, p.empty() ? nullptr : p.data());
            }
        }
    }
    return 0;
}

} // namespace

UmgMenuManager& UmgMenuManager::instance() {
    static UmgMenuManager inst;
    return inst;
}

UmgMenuManager::~UmgMenuManager() {
    shutdown();
}

LhStatus UmgMenuManager::register_button_setting(
    std::string_view mod_id,
    std::string_view key,
    std::string_view label,
    std::string_view category,
    std::string_view tooltip,
    LhModButtonCallback callback,
    void* user_data) {
    if (mod_id.empty() || key.empty() || label.empty() || !callback) {
        return LH_ERR_INVALID_ARG;
    }
    std::lock_guard<std::mutex> lock(g_bindings_mutex);
    for (auto& b : g_registered_button_settings) {
        if (b.mod_id == mod_id && b.key == key) {
            b.label = std::string(label);
            b.category = std::string(category);
            b.tooltip = std::string(tooltip);
            b.callback = callback;
            b.user_data = user_data;
            return LH_OK;
        }
    }
    g_registered_button_settings.push_back(ModButtonSetting{
        std::string(mod_id),
        std::string(key),
        std::string(label),
        std::string(category),
        std::string(tooltip),
        callback,
        user_data
    });
    return LH_OK;
}

bool UmgMenuManager::initialize() {
    auto& hooks = HookManager::instance();
    const LhStatus s1 = hooks.register_ufunction_hook(
        "Construct",
        LH_HOOK_POSTFIX,
        0,
        &on_construct_postfix,
        nullptr,
        &construct_hook_handle_);

    hooks.register_ufunction_hook(
        "Destruct",
        LH_HOOK_POSTFIX,
        0,
        &on_destruct_postfix,
        nullptr,
        &destruct_hook_handle_);

    const LhStatus s2 = hooks.register_ufunction_hook(
        "BndEvt__UI_MenuButton_Button_K2Node_ComponentBoundEvent_2_OnButtonClickedEvent__DelegateSignature",
        LH_HOOK_POSTFIX,
        0,
        &on_button_clicked_postfix,
        nullptr,
        &click_hook_handle_);

    hooks.register_ufunction_hook(
        "BndEvt__UI_MenuButton_Button_K2Node_ComponentBoundEvent_0_OnButtonHoverEvent__DelegateSignature",
        LH_HOOK_POSTFIX,
        0,
        &on_button_hovered_postfix,
        nullptr,
        &hover_hook_handle_);

    hooks.register_ufunction_hook(
        "BndEvt__UI_MenuButton_Button_K2Node_ComponentBoundEvent_1_OnButtonHoverEvent__DelegateSignature",
        LH_HOOK_POSTFIX,
        0,
        &on_button_unhovered_postfix,
        nullptr,
        &unhover_hook_handle_);

    if (s1 == LH_OK && s2 == LH_OK) {
        Logger::instance().info("UMG", "Registered UI_MainMenu_C & UI_MenuButton_C hooks.");
        return true;
    }
    return false;
}

void UmgMenuManager::shutdown() {
    auto& hooks = HookManager::instance();
    if (construct_hook_handle_) {
        hooks.unregister_ufunction_hook(construct_hook_handle_);
        construct_hook_handle_ = 0;
    }
    if (destruct_hook_handle_) {
        hooks.unregister_ufunction_hook(destruct_hook_handle_);
        destruct_hook_handle_ = 0;
    }
    if (click_hook_handle_) {
        hooks.unregister_ufunction_hook(click_hook_handle_);
        click_hook_handle_ = 0;
    }
    if (hover_hook_handle_) {
        hooks.unregister_ufunction_hook(hover_hook_handle_);
        hover_hook_handle_ = 0;
    }
    if (unhover_hook_handle_) {
        hooks.unregister_ufunction_hook(unhover_hook_handle_);
        unhover_hook_handle_ = 0;
    }
    for (uint64_t h : g_dynamic_hook_handles) {
        hooks.unregister_ufunction_hook(h);
    }
    g_dynamic_hook_handles.clear();
    g_option_hooks_registered = false;

    g_mods_button.store(nullptr, std::memory_order_release);
    g_injected_menu.store(nullptr, std::memory_order_release);
    g_pause_menu.store(nullptr, std::memory_order_release);
    g_pause_mods_button.store(nullptr, std::memory_order_release);
    g_active_host_menu.store(nullptr, std::memory_order_release);
    g_credits_template.store(nullptr, std::memory_order_release);
    g_active_template.store(nullptr, std::memory_order_release);
    g_mods_screen.store(nullptr, std::memory_order_release);
    g_reset_button.store(nullptr, std::memory_order_release);
    g_back_button.store(nullptr, std::memory_order_release);
}

void UmgMenuManager::request_close() {
    g_close_requested.store(true, std::memory_order_release);
}

bool UmgMenuManager::is_menu_open() const {
    return g_mods_screen.load(std::memory_order_acquire) != nullptr;
}

void UmgMenuManager::process_pending_actions() {
    if (g_close_requested.exchange(false, std::memory_order_acq_rel)) {
        if (g_mods_screen.load(std::memory_order_acquire)) {
            close_mods_screen();
        }
    }
}

bool UmgMenuManager::is_editing_string() const {
    return g_edit_active.load(std::memory_order_acquire);
}

void UmgMenuManager::handle_edit_char(wchar_t ch) {
    if (!g_edit_active.load(std::memory_order_acquire) || ch < 0x20) {
        return;
    }
    {
        std::lock_guard<std::mutex> lock(g_edit_mutex);
        g_edit_buffer.push_back(ch);
    }
    HookManager::instance().enqueue_game_thread_task(&refresh_string_edit_ui_game_thread, nullptr);
}

void UmgMenuManager::handle_edit_key(uint32_t vk, bool ctrl_held) {
    if (!g_edit_active.load(std::memory_order_acquire)) {
        return;
    }
    if (vk == VK_RETURN) {
        g_edit_active.store(false, std::memory_order_release);
        HookManager::instance().enqueue_game_thread_task(&commit_string_edit_game_thread, nullptr);
        return;
    }
    if (vk == VK_ESCAPE) {
        g_edit_active.store(false, std::memory_order_release);
        HookManager::instance().enqueue_game_thread_task(&cancel_string_edit_game_thread, nullptr);
        return;
    }
    if (vk == VK_BACK) {
        {
            std::lock_guard<std::mutex> lock(g_edit_mutex);
            if (ctrl_held) {
                g_edit_buffer.clear();
            } else if (!g_edit_buffer.empty()) {
                g_edit_buffer.pop_back();
            }
        }
        HookManager::instance().enqueue_game_thread_task(&refresh_string_edit_ui_game_thread, nullptr);
        return;
    }
    if (vk == 'V' && ctrl_held) {
        if (OpenClipboard(nullptr)) {
            if (HANDLE hData = GetClipboardData(CF_UNICODETEXT)) {
                if (const auto* clip_str = static_cast<const wchar_t*>(GlobalLock(hData))) {
                    std::lock_guard<std::mutex> lock(g_edit_mutex);
                    for (const wchar_t* p = clip_str; *p != L'\0'; ++p) {
                        if (*p != L'\r' && *p != L'\n' && *p >= 0x20) {
                            g_edit_buffer.push_back(*p);
                        }
                    }
                    GlobalUnlock(hData);
                }
            }
            CloseClipboard();
        }
        HookManager::instance().enqueue_game_thread_task(&refresh_string_edit_ui_game_thread, nullptr);
    }
}

} // namespace longhouse
