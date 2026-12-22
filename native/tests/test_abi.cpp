#include "test_harness.hpp"
#include "longhouse/abi.h"
#include "longhouse/ue5_types.hpp"

#include <cstddef>
#include <cstring>
#include <string>

namespace longhouse {
const LhHostApi* get_host_api();
}

// Compile-time ABI invariants
static_assert(LH_ABI_VERSION == 0x00000100u, "Unexpected ABI version");
static_assert(offsetof(LhHostApi, struct_size) == 0, "struct_size must be at offset 0");
static_assert(offsetof(LhHostApi, abi_version) == 4, "abi_version must be at offset 4");
static_assert(offsetof(LhHostApi, log) == 8, "log must be at offset 8 on Win64");
static_assert(sizeof(LhHostApi) == 528, "LhHostApi must be 528 bytes on Win64");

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
    LH_ASSERT_TRUE(api->get_function_info != nullptr);
    LH_ASSERT_TRUE(api->find_live_instances != nullptr);
    LH_ASSERT_TRUE(api->get_array_element_info != nullptr);
    LH_ASSERT_TRUE(api->read_array_element_raw != nullptr);
    LH_ASSERT_TRUE(api->write_object_string_property != nullptr);
    LH_ASSERT_TRUE(api->find_datatable_row != nullptr);
    LH_ASSERT_TRUE(api->set_text_input_capture != nullptr);
    LH_ASSERT_TRUE(api->fname_find_or_add != nullptr);
    LH_ASSERT_TRUE(api->export_class_metadata_ex != nullptr);
    LH_ASSERT_TRUE(api->show_overlay_toast != nullptr);
    LH_ASSERT_TRUE(api->set_overlay_banner != nullptr);
    LH_ASSERT_TRUE(api->register_mod_button_setting != nullptr);
    LH_ASSERT_TRUE(api->upsert_overlay_toast != nullptr);
    LH_ASSERT_TRUE(api->dismiss_overlay_toast != nullptr);
    LH_ASSERT_TRUE(api->show_overlay_modal != nullptr);
    LH_ASSERT_TRUE(api->close_overlay_modal != nullptr);
    LH_ASSERT_TRUE(api->set_mod_setting_category != nullptr);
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

    int32_t ps = 0, np = 0, ro = 0;
    uint32_t ff = 0;
    LH_ASSERT_EQ(api->get_function_info(bad_unmapped, &ps, &np, &ff, &ro), static_cast<int32_t>(LH_ERR_INVALID_ARG));
    void* objs[4]{};
    LH_ASSERT_EQ(api->find_live_instances(bad_unmapped, 0, objs, 4), static_cast<int32_t>(LH_ERR_INVALID_ARG));
    int32_t es = 0;
    void* inner_s = nullptr;
    LH_ASSERT_EQ(api->get_array_element_info(bad_unmapped, "Items", &es, &inner_s), static_cast<int32_t>(LH_ERR_INVALID_ARG));
    LH_ASSERT_EQ(api->read_array_element_raw(bad_unmapped, "Items", 0, buf, sizeof(buf)), static_cast<int32_t>(LH_ERR_INVALID_ARG));
    LH_ASSERT_EQ(api->write_object_string_property(bad_unmapped, "Title", "Hi"), static_cast<int32_t>(LH_ERR_INVALID_ARG));
    void* row_ptr = nullptr;
    LH_ASSERT_EQ(api->find_datatable_row(bad_unmapped, 1, &row_ptr, nullptr), static_cast<int32_t>(LH_ERR_INVALID_ARG));
    LH_ASSERT_EQ(api->export_class_metadata_ex(bad_unmapped, 1, buf, sizeof(buf)), static_cast<int32_t>(LH_ERR_INVALID_ARG));
}

