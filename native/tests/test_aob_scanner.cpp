#include "test_harness.hpp"
#include "longhouse/aob_scanner.hpp"

#include <array>
#include <filesystem>

using namespace longhouse;

LH_TEST(parse_valid_ida_pattern_with_wildcards) {
    auto parsed = parse_ida_pattern("48 8B 05 ? ?? 00 FF");
    LH_ASSERT_TRUE(parsed.has_value());
    LH_ASSERT_EQ(parsed->size(), static_cast<size_t>(7));

    LH_ASSERT_EQ((*parsed)[0].value, static_cast<uint8_t>(0x48));
    LH_ASSERT_TRUE(!(*parsed)[0].is_wildcard);

    LH_ASSERT_EQ((*parsed)[1].value, static_cast<uint8_t>(0x8B));
    LH_ASSERT_TRUE(!(*parsed)[1].is_wildcard);

    LH_ASSERT_EQ((*parsed)[2].value, static_cast<uint8_t>(0x05));
    LH_ASSERT_TRUE(!(*parsed)[2].is_wildcard);

    LH_ASSERT_TRUE((*parsed)[3].is_wildcard);
    LH_ASSERT_TRUE((*parsed)[4].is_wildcard);

    LH_ASSERT_EQ((*parsed)[5].value, static_cast<uint8_t>(0x00));
    LH_ASSERT_TRUE(!(*parsed)[5].is_wildcard);

    LH_ASSERT_EQ((*parsed)[6].value, static_cast<uint8_t>(0xFF));
    LH_ASSERT_TRUE(!(*parsed)[6].is_wildcard);
}

LH_TEST(parse_invalid_ida_patterns_return_nullopt) {
    LH_ASSERT_TRUE(!parse_ida_pattern("").has_value());
    LH_ASSERT_TRUE(!parse_ida_pattern("   ").has_value());
    LH_ASSERT_TRUE(!parse_ida_pattern("48 8Z 05").has_value());
    LH_ASSERT_TRUE(!parse_ida_pattern("4 8B").has_value());
    LH_ASSERT_TRUE(!parse_ida_pattern("488B").has_value());
}

LH_TEST(scan_memory_finds_pattern_with_wildcards) {
    const std::array<uint8_t, 16> buffer = {
        0x90, 0x90, 0x48, 0x8B, 0x05, 0x12, 0x34, 0x56,
        0x78, 0x48, 0x85, 0xC0, 0x74, 0x05, 0xC3, 0x90
    };

    uintptr_t hit = scan_memory(buffer.data(), buffer.size(), "48 8B 05 ? ? ? ? 48 85 C0");
    LH_ASSERT_EQ(hit, reinterpret_cast<uintptr_t>(buffer.data() + 2));

    uintptr_t miss = scan_memory(buffer.data(), buffer.size(), "48 8B 05 ? ? ? ? 48 85 C9");
    LH_ASSERT_EQ(miss, static_cast<uintptr_t>(0));
}

LH_TEST(resolve_rip_relative_computes_target) {
    // Simulated instruction at buffer[0]: 48 8B 05 09 00 00 00 (7 bytes)
    // Target = addr + 7 + 9 = addr + 16
    const std::array<uint8_t, 7> instr = {0x48, 0x8B, 0x05, 0x09, 0x00, 0x00, 0x00};
    const uintptr_t base = reinterpret_cast<uintptr_t>(instr.data());
    LH_ASSERT_EQ(resolve_rip_relative(base, 7, 3), base + 16);
}

LH_TEST(address_library_register_save_and_load) {
    auto& lib = AddressLibrary::instance();
    lib.clear();
    lib.register_address("GObjects", 0x140001234ULL);
    lib.register_address("GNames", 0x140005678ULL);

    LH_ASSERT_TRUE(lib.has_address("GObjects"));
    LH_ASSERT_EQ(lib.get_address("GObjects"), static_cast<uintptr_t>(0x140001234ULL));

    const auto tmp = std::filesystem::temp_directory_path() / "longhouse_test_addresses.json";
    LH_ASSERT_TRUE(lib.save_cache(tmp));

    lib.clear();
    LH_ASSERT_EQ(lib.get_address("GObjects"), static_cast<uintptr_t>(0));

    LH_ASSERT_TRUE(lib.load_cache(tmp));
    LH_ASSERT_EQ(lib.get_address("GObjects"), static_cast<uintptr_t>(0x140001234ULL));
    LH_ASSERT_EQ(lib.get_address("GNames"), static_cast<uintptr_t>(0x140005678ULL));

    std::error_code ec;
    std::filesystem::remove(tmp, ec);
    lib.clear();
}
