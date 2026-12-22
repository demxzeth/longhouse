#pragma once

#include "longhouse/abi.h"

#include <chrono>
#include <cstdint>
#include <filesystem>
#include <mutex>
#include <string>
#include <string_view>
#include <vector>

namespace longhouse {

struct OverlayModEntry {
    std::string id;
    std::string name;
    std::string version;
    std::string author;
};

enum class ModSettingKind {
    Bool,
    Float,
    String,
    Dropdown
};

struct ModSettingEntry {
    ModSettingKind kind = ModSettingKind::Bool;
    std::string mod_id;
    std::string key;
    std::string label;
    std::string category;
    bool bool_value = false;
    bool default_bool = false;
    float float_value = 0.0f;
    float default_float = 0.0f;
    float min_value = 0.0f;
    float max_value = 1.0f;
    float step = 0.1f;
    std::string string_value;
    std::string default_string;
    bool is_password = false;
    std::vector<std::string> options;
    int32_t selected_index = 0;
    int32_t default_index = 0;
    LhModBoolChangedCallback on_bool_changed = nullptr;
    LhModFloatChangedCallback on_float_changed = nullptr;
    LhModStringChangedCallback on_string_changed = nullptr;
    LhModDropdownChangedCallback on_dropdown_changed = nullptr;
    void* user_data = nullptr;
};

struct ModDiagnosticEntry {
    std::string id;
    std::string name;
    std::string version;
    std::string status;
    std::string error_message;
};

struct OverlayToastEntry {
    std::string key;
    std::string text;
    int32_t severity = 0; // 0=Info, 1=Warn, 2=Error
    std::chrono::steady_clock::time_point expires_at{};
};

struct OverlayModalState {
    bool open = false;
    std::string id;
    std::string title;
    std::vector<std::string> pages;
    size_t current_page = 0;
    std::string primary_btn;
    std::string close_btn;
    LhModalClosedCallback on_closed = nullptr;
    void* user_data = nullptr;
};

class OverlayManager {
public:
    static OverlayManager& instance();

    /// Hooks IDXGISwapChain::Present and ResizeBuffers via a temporary D3D11 device.
    bool initialize();

    /// Registers an optional callback invoked outside DllMain when the game window is destroyed.
    void set_shutdown_callback(void (*callback)());

    /// Restores WndProc and releases DX11 overlay resources.
    void shutdown();

    void register_mod(
        std::string_view id,
        std::string_view name,
        std::string_view version,
        std::string_view author);

    void set_status(std::string_view status_text);
    void set_umg_dump_path(const std::filesystem::path& path);
    void maybe_run_umg_dump_on_game_thread(void* uobject, void* ufunction);

    void toggle_panel();
    bool is_panel_open() const;

    std::vector<OverlayModEntry> mods() const;
    std::string status() const;

    void register_bool_setting(
        std::string_view mod_id,
        std::string_view key,
        std::string_view label,
        bool default_value,
        LhModBoolChangedCallback on_changed,
        void* user_data);

    void register_float_setting(
        std::string_view mod_id,
        std::string_view key,
        std::string_view label,
        float default_value,
        float min_value,
        float max_value,
        float step,
        LhModFloatChangedCallback on_changed,
        void* user_data);

    void register_string_setting(
        std::string_view mod_id,
        std::string_view key,
        std::string_view label,
        std::string_view default_value,
        bool is_password,
        LhModStringChangedCallback on_changed,
        void* user_data);

    void register_dropdown_setting(
        std::string_view mod_id,
        std::string_view key,
        std::string_view label,
        std::string_view options_pipe_delimited,
        int32_t default_index,
        LhModDropdownChangedCallback on_changed,
        void* user_data);

    std::vector<ModSettingEntry> settings_for_mod(std::string_view mod_id) const;
    LhStatus set_setting_category(std::string_view mod_id, std::string_view key, std::string_view category);
    void update_bool_setting(std::string_view mod_id, std::string_view key, bool new_value);
    void update_float_setting(std::string_view mod_id, std::string_view key, float new_value);
    void update_string_setting(std::string_view mod_id, std::string_view key, std::string_view new_value);
    void update_dropdown_setting(std::string_view mod_id, std::string_view key, int32_t new_index);
    void reset_mod_settings_to_defaults(std::string_view mod_id);

    void register_diagnostic(
        std::string_view id,
        std::string_view name,
        std::string_view version,
        std::string_view status,
        std::string_view error_message);
    std::vector<ModDiagnosticEntry> diagnostics() const;

    void show_toast(std::string_view utf8_text, int32_t severity, float duration_seconds = 8.0f);
    void upsert_toast(std::string_view key, std::string_view utf8_text, int32_t severity, float duration_seconds = 8.0f);
    void dismiss_toast(std::string_view key);
    void set_banner(std::string_view utf8_text, bool visible);
    std::vector<OverlayToastEntry> active_toasts();
    std::string banner_text(bool* out_visible = nullptr) const;

    LhStatus show_modal(
        std::string_view id,
        std::string_view title,
        std::string_view pages_delimited,
        std::string_view primary_btn,
        std::string_view close_btn,
        LhModalClosedCallback on_closed,
        void* user_data);
    void close_modal(int32_t completed_tour = 0);
    bool is_modal_open() const;
    OverlayModalState modal_snapshot() const;
    void modal_next_page();
    void modal_prev_page();

private:
    OverlayManager() = default;
    ~OverlayManager();

    OverlayManager(const OverlayManager&) = delete;
    OverlayManager& operator=(const OverlayManager&) = delete;

    mutable std::mutex data_mutex_;
    std::vector<OverlayModEntry> mods_;
    std::vector<ModSettingEntry> settings_;
    std::vector<ModDiagnosticEntry> diagnostics_;
    std::string status_text_ = "Longhouse Native Ready | Press F10";
    std::vector<OverlayToastEntry> toasts_;
    std::string banner_text_;
    bool banner_visible_ = false;
    OverlayModalState modal_;
    bool panel_open_ = false;
    bool initialized_ = false;
};

} // namespace longhouse
