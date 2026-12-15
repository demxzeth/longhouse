#include "longhouse/aob_scanner.hpp"

#include <Windows.h>
#include <cctype>
#include <cstring>
#include <fstream>
#include <sstream>

namespace longhouse {

namespace {

int hex_char_to_int(char c) {
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    if (c >= 'A' && c <= 'F') return c - 'A' + 10;
    return -1;
}

} // namespace

std::optional<std::vector<PatternByte>> parse_ida_pattern(std::string_view pattern) {
    std::vector<PatternByte> result;
    size_t i = 0;
    const size_t n = pattern.size();

    while (i < n) {
        while (i < n && std::isspace(static_cast<unsigned char>(pattern[i]))) {
            ++i;
        }
        if (i >= n) break;

        size_t start = i;
        while (i < n && !std::isspace(static_cast<unsigned char>(pattern[i]))) {
            ++i;
        }
        std::string_view token = pattern.substr(start, i - start);

        if (token == "?" || token == "??") {
            result.push_back(PatternByte{0, true});
        } else if (token.size() == 2) {
            int hi = hex_char_to_int(token[0]);
            int lo = hex_char_to_int(token[1]);
            if (hi < 0 || lo < 0) {
                return std::nullopt;
            }
            result.push_back(PatternByte{static_cast<uint8_t>((hi << 4) | lo), false});
        } else {
            return std::nullopt;
        }
    }

    if (result.empty()) {
        return std::nullopt;
    }

    // Reject patterns that are 100% wildcards? No, allow it, though unusual.
    return result;
}

uintptr_t scan_memory(const uint8_t* start, size_t size, const std::vector<PatternByte>& pattern) {
    if (!start || pattern.empty() || size < pattern.size()) {
        return 0;
    }

    const size_t pat_len = pattern.size();
    const size_t limit = size - pat_len;

    for (size_t i = 0; i <= limit; ++i) {
        bool matched = true;
        for (size_t j = 0; j < pat_len; ++j) {
            if (!pattern[j].is_wildcard && start[i + j] != pattern[j].value) {
                matched = false;
                break;
            }
        }
        if (matched) {
            return reinterpret_cast<uintptr_t>(start + i);
        }
    }

    return 0;
}

uintptr_t scan_memory(const uint8_t* start, size_t size, std::string_view ida_pattern) {
    auto parsed = parse_ida_pattern(ida_pattern);
    if (!parsed) {
        return 0;
    }
    return scan_memory(start, size, *parsed);
}

uintptr_t scan_module(const char* module_name, std::string_view ida_pattern) {
    HMODULE mod = GetModuleHandleA(module_name);
    if (!mod) {
        return 0;
    }

    auto base = reinterpret_cast<const uint8_t*>(mod);
    auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE) {
        return 0;
    }

    auto nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE) {
        return 0;
    }

    const size_t image_size = nt->OptionalHeader.SizeOfImage;
    return scan_memory(base, image_size, ida_pattern);
}

uintptr_t resolve_rip_relative(uintptr_t instruction_addr, size_t instr_len, size_t disp_offset) {
    if (instruction_addr == 0) {
        return 0;
    }
    int32_t disp = 0;
    std::memcpy(&disp, reinterpret_cast<const void*>(instruction_addr + disp_offset), sizeof(disp));
    return instruction_addr + instr_len + static_cast<intptr_t>(disp);
}

AddressLibrary& AddressLibrary::instance() {
    static AddressLibrary inst;
    return inst;
}

void AddressLibrary::register_address(std::string_view name, uintptr_t address) {
    std::lock_guard<std::mutex> lock(mutex_);
    addresses_[std::string(name)] = address;
}

uintptr_t AddressLibrary::get_address(std::string_view name) const {
    std::lock_guard<std::mutex> lock(mutex_);
    auto it = addresses_.find(std::string(name));
    return (it != addresses_.end()) ? it->second : 0;
}

bool AddressLibrary::has_address(std::string_view name) const {
    std::lock_guard<std::mutex> lock(mutex_);
    return addresses_.find(std::string(name)) != addresses_.end();
}

void AddressLibrary::clear() {
    std::lock_guard<std::mutex> lock(mutex_);
    addresses_.clear();
}

bool AddressLibrary::load_cache(const std::filesystem::path& path) {
    std::error_code ec;
    if (!std::filesystem::exists(path, ec)) {
        return false;
    }

    std::ifstream ifs(path);
    if (!ifs.is_open()) {
        return false;
    }

    std::string content((std::istreambuf_iterator<char>(ifs)), std::istreambuf_iterator<char>());
    // Minimal flat JSON object parser: { "Name": "0x1234", ... }
    std::lock_guard<std::mutex> lock(mutex_);
    size_t pos = 0;
    while (true) {
        auto q1 = content.find('"', pos);
        if (q1 == std::string::npos) break;
        auto q2 = content.find('"', q1 + 1);
        if (q2 == std::string::npos) break;
        std::string key = content.substr(q1 + 1, q2 - q1 - 1);

        auto colon = content.find(':', q2 + 1);
        if (colon == std::string::npos) break;
        auto q3 = content.find('"', colon + 1);
        if (q3 == std::string::npos) break;
        auto q4 = content.find('"', q3 + 1);
        if (q4 == std::string::npos) break;
        std::string val_str = content.substr(q3 + 1, q4 - q3 - 1);

        try {
            uintptr_t val = std::stoull(val_str, nullptr, 0);
            addresses_[key] = val;
        } catch (...) {
            // Skip malformed entry
        }
        pos = q4 + 1;
    }
    return true;
}

bool AddressLibrary::save_cache(const std::filesystem::path& path) const {
    std::error_code ec;
    if (path.has_parent_path()) {
        std::filesystem::create_directories(path.parent_path(), ec);
    }

    std::ofstream ofs(path, std::ios::out | std::ios::trunc);
    if (!ofs.is_open()) {
        return false;
    }

    std::lock_guard<std::mutex> lock(mutex_);
    ofs << "{\n";
    size_t idx = 0;
    for (const auto& [key, val] : addresses_) {
        ofs << "  \"" << key << "\": \"0x" << std::hex << val << std::dec << "\"";
        if (++idx < addresses_.size()) {
            ofs << ",";
        }
        ofs << "\n";
    }
    ofs << "}\n";
    return true;
}

} // namespace longhouse
