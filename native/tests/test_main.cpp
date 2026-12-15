#include "test_harness.hpp"

#include <iostream>

int main() {
    int passed = 0;
    int failed = 0;

    for (const auto& tc : longhouse::test::registry()) {
        try {
            tc.fn();
            std::cout << "[PASS] " << tc.name << '\n';
            ++passed;
        } catch (const std::exception& ex) {
            std::cerr << "[FAIL] " << tc.name << ": " << ex.what() << '\n';
            ++failed;
        }
    }

    std::cout << "\nTotal: " << (passed + failed)
              << ", Passed: " << passed
              << ", Failed: " << failed << '\n';

    return failed == 0 ? 0 : 1;
}
