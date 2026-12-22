#include "longhouse/logger.hpp"

#include <Windows.h>
#include <chrono>
#include <cstdio>
#include <fstream>
#include <iomanip>
#include <mutex>
#include <sstream>

namespace longhouse {

namespace {
std::mutex g_log_mutex;
std::ofstream g_log_file;
bool g_initialized = false;

const char* level_to_str(LhLogLevel level) {
    switch (level) {
        case LH_LOG_TRACE: return "TRACE";
        case LH_LOG_DEBUG: return "DEBUG";
        case LH_LOG_INFO:  return "INFO ";
        case LH_LOG_WARN:  return "WARN ";
        case LH_LOG_ERROR: return "ERROR";
        case LH_LOG_FATAL: return "FATAL";
        default:           return "INFO ";
    }
}
} // namespace

Logger& Logger::instance() {
    static Logger inst;
    return inst;
}

Logger::~Logger() {
    shutdown();
}

void Logger::init(const std::filesystem::path& log_file_path) {
    std::lock_guard<std::mutex> lock(g_log_mutex);
    if (g_initialized) {
        return;
    }

    std::error_code ec;
    if (log_file_path.has_parent_path()) {
        std::filesystem::create_directories(log_file_path.parent_path(), ec);
    }

    g_log_file.open(log_file_path, std::ios::out | std::ios::trunc);
    g_initialized = true;
}

void Logger::shutdown() {
    std::lock_guard<std::mutex> lock(g_log_mutex);
    if (g_log_file.is_open()) {
        g_log_file.flush();
        g_log_file.close();
    }
    g_initialized = false;
}

void Logger::log(LhLogLevel level, std::string_view category, std::string_view message) {
    auto now = std::chrono::system_clock::now();
    auto tt = std::chrono::system_clock::to_time_t(now);
    auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(now.time_since_epoch()) % 1000;

    std::tm tm_buf{};
    localtime_s(&tm_buf, &tt);

    std::ostringstream oss;
    oss << std::put_time(&tm_buf, "%H:%M:%S")
        << '.' << std::setw(3) << std::setfill('0') << ms.count()
        << " [" << level_to_str(level) << "]"
        << " [" << category << "] "
        << message << '\n';

    const std::string line = oss.str();

    std::lock_guard<std::mutex> lock(g_log_mutex);
    if (g_log_file.is_open()) {
        g_log_file << line;
        if (level >= LH_LOG_WARN) {
            g_log_file.flush();
        }
    }
    OutputDebugStringA(line.c_str());
}

} // namespace longhouse
