#include "longhouse/ue5_types.hpp"

#include "longhouse/aob_scanner.hpp"
#include "longhouse/logger.hpp"

#include <Windows.h>
#include <algorithm>
#include <cstring>
#include <mutex>
#include <sstream>
#include <unordered_map>

namespace longhouse {

namespace {

std::string format_address(const char* label, uintptr_t address) {
    std::ostringstream oss;
    oss << label << " = 0x" << std::hex << std::uppercase << address;
    return oss.str();
}

} // namespace

std::string FNameEntry::to_string() const {
    const uint16_t len = Header.Len;
    if (len == 0 || len >= 1024) {
        return {};
    }
    if (!Header.bIsWide) {
        return std::string(AnsiName, len);
    }

    int needed = WideCharToMultiByte(CP_UTF8, 0, WideName, static_cast<int>(len), nullptr, 0, nullptr, nullptr);
    if (needed <= 0) {
        return {};
    }
    std::string out(static_cast<size_t>(needed), '\0');
    WideCharToMultiByte(CP_UTF8, 0, WideName, static_cast<int>(len), out.data(), needed, nullptr, nullptr);
    return out;
}

const FNameEntry* FNamePool::get_entry(uint32_t index) const {
    const uint32_t block_idx = index >> 16;
    const uint32_t offset = (index & 0xFFFFu) * 2u; // UE5 FNamePool stride = 2
    if (block_idx >= 8192 || !Blocks[block_idx]) {
        return nullptr;
    }
    return reinterpret_cast<const FNameEntry*>(Blocks[block_idx] + offset);
}

std::string FNamePool::to_string(FName name) const {
    const FNameEntry* entry = get_entry(name.ComparisonIndex);
    if (!entry) {
        return {};
    }
    std::string s = entry->to_string();
    if (name.Number > 0) {
        s += "_" + std::to_string(name.Number - 1);
    }
    return s;
}

UObject* FUObjectArray::FChunkedFixedUObjectArray::get_by_index(int32_t index) const {
    if (index < 0 || index >= NumElements || !Objects) {
        return nullptr;
    }
    const int32_t chunk_idx = index / kNumElementsPerChunk;
    const int32_t within_chunk = index % kNumElementsPerChunk;
    if (chunk_idx >= NumChunks || !Objects[chunk_idx]) {
        return nullptr;
    }
    return Objects[chunk_idx][within_chunk].Object;
}

UE5Context& UE5Context::instance() {
    static UE5Context inst;
    return inst;
}

bool UE5Context::initialize_from_process() {
    auto& addr_lib = AddressLibrary::instance();

    // 1. GObjects
    if (auto cached = addr_lib.get_address("GObjects"); cached != 0) {
        gobjects_ = reinterpret_cast<FUObjectArray*>(cached);
    } else {
        // UE 4.27 / UE5 Win64 GObjects AOB (points to GUObjectArray.ObjObjects.Objects)
        uintptr_t hit = scan_module(nullptr, "48 8B 05 ? ? ? ? 48 8B 0C C8 48 8D 04 D1");
        if (hit) {
            uintptr_t obj_objects_addr = resolve_rip_relative(hit, 7, 3);
            uintptr_t gobjects_addr = obj_objects_addr - offsetof(FUObjectArray, ObjObjects);
            addr_lib.register_address("GObjects", gobjects_addr);
            gobjects_ = reinterpret_cast<FUObjectArray*>(gobjects_addr);
        } else {
            hit = scan_module(nullptr, "48 8D 0D ? ? ? ? E8 ? ? ? ? C6 05 ? ? ? ? 01");
            if (hit) {
                uintptr_t resolved = resolve_rip_relative(hit, 7, 3);
                addr_lib.register_address("GObjects", resolved);
                gobjects_ = reinterpret_cast<FUObjectArray*>(resolved);
            }
        }
    }

    // 2. GNames (FNamePool)
    if (auto cached = addr_lib.get_address("GNames"); cached != 0) {
        gnames_ = reinterpret_cast<FNamePool*>(cached);
    } else {
        // 2.1.1.2 (UE 4.27.2): static-local FNamePool initializer followed by `movups xmm0, ...` (0F 10).
        uintptr_t hit = scan_module(nullptr, "48 8D 0D ? ? ? ? E8 ? ? ? ? C6 05 ? ? ? ? 01 0F 10");
        if (!hit) {
            // 2.7.0.5 (UE 4.27): same GetGlobalNames static-local initializer, followed by `movaps xmm0, ...` (0F 28).
            hit = scan_module(nullptr, "48 8D 0D ? ? ? ? E8 ? ? ? ? C6 05 ? ? ? ? 01 0F 28");
        }
        if (!hit) {
            hit = scan_module(nullptr, "48 8D 05 ? ? ? ? EB 16 48 8D 0D");
        }
        if (hit) {
            uintptr_t resolved = resolve_rip_relative(hit, 7, 3);
            addr_lib.register_address("GNames", resolved);
            gnames_ = reinterpret_cast<FNamePool*>(resolved);
        }
    }

    // 3. ProcessEvent (prefer GObjects[0]->VTable[68], then UE 4.27 AOB, then fallback)
    if (auto cached = addr_lib.get_address("ProcessEvent"); cached != 0) {
        process_event_addr_ = cached;
    } else {
        uintptr_t pe_addr = 0;
        if (UObject* obj0 = get_object_by_index(0); obj0 && obj0->VTable) {
            pe_addr = reinterpret_cast<uintptr_t>(obj0->VTable[68]);
        }
        if (!pe_addr) {
            pe_addr = scan_module(nullptr, "40 55 56 57 41 54 41 55 41 56 41 57 48 81 EC F0 00 00 00 48 8D 6C 24 30");
        }
        if (!pe_addr) {
            pe_addr = scan_module(nullptr, "40 55 56 57 41 54 41 55 41 56 41 57 48 81 EC ? ? ? ? 48 8D 6C 24 ? 48 89 9D ? ? ? ? 48 8B 05");
        }
        if (pe_addr) {
            addr_lib.register_address("ProcessEvent", pe_addr);
            process_event_addr_ = pe_addr;
        }
    }

    Logger::instance().log(
        LH_LOG_INFO,
        "UE5",
        format_address("GObjects", reinterpret_cast<uintptr_t>(gobjects_)) + ", " +
            format_address("GNames", reinterpret_cast<uintptr_t>(gnames_)) + ", " +
            format_address("ProcessEvent", process_event_addr_));

    return gobjects_ != nullptr && gnames_ != nullptr && process_event_addr_ != 0;
}

int32_t UE5Context::get_object_count() const {
    if (!gobjects_) {
        return 0;
    }
    return gobjects_->ObjObjects.NumElements;
}

UObject* UE5Context::get_object_by_index(int32_t index) const {
    if (!gobjects_) {
        return nullptr;
    }
    return gobjects_->ObjObjects.get_by_index(index);
}

std::string UE5Context::get_object_name(const UObject* obj) const {
    if (!obj || !gnames_) {
        return {};
    }
    return gnames_->to_string(obj->NamePrivate);
}

std::string UE5Context::get_object_full_name(const UObject* obj) const {
    if (!obj || !obj->ClassPrivate || !gnames_) {
        return {};
    }

    std::string temp;
    for (const UObject* outer = obj->OuterPrivate; outer != nullptr; outer = outer->OuterPrivate) {
        temp = get_object_name(outer) + "." + temp;
    }

    std::string full_name = get_object_name(obj->ClassPrivate);
    full_name += " ";
    full_name += temp;
    full_name += get_object_name(obj);
    return full_name;
}

UObject* UE5Context::find_object(std::string_view full_name) const {
    if (!gobjects_ || !gnames_) {
        return nullptr;
    }
    const int32_t count = get_object_count();
    for (int32_t i = 0; i < count; ++i) {
        UObject* obj = get_object_by_index(i);
        if (obj && get_object_full_name(obj) == full_name) {
            return obj;
        }
    }

    // Also accept the path form without the leading class name
    // (e.g. "/Game/.../DT_ListOfItems.DT_ListOfItems"). The game's full-name
    // format prepends the class name ("DataTable /Game/..."), and callers
    // historically passed only the path. Both forms resolve here on 2.1.x and 2.7.x.
    if (full_name.find(' ') == std::string_view::npos) {
        for (int32_t i = 0; i < count; ++i) {
            UObject* obj = get_object_by_index(i);
            if (!obj) continue;
            std::string path;
            for (const UObject* outer = obj->OuterPrivate; outer != nullptr; outer = outer->OuterPrivate) {
                path = get_object_name(outer) + "." + path;
            }
            path += get_object_name(obj);
            if (path == full_name) {
                return obj;
            }
        }
    }
    return nullptr;
}

UClass* UE5Context::find_class(std::string_view class_name) const {
    if (!gobjects_ || !gnames_) {
        return nullptr;
    }
    const int32_t count = get_object_count();
    for (int32_t i = 0; i < count; ++i) {
        UObject* obj = get_object_by_index(i);
        if (!obj) continue;
        if (get_object_name(obj) == class_name) {
            if (obj->ClassPrivate) {
                const std::string meta_cls = get_object_name(obj->ClassPrivate);
                if (meta_cls == "Class" ||
                    meta_cls == "WidgetBlueprintGeneratedClass" ||
                    meta_cls == "BlueprintGeneratedClass") {
                    return static_cast<UClass*>(obj);
                }
            }
        }
    }
    return nullptr;
}

UFunction* UE5Context::find_function(UClass* uclass, std::string_view func_name) const {
    if (!uclass || !gnames_) {
        return nullptr;
    }
    for (UStruct* cur = uclass; cur != nullptr; cur = cur->SuperStruct) {
        for (UField* child = cur->Children; child != nullptr; child = child->Next) {
            if (get_object_name(child) == func_name) {
                return static_cast<UFunction*>(child);
            }
        }
    }
    return nullptr;
}

FProperty* UE5Context::find_property(UStruct* ustruct, std::string_view prop_name) const {
    if (!ustruct || !gnames_) {
        return nullptr;
    }
    for (UStruct* cur = ustruct; cur != nullptr; cur = cur->SuperStruct) {
        for (FField* prop = cur->ChildProperties; prop != nullptr; prop = prop->Next) {
            if (gnames_->to_string(prop->NamePrivate) == prop_name) {
                return static_cast<FProperty*>(prop);
            }
        }
    }
    return nullptr;
}

std::string UE5Context::fname_to_string(uint64_t fname_raw) const {
    if (!gnames_) {
        return {};
    }
    return gnames_->to_string(FName::from_raw(fname_raw));
}

uint64_t UE5Context::string_to_fname(std::string_view name) const {
    if (!gnames_ || name.empty()) {
        return 0;
    }

    static std::mutex s_fname_cache_mutex;
    static std::unordered_map<std::string, uint64_t> s_fname_cache;

    {
        std::lock_guard<std::mutex> lock(s_fname_cache_mutex);
        auto it = s_fname_cache.find(std::string(name));
        if (it != s_fname_cache.end()) {
            return it->second;
        }
    }

    const uint32_t max_blocks = (std::min)(gnames_->CurrentBlock + 1, 8192u);
    constexpr uint32_t kBlockSize = 65536u * 2u; // 65536 stride-2 slots per block = 131072 bytes

    for (uint32_t b = 0; b < max_blocks; ++b) {
        const uint8_t* block = gnames_->Blocks[b];
        if (!block) continue;

        const uint32_t block_limit = (b == gnames_->CurrentBlock)
            ? (std::min)(gnames_->CurrentByteCursor, kBlockSize)
            : kBlockSize;

        uint32_t offset = 0;
        while (offset + sizeof(FNameEntryHeader) <= block_limit) {
            const auto* entry = reinterpret_cast<const FNameEntry*>(block + offset);
            const uint16_t len = entry->Header.Len;
            if (len == 0 || len >= 1024) {
                break;
            }
            const uint32_t char_bytes = entry->Header.bIsWide ? (static_cast<uint32_t>(len) * 2u) : static_cast<uint32_t>(len);
            const uint32_t entry_bytes = (sizeof(FNameEntryHeader) + char_bytes + 1u) & ~1u;
            if (offset + entry_bytes > block_limit) {
                break;
            }

            if (entry->to_string() == name) {
                const uint32_t comp_idx = (b << 16) | (offset >> 1);
                const uint64_t raw = FName{comp_idx, 0}.to_raw();
                std::lock_guard<std::mutex> lock(s_fname_cache_mutex);
                s_fname_cache[std::string(name)] = raw;
                return raw;
            }
            offset += entry_bytes;
        }
    }

    return 0;
}

void UE5Context::invoke_process_event(UObject* obj, UFunction* func, void* params) const {
    if (!obj || !func || process_event_addr_ == 0) {
        return;
    }
    using ProcessEventFn = void(__fastcall*)(UObject*, UFunction*, void*);
    auto fn = reinterpret_cast<ProcessEventFn>(process_event_addr_);
    fn(obj, func, params);
}

} // namespace longhouse
