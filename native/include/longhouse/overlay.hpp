#pragma once

#include "longhouse/abi.h"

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

class OverlayManager {
public:
    static OverlayManager& instance();

    /// Hooks IDXGISwapChain::Present and ResizeBuffers via a temporary D3D11 device.
    bool initialize();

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
    bool panel_open_ = false;
    bool initialized_ = false;
};

} // namespace longhouse
