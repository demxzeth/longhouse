#include "test_harness.hpp"
#include "longhouse/abi.h"
#include "longhouse/ue5_types.hpp"

#include <cstddef>

namespace longhouse {
const LhHostApi* get_host_api();
}

// Compile-time ABI invariants
static_assert(LH_ABI_VERSION == 0x00000100u, "Unexpected ABI version");
static_assert(offsetof(LhHostApi, struct_size) == 0, "struct_size must be at offset 0");
static_assert(offsetof(LhHostApi, abi_version) == 4, "abi_version must be at offset 4");
static_assert(offsetof(LhHostApi, log) == 8, "log must be at offset 8 on Win64");
static_assert(sizeof(LhHostApi) == 392, "LhHostApi must be 392 bytes on Win64");

LH_TEST(host_api_table_is_fully_populated) {
    const LhHostApi* api = longhouse::get_host_api();
    LH_ASSERT_TRUE(api != nullptr);
    LH_ASSERT_EQ(api->struct_size, static_cast<uint32_t>(sizeof(LhHostApi)));
    LH_ASSERT_EQ(api->abi_version, LH_ABI_VERSION);

    LH_ASSERT_TRUE(api->log != nullptr);
    LH_ASSERT_TRUE(api->get_game_base_address != nullptr);
    LH_ASSERT_TRUE(api->find_pattern != nullptr);
    LH_ASSERT_TRUE(api->register_address != nullptr);
    LH_ASSERT_TRUE(api->get_address != nullptr);
    LH_ASSERT_TRUE(api->get_gobjects != nullptr);
    LH_ASSERT_TRUE(api->get_gnames != nullptr);
    LH_ASSERT_TRUE(api->get_object_count != nullptr);
    LH_ASSERT_TRUE(api->get_object_by_index != nullptr);
    LH_ASSERT_TRUE(api->get_object_name != nullptr);
    LH_ASSERT_TRUE(api->get_object_full_name != nullptr);
    LH_ASSERT_TRUE(api->get_object_class != nullptr);
    LH_ASSERT_TRUE(api->get_class_super != nullptr);
    LH_ASSERT_TRUE(api->find_object != nullptr);
    LH_ASSERT_TRUE(api->find_class != nullptr);
    LH_ASSERT_TRUE(api->find_function != nullptr);
    LH_ASSERT_TRUE(api->fname_to_string != nullptr);
    LH_ASSERT_TRUE(api->string_to_fname != nullptr);
    LH_ASSERT_TRUE(api->process_event != nullptr);
    LH_ASSERT_TRUE(api->register_ufunction_hook != nullptr);
    LH_ASSERT_TRUE(api->unregister_ufunction_hook != nullptr);
    LH_ASSERT_TRUE(api->create_native_hook != nullptr);
    LH_ASSERT_TRUE(api->enable_native_hook != nullptr);
    LH_ASSERT_TRUE(api->disable_native_hook != nullptr);
    LH_ASSERT_TRUE(api->remove_native_hook != nullptr);
    LH_ASSERT_TRUE(api->register_overlay_mod != nullptr);
    LH_ASSERT_TRUE(api->set_overlay_status != nullptr);
    LH_ASSERT_TRUE(api->register_mod_bool_setting != nullptr);
    LH_ASSERT_TRUE(api->register_mod_float_setting != nullptr);
    LH_ASSERT_TRUE(api->get_property_offset != nullptr);
    LH_ASSERT_TRUE(api->read_object_property != nullptr);
    LH_ASSERT_TRUE(api->write_object_property != nullptr);
    LH_ASSERT_TRUE(api->string_to_ftext != nullptr);
    LH_ASSERT_TRUE(api->set_widget_text != nullptr);
    LH_ASSERT_TRUE(api->enqueue_game_thread_task != nullptr);
    LH_ASSERT_TRUE(api->register_mod_string_setting != nullptr);
    LH_ASSERT_TRUE(api->register_mod_dropdown_setting != nullptr);
    LH_ASSERT_TRUE(api->ftext_to_string != nullptr);
    LH_ASSERT_TRUE(api->get_widget_text != nullptr);
    LH_ASSERT_TRUE(api->read_object_string_property != nullptr);
    LH_ASSERT_TRUE(api->create_widget != nullptr);
    LH_ASSERT_TRUE(api->add_child_to_panel != nullptr);
    LH_ASSERT_TRUE(api->get_array_property_count != nullptr);
    LH_ASSERT_TRUE(api->get_array_property_element != nullptr);
    LH_ASSERT_TRUE(api->register_mod_diagnostic != nullptr);
    LH_ASSERT_TRUE(api->export_class_metadata != nullptr);
    LH_ASSERT_TRUE(api->register_tick_callback != nullptr);
    LH_ASSERT_TRUE(api->register_key_callback != nullptr);
}

LH_TEST(host_api_safely_rejects_invalid_and_dangling_uobject_pointers) {
    const LhHostApi* api = longhouse::get_host_api();
    LH_ASSERT_TRUE(api != nullptr);

    char buf[128]{};
    void* bad_unaligned = reinterpret_cast<void*>(0xDEAD);
    void* bad_low = reinterpret_cast<void*>(0x1234);
    void* bad_unmapped = reinterpret_cast<void*>(0x10000000);

    LH_ASSERT_EQ(api->get_object_name(nullptr, buf, sizeof(buf)), static_cast<int32_t>(LH_ERR_INVALID_ARG));
    LH_ASSERT_EQ(api->get_object_name(bad_unaligned, buf, sizeof(buf)), static_cast<int32_t>(LH_ERR_INVALID_ARG));
    LH_ASSERT_EQ(api->get_object_name(bad_low, buf, sizeof(buf)), static_cast<int32_t>(LH_ERR_INVALID_ARG));
    LH_ASSERT_EQ(api->get_object_name(bad_unmapped, buf, sizeof(buf)), static_cast<int32_t>(LH_ERR_INVALID_ARG));

    LH_ASSERT_EQ(api->get_object_full_name(nullptr, buf, sizeof(buf)), static_cast<int32_t>(LH_ERR_INVALID_ARG));
    LH_ASSERT_EQ(api->get_object_full_name(bad_unaligned, buf, sizeof(buf)), static_cast<int32_t>(LH_ERR_INVALID_ARG));
    LH_ASSERT_EQ(api->get_object_full_name(bad_low, buf, sizeof(buf)), static_cast<int32_t>(LH_ERR_INVALID_ARG));
    LH_ASSERT_EQ(api->get_object_full_name(bad_unmapped, buf, sizeof(buf)), static_cast<int32_t>(LH_ERR_INVALID_ARG));

    LH_ASSERT_TRUE(api->get_object_class(bad_unmapped) == nullptr);
    LH_ASSERT_TRUE(api->get_class_super(bad_unmapped) == nullptr);
    LH_ASSERT_TRUE(api->find_function(bad_unmapped, "Tick") == nullptr);
    LH_ASSERT_EQ(api->get_array_property_count(bad_unmapped, "Items"), static_cast<int32_t>(LH_ERR_INVALID_ARG));
    LH_ASSERT_TRUE(api->get_array_property_element(bad_unmapped, "Items", 0, 8) == nullptr);
}