LH_TEST(host_api_text_input_capture_lifecycle) {
    const LhHostApi* api = longhouse::get_host_api();
    LH_ASSERT_TRUE(api != nullptr);

    // Enabling with null callback must fail
    LH_ASSERT_EQ(api->set_text_input_capture(1, nullptr, nullptr), static_cast<int32_t>(LH_ERR_INVALID_ARG));

    struct CaptureState {
        int32_t last_kind = -1;
        uint32_t last_code = 0;
    } state{};

    auto cb = [](int32_t kind, uint32_t code, const char*, void* ud) {
        auto* st = static_cast<CaptureState*>(ud);
        st->last_kind = kind;
        st->last_code = code;
    };

    LH_ASSERT_EQ(api->set_text_input_capture(1, cb, &state), static_cast<int32_t>(LH_OK));
    LH_ASSERT_EQ(api->set_text_input_capture(0, nullptr, nullptr), static_cast<int32_t>(LH_OK));
}

namespace {

struct MockNamePoolBuilder {
    longhouse::FNamePool pool{};
    alignas(16) uint8_t block0[4096]{};
    uint32_t cursor = 2; // reserve 0 for None

    MockNamePoolBuilder() {
        pool.CurrentBlock = 0;
        pool.Blocks[0] = block0;
        add("None");
    }

    longhouse::FName add(const char* s) {
        const uint16_t len = static_cast<uint16_t>(std::strlen(s));
        const uint32_t offset = cursor;
        auto* entry = reinterpret_cast<longhouse::FNameEntry*>(block0 + offset);
        entry->Header.bIsWide = 0;
        entry->Header.LowercaseProbeHash = 0;
        entry->Header.Len = len;
        std::memcpy(entry->AnsiName, s, len);
        const uint32_t entry_bytes = (sizeof(longhouse::FNameEntryHeader) + len + 1u) & ~1u;
        cursor += entry_bytes;
        pool.CurrentByteCursor = cursor;
        return longhouse::FName{offset >> 1, 0};
    }
};

} // namespace

