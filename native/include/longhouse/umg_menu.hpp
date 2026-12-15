#pragma once

#include <cstdint>

namespace longhouse {

class UmgMenuManager {
public:
    static UmgMenuManager& instance();

    bool initialize();
    void shutdown();

    /// Requests closing the vanilla Mod Menu from the render/input thread (executed on Game Thread).
    void request_close();
    bool is_menu_open() const;
    void process_pending_actions();

    bool is_editing_string() const;
    void handle_edit_char(wchar_t ch);
    void handle_edit_key(uint32_t vk, bool ctrl_held);

private:
    UmgMenuManager() = default;
    ~UmgMenuManager();

    UmgMenuManager(const UmgMenuManager&) = delete;
    UmgMenuManager& operator=(const UmgMenuManager&) = delete;

    uint64_t construct_hook_handle_ = 0;
    uint64_t click_hook_handle_ = 0;
    uint64_t hover_hook_handle_ = 0;
    uint64_t unhover_hook_handle_ = 0;
};

} // namespace longhouse
