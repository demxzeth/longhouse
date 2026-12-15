#pragma once

#include <cstddef>
#include <cstdint>
#include <filesystem>
#include <mutex>
#include <optional>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

namespace longhouse {

struct PatternByte {
    uint8_t value = 0;
    bool is_wildcard = false;
};

/// Parses an IDA-style pattern string (e.g. "48 8B 05 ? ? ? ? 48 85 C0" or "??").
/// Returns std::nullopt if the pattern is empty or contains invalid hex tokens.
std::optional<std::vector<PatternByte>> parse_ida_pattern(std::string_view pattern);

/// Scans a raw memory buffer [start, start + size) for the given parsed pattern.
/// Returns the address of the first match, or 0 if not found.
uintptr_t scan_memory(const uint8_t* start, size_t size, const std::vector<PatternByte>& pattern);

/// Convenience overload that parses the IDA pattern and scans the buffer.
uintptr_t scan_memory(const uint8_t* start, size_t size, std::string_view ida_pattern);

/// Scans a loaded Windows module (nullptr = main game executable) for an IDA pattern.
uintptr_t scan_module(const char* module_name, std::string_view ida_pattern);

/// Resolves a RIP-relative 32-bit displacement in an x64 instruction.
/// Example: `48 8B 05 [disp32]` has instr_len = 7, disp_offset = 3.
uintptr_t resolve_rip_relative(uintptr_t instruction_addr, size_t instr_len, size_t disp_offset = 3);

/// Thread-safe registry and persistent cache of resolved game addresses.
class AddressLibrary {
public:
    static AddressLibrary& instance();

    void register_address(std::string_view name, uintptr_t address);
    uintptr_t get_address(std::string_view name) const;
    bool has_address(std::string_view name) const;
    void clear();

    /// Loads cached RVAs/addresses from a JSON file if present.
    bool load_cache(const std::filesystem::path& path);

    /// Saves registered addresses to a JSON file.
    bool save_cache(const std::filesystem::path& path) const;

private:
    AddressLibrary() = default;
    mutable std::mutex mutex_;
    std::unordered_map<std::string, uintptr_t> addresses_;
};

} // namespace longhouse