LH_TEST(host_api_wave12_reflection_bool_array_datatable_metadata) {
    const LhHostApi* api = longhouse::get_host_api();
    auto& ue = longhouse::UE5Context::instance();

    // Save previous context pointers
    auto* prev_gobj = ue.gobjects();
    auto* prev_gnames = ue.gnames();
    auto prev_pe = ue.process_event_address();

    MockNamePoolBuilder names;
    auto fn_BoolProp = names.add("BoolProperty");
    auto fn_ArrayProp = names.add("ArrayProperty");
    auto fn_StructProp = names.add("StructProperty");
    auto fn_FloatProp = names.add("FloatProperty");
    auto fn_BaseCls = names.add("BaseActor");
    auto fn_SubCls = names.add("SubActor");
    auto fn_ItemStruct = names.add("FItemEntry");
    auto fn_FlagA = names.add("bFlagA");
    auto fn_FlagB = names.add("bFlagB");
    auto fn_Items = names.add("Items");
    auto fn_BaseHp = names.add("BaseHealth");
    auto fn_DoWork = names.add("DoWork");
    auto fn_ParamAmt = names.add("Amount");
    auto fn_Persistent = names.add("PersistentLevel");
    auto fn_RowAlpha = names.add("RowAlpha");

    void* dummy_vtable[4]{};

    longhouse::UClass base_cls{};
    base_cls.VTable = dummy_vtable;
    base_cls.ClassPrivate = &base_cls;
    base_cls.NamePrivate = fn_BaseCls;
    base_cls.InternalIndex = 0;

    longhouse::UClass sub_cls{};
    sub_cls.VTable = dummy_vtable;
    sub_cls.ClassPrivate = &base_cls;
    sub_cls.NamePrivate = fn_SubCls;
    sub_cls.SuperStruct = &base_cls;
    sub_cls.InternalIndex = 1;

    longhouse::UStruct item_struct{};
    item_struct.VTable = dummy_vtable;
    item_struct.ClassPrivate = &base_cls;
    item_struct.NamePrivate = fn_ItemStruct;
    item_struct.InternalIndex = 2;

    longhouse::FFieldClass fc_bool{fn_BoolProp, 0, 0, 0, 0, nullptr, nullptr};
    longhouse::FFieldClass fc_array{fn_ArrayProp, 0, 0, 0, 0, nullptr, nullptr};
    longhouse::FFieldClass fc_struct{fn_StructProp, 0, 0, 0, 0, nullptr, nullptr};
    longhouse::FFieldClass fc_float{fn_FloatProp, 0, 0, 0, 0, nullptr, nullptr};

    // Mock object with 1-byte bitfield at 0x28 and TArray<uint64_t> at 0x30
    struct MockActor : public longhouse::UObject {
        uint8_t FlagsByte = 0;
        uint8_t Pad[7]{};
        uint8_t* ItemsData = nullptr;
        int32_t ItemsNum = 0;
        int32_t ItemsMax = 0;
    };

    longhouse::FBoolProperty prop_flag_a{};
    prop_flag_a.ClassPrivate = &fc_bool;
    prop_flag_a.NamePrivate = fn_FlagA;
    prop_flag_a.ElementSize = 1;
    prop_flag_a.Offset_Internal = static_cast<int32_t>(offsetof(MockActor, FlagsByte));
    prop_flag_a.FieldSize = 1;
    prop_flag_a.ByteOffset = 0;
    prop_flag_a.ByteMask = 0x02; // bit 1
    prop_flag_a.FieldMask = 0x02;

    longhouse::FBoolProperty prop_flag_b{};
    prop_flag_b.ClassPrivate = &fc_bool;
    prop_flag_b.NamePrivate = fn_FlagB;
    prop_flag_b.ElementSize = 1;
    prop_flag_b.Offset_Internal = static_cast<int32_t>(offsetof(MockActor, FlagsByte));
    prop_flag_b.FieldSize = 1;
    prop_flag_b.ByteOffset = 0;
    prop_flag_b.ByteMask = 0x08; // bit 3
    prop_flag_b.FieldMask = 0x08;

    longhouse::FStructProperty inner_item{};
    inner_item.ClassPrivate = &fc_struct;
    inner_item.ElementSize = 12;
    inner_item.Struct = &item_struct;

    longhouse::FArrayProperty prop_items{};
    prop_items.ClassPrivate = &fc_array;
    prop_items.NamePrivate = fn_Items;
    prop_items.ElementSize = 16;
    prop_items.Offset_Internal = static_cast<int32_t>(offsetof(MockActor, ItemsData));
    prop_items.Inner = &inner_item;

    prop_flag_a.Next = &prop_flag_b;
    prop_flag_b.Next = &prop_items;
    sub_cls.ChildProperties = &prop_flag_a;

    longhouse::FProperty prop_base_hp{};
    prop_base_hp.ClassPrivate = &fc_float;
    prop_base_hp.NamePrivate = fn_BaseHp;
    prop_base_hp.ElementSize = 4;
    prop_base_hp.Offset_Internal = 0x40;
    base_cls.ChildProperties = &prop_base_hp;

    longhouse::FProperty fn_param{};
    fn_param.ClassPrivate = &fc_float;
    fn_param.NamePrivate = fn_ParamAmt;
    fn_param.ElementSize = 4;
    fn_param.Offset_Internal = 0;

    longhouse::UFunction fn_do_work{};
    fn_do_work.VTable = dummy_vtable;
    fn_do_work.ClassPrivate = &base_cls;
    fn_do_work.NamePrivate = fn_DoWork;
    fn_do_work.InternalIndex = 3;
    fn_do_work.FunctionFlags = 0x04020401u;
    fn_do_work.NumParms = 1;
    fn_do_work.ParmsSize = 16;
    fn_do_work.ReturnValueOffset = 8;
    fn_do_work.ChildProperties = &fn_param;
    sub_cls.Children = &fn_do_work;

    longhouse::UObject level_obj{};
    level_obj.VTable = dummy_vtable;
    level_obj.ClassPrivate = &base_cls;
    level_obj.NamePrivate = fn_Persistent;
    level_obj.InternalIndex = 4;

    MockActor live_actor{};
    live_actor.VTable = dummy_vtable;
    live_actor.ClassPrivate = &sub_cls;
    live_actor.OuterPrivate = &level_obj;
    live_actor.InternalIndex = 5;
    live_actor.FlagsByte = 0x05; // bits 0 and 2 already set

    MockActor cdo_actor{};
    cdo_actor.VTable = dummy_vtable;
    cdo_actor.ClassPrivate = &sub_cls;
    cdo_actor.OuterPrivate = &level_obj;
    cdo_actor.ObjectFlags = 0x10; // RF_ClassDefaultObject
    cdo_actor.InternalIndex = 6;

    // Mock DataTable at index 7
    struct MockDataTable {
        longhouse::UObject Base;
        void* RowStruct;
        uint8_t* Data;
        int32_t Num;
        int32_t Max;
        uint32_t InlineFlags[4];
        uint32_t* SecondaryFlags;
        int32_t NumBits;
        int32_t MaxBits;
    };
    struct MockRowElem {
        longhouse::FName Key;
        uint8_t* Value;
        int32_t HashNextId;
        int32_t HashIndex;
    };
    uint64_t row_payload = 0x1122334455667788ULL;
    MockRowElem dt_elems[2]{};
    dt_elems[1].Key = fn_RowAlpha;
    dt_elems[1].Value = reinterpret_cast<uint8_t*>(&row_payload);

    MockDataTable mock_dt{};
    mock_dt.Base.VTable = dummy_vtable;
    mock_dt.Base.ClassPrivate = &base_cls;
    mock_dt.Base.InternalIndex = 7;
    mock_dt.RowStruct = &item_struct;
    mock_dt.Data = reinterpret_cast<uint8_t*>(dt_elems);
    mock_dt.Num = 2;
    mock_dt.Max = 2;
    mock_dt.InlineFlags[0] = 0b10u; // slot 1 allocated, slot 0 free
    mock_dt.SecondaryFlags = nullptr;
    mock_dt.NumBits = 2;
    mock_dt.MaxBits = 2;

    longhouse::FUObjectItem items[8]{};
    items[0].Object = &base_cls;
    items[1].Object = &sub_cls;
    items[2].Object = &item_struct;
    items[3].Object = &fn_do_work;
    items[4].Object = &level_obj;
    items[5].Object = &live_actor;
    items[6].Object = &cdo_actor;
    items[7].Object = &mock_dt.Base;

    longhouse::FUObjectItem* chunk_ptrs[1] = {items};
    longhouse::FUObjectArray gobjects{};
    gobjects.ObjObjects.Objects = chunk_ptrs;
    gobjects.ObjObjects.NumElements = 8;
    gobjects.ObjObjects.MaxElements = 8;
    gobjects.ObjObjects.NumChunks = 1;
    gobjects.ObjObjects.MaxChunks = 1;

    ue.set_gobjects(&gobjects);
    ue.set_gnames(&names.pool);

    // 1. BoolProperty bitmask read/write must NOT clobber neighbor bits (0x05)
    uint8_t val = 1;
    LH_ASSERT_EQ(api->write_object_property(&live_actor, "bFlagA", &val, 1), static_cast<int32_t>(LH_OK));
    LH_ASSERT_EQ(live_actor.FlagsByte, static_cast<uint8_t>(0x07)); // bit 1 set, bits 0 & 2 intact
    uint8_t read_a = 0, read_b = 1;
    LH_ASSERT_EQ(api->read_object_property(&live_actor, "bFlagA", &read_a, 1), static_cast<int32_t>(LH_OK));
    LH_ASSERT_EQ(api->read_object_property(&live_actor, "bFlagB", &read_b, 1), static_cast<int32_t>(LH_OK));
    LH_ASSERT_EQ(read_a, static_cast<uint8_t>(1));
    LH_ASSERT_EQ(read_b, static_cast<uint8_t>(0));
    val = 0;
    LH_ASSERT_EQ(api->write_object_property(&live_actor, "bFlagA", &val, 1), static_cast<int32_t>(LH_OK));
    LH_ASSERT_EQ(live_actor.FlagsByte, static_cast<uint8_t>(0x05));

    // 2. get_function_info
    int32_t ps = 0, np = 0, ro = 0;
    uint32_t ff = 0;
    LH_ASSERT_EQ(api->get_function_info(&fn_do_work, &ps, &np, &ff, &ro), static_cast<int32_t>(LH_OK));
    LH_ASSERT_EQ(ps, 16);
    LH_ASSERT_EQ(np, 1);
    LH_ASSERT_EQ(ff, 0x04020401u);
    LH_ASSERT_EQ(ro, 8);

    // 3. find_live_instances (matches sub_cls via IsA(base_cls), skips CDO, respects PersistentLevel)
    void* found_objs[4]{};
    int32_t n_found = api->find_live_instances(&sub_cls, 1, found_objs, 4);
    LH_ASSERT_EQ(n_found, 1);
    LH_ASSERT_TRUE(found_objs[0] == &live_actor);

    // 4. get_array_element_info + read_array_element_raw
    struct MockItem12 { uint32_t a, b, c; };
    MockItem12 backing[2] = {{10, 20, 30}, {40, 50, 60}};
    live_actor.ItemsData = reinterpret_cast<uint8_t*>(backing);
    live_actor.ItemsNum = 2;
    live_actor.ItemsMax = 2;

    int32_t elem_sz = 0;
    void* inner_ustruct = nullptr;
    LH_ASSERT_EQ(api->get_array_element_info(&live_actor, "Items", &elem_sz, &inner_ustruct), static_cast<int32_t>(LH_OK));
    LH_ASSERT_EQ(elem_sz, 12);
    LH_ASSERT_TRUE(inner_ustruct == &item_struct);

    MockItem12 out_item{};
    LH_ASSERT_EQ(api->read_array_element_raw(&live_actor, "Items", 1, &out_item, sizeof(out_item)), static_cast<int32_t>(LH_OK));
    LH_ASSERT_EQ(out_item.a, 40u);
    LH_ASSERT_EQ(out_item.b, 50u);
    LH_ASSERT_EQ(out_item.c, 60u);

    // 5. find_datatable_row
    void* out_row = nullptr;
    void* out_row_struct = nullptr;
    LH_ASSERT_EQ(api->find_datatable_row(&mock_dt.Base, fn_RowAlpha.to_raw(), &out_row, &out_row_struct), static_cast<int32_t>(LH_OK));
    LH_ASSERT_TRUE(out_row == &row_payload);
    LH_ASSERT_TRUE(out_row_struct == &item_struct);

    // 6. export_class_metadata_ex + snprintf full-length semantics
    int32_t full_len = api->export_class_metadata_ex(&sub_cls, 1, nullptr, 0);
    LH_ASSERT_TRUE(full_len > 50);
    char small_buf[16]{};
    int32_t trunc_ret = api->export_class_metadata_ex(&sub_cls, 1, small_buf, sizeof(small_buf));
    LH_ASSERT_EQ(trunc_ret, full_len);
    LH_ASSERT_EQ(static_cast<int32_t>(std::strlen(small_buf)), 15);

    std::string full_json(static_cast<size_t>(full_len) + 1, '\0');
    int32_t got_len = api->export_class_metadata_ex(&sub_cls, 1, full_json.data(), static_cast<int32_t>(full_json.size()));
    LH_ASSERT_EQ(got_len, full_len);
    LH_ASSERT_TRUE(full_json.find("\"BaseHealth\"") != std::string::npos);
    LH_ASSERT_TRUE(full_json.find("\"BoolProperty\"") != std::string::npos);
    LH_ASSERT_TRUE(full_json.find("\"parmsSize\":16") != std::string::npos);
    LH_ASSERT_TRUE(full_json.find("\"Amount\"") != std::string::npos);

    // Restore context
    ue.set_gobjects(prev_gobj);
    ue.set_gnames(prev_gnames);
    ue.set_process_event_address(prev_pe);
}
