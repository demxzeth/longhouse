#include "test_harness.hpp"
#include "longhouse/aob_scanner.hpp"
#include "longhouse/ue5_types.hpp"

#include <Windows.h>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <string>
#include <vector>

using namespace longhouse;

namespace {

struct PeSection {
    std::string name;
    uint32_t va = 0;
    uint32_t vsize = 0;
    uint32_t raw_ptr = 0;
    uint32_t raw_size = 0;
};

std::string section_for_rva(const std::vector<PeSection>& secs, uint32_t rva) {
    for (const auto& s : secs) {
        if (rva >= s.va && rva < s.va + s.vsize) {
            return s.name;
        }
    }
    return {};
}

} // namespace

LH_TEST(offline_pe_aob_verification_medieval_dynasty) {
    const std::filesystem::path game_exe =
        R"(Y:\Medieval Dynasty\Medieval_Dynasty\Binaries\Win64\Medieval_Dynasty-Win64-Shipping.exe)";

    std::error_code ec;
    if (!std::filesystem::exists(game_exe, ec)) {
        std::cout << "  [SKIP] Game executable not found at " << game_exe.string() << "\n";
        return;
    }

    std::ifstream ifs(game_exe, std::ios::binary | std::ios::ate);
    LH_ASSERT_TRUE(ifs.is_open());
    const auto file_size = static_cast<size_t>(ifs.tellg());
    ifs.seekg(0);

    std::vector<uint8_t> buf(file_size);
    ifs.read(reinterpret_cast<char*>(buf.data()), static_cast<std::streamsize>(file_size));
    LH_ASSERT_TRUE(ifs.good());

    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(buf.data());
    LH_ASSERT_EQ(dos->e_magic, static_cast<WORD>(IMAGE_DOS_SIGNATURE));
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(buf.data() + dos->e_lfanew);
    LH_ASSERT_EQ(nt->Signature, static_cast<DWORD>(IMAGE_NT_SIGNATURE));

    const auto* sec_hdr = IMAGE_FIRST_SECTION(nt);
    std::vector<PeSection> secs;
    const PeSection* text_sec = nullptr;
    for (WORD i = 0; i < nt->FileHeader.NumberOfSections; ++i) {
        char nm[9]{};
        std::memcpy(nm, sec_hdr[i].Name, 8);
        secs.push_back(PeSection{
            nm,
            sec_hdr[i].VirtualAddress,
            sec_hdr[i].Misc.VirtualSize,
            sec_hdr[i].PointerToRawData,
            sec_hdr[i].SizeOfRawData
        });
    }
    for (const auto& s : secs) {
        if (s.name == ".text") {
            text_sec = &s;
            break;
        }
    }
    LH_ASSERT_TRUE(text_sec != nullptr);

    const uint8_t* text_ptr = buf.data() + text_sec->raw_ptr;
    const size_t text_len = text_sec->raw_size;
    auto to_rva = [&](uintptr_t hit) -> uint32_t {
        return text_sec->va + static_cast<uint32_t>(hit - reinterpret_cast<uintptr_t>(text_ptr));
    };

    // 1. GObjects
    uintptr_t gobj_hit = scan_memory(text_ptr, text_len, "48 8B 05 ? ? ? ? 48 8B 0C C8 48 8D 04 D1");
    LH_ASSERT_TRUE(gobj_hit != 0);
    int32_t gobj_disp = 0;
    std::memcpy(&gobj_disp, reinterpret_cast<const void*>(gobj_hit + 3), 4);
    uint32_t gobj_objobjects_rva = static_cast<uint32_t>(static_cast<int64_t>(to_rva(gobj_hit)) + 7 + gobj_disp);
    uint32_t gobj_rva = gobj_objobjects_rva - static_cast<uint32_t>(offsetof(FUObjectArray, ObjObjects));
    LH_ASSERT_EQ(section_for_rva(secs, gobj_rva), std::string(".data"));

    // 2. GNames (FNamePool)
    uintptr_t gnames_hit = scan_memory(text_ptr, text_len, "48 8D 0D ? ? ? ? E8 ? ? ? ? C6 05 ? ? ? ? 01 0F 10");
    LH_ASSERT_TRUE(gnames_hit != 0);
    int32_t gnames_disp = 0;
    std::memcpy(&gnames_disp, reinterpret_cast<const void*>(gnames_hit + 3), 4);
    uint32_t gnames_rva = static_cast<uint32_t>(static_cast<int64_t>(to_rva(gnames_hit)) + 7 + gnames_disp);
    LH_ASSERT_EQ(section_for_rva(secs, gnames_rva), std::string(".data"));

    // 3. UObject::ProcessEvent (UE 4.27 GObjects[0]->VTable[68] = 0x133B450)
    uintptr_t pe_hit = scan_memory(
        text_ptr,
        text_len,
        "40 55 56 57 41 54 41 55 41 56 41 57 48 81 EC F0 00 00 00 48 8D 6C 24 30");
    LH_ASSERT_TRUE(pe_hit != 0);
    uint32_t pe_rva = to_rva(pe_hit);
    LH_ASSERT_EQ(section_for_rva(secs, pe_rva), std::string(".text"));

    std::cout << "  [PE] GObjects RVA=0x" << std::hex << gobj_rva
              << ", GNames RVA=0x" << gnames_rva
              << ", ProcessEvent RVA=0x" << pe_rva << std::dec << "\n";
}
