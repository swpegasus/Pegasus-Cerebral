#pragma once
#include <array>
#include <cstddef>
#include <cstdint>
#include <string>
#include <vector>

struct GuardFrame final {
    std::uint16_t role{};
    std::uint32_t innerPid{}, managedPid{};
    std::uint64_t innerCreated{}, managedCreated{};
    std::array<unsigned char, 32> manifestSha256{};
    std::wstring kitRoot;
};

// Parse bytes as an explicit little-endian wire format, never a native struct.
// This only validates the frame; caller must authenticate the actual OS peers.
GuardFrame ParseGuardFrame(const unsigned char* bytes, size_t size, std::uint16_t expectedRole);
std::array<unsigned char, 20> EncodeGuardReadiness(std::uint16_t role, std::uint32_t innerPid, std::uint64_t innerCreated);
// Parsing handle values does not authenticate or validate their kernel objects.
std::vector<std::uintptr_t> ParseGuardCustody(const unsigned char* bytes, size_t size);
