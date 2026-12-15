#pragma once

#include "longhouse/abi.h"
#include <filesystem>
#include <string_view>

namespace longhouse {

class Logger {
public:
    static Logger& instance();

    void init(const std::filesystem::path& log_file_path);
    void shutdown();

    void log(LhLogLevel level, std::string_view category, std::string_view message);

    void trace(std::string_view category, std::string_view msg) { log(LH_LOG_TRACE, category, msg); }
    void debug(std::string_view category, std::string_view msg) { log(LH_LOG_DEBUG, category, msg); }
    void info(std::string_view category, std::string_view msg)  { log(LH_LOG_INFO, category, msg); }
    void warn(std::string_view category, std::string_view msg)  { log(LH_LOG_WARN, category, msg); }
    void error(std::string_view category, std::string_view msg) { log(LH_LOG_ERROR, category, msg); }
    void fatal(std::string_view category, std::string_view msg) { log(LH_LOG_FATAL, category, msg); }

private:
    Logger() = default;
    ~Logger();

    Logger(const Logger&) = delete;
    Logger& operator=(const Logger&) = delete;
};

} // namespace longhouse
