#pragma once

#include <functional>
#include <iostream>
#include <sstream>
#include <stdexcept>
#include <string>
#include <vector>

namespace longhouse::test {

struct TestCase {
    std::string name;
    std::function<void()> fn;
};

inline std::vector<TestCase>& registry() {
    static std::vector<TestCase> tests;
    return tests;
}

struct Registrar {
    Registrar(const char* name, std::function<void()> fn) {
        registry().push_back(TestCase{name, std::move(fn)});
    }
};

#define LH_CONCAT_INNER(a, b) a##b
#define LH_CONCAT(a, b) LH_CONCAT_INNER(a, b)

#define LH_TEST(name) \
    static void LH_CONCAT(lh_test_fn_, __LINE__)(); \
    static ::longhouse::test::Registrar LH_CONCAT(lh_test_reg_, __LINE__)( \
        #name, &LH_CONCAT(lh_test_fn_, __LINE__)); \
    static void LH_CONCAT(lh_test_fn_, __LINE__)()

#define LH_ASSERT_TRUE(expr) \
    do { \
        if (!(expr)) { \
            std::ostringstream oss; \
            oss << __FILE__ << ":" << __LINE__ << " Assertion failed: " << #expr; \
            throw std::runtime_error(oss.str()); \
        } \
    } while (false)

#define LH_ASSERT_EQ(a, b) \
    do { \
        const auto& _va = (a); \
        const auto& _vb = (b); \
        if (!(_va == _vb)) { \
            std::ostringstream oss; \
            oss << __FILE__ << ":" << __LINE__ << " Expected " << #a << " == " << #b; \
            throw std::runtime_error(oss.str()); \
        } \
    } while (false)

} // namespace longhouse::test
