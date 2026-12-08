#include "GuardFrame.h"
#include <windows.h>
#include <algorithm>
#include <stdexcept>
#include <limits>
#include <unordered_set>
#include <vector>

namespace {
[[noreturn]] void invalid() { throw std::runtime_error("invalid bootstrap guard frame"); }
std::uint16_t u16(const unsigned char* p) { return static_cast<std::uint16_t>(p[0] | (static_cast<std::uint16_t>(p[1]) << 8)); }
std::uint32_t u32(const unsigned char* p) { return static_cast<std::uint32_t>(u16(p)) | (static_cast<std::uint32_t>(u16(p + 2)) << 16); }
std::uint64_t u64(const unsigned char* p) { return static_cast<std::uint64_t>(u32(p)) | (static_cast<std::uint64_t>(u32(p + 4)) << 32); }
}

GuardFrame ParseGuardFrame(const unsigned char* bytes, size_t size, std::uint16_t expectedRole) {
    if (!bytes || size < 74 || size > 1024 || expectedRole < 1 || expectedRole > 2 ||
        bytes[0] != 0x50 || bytes[1] != 0x47 || bytes[2] != 0x53 || bytes[3] != 0x42 ||
        u16(bytes + 4) != 1 || u16(bytes + 6) != expectedRole || u32(bytes + 8) != size || u16(bytes + 70) != 0) invalid();
    const auto chars = u16(bytes + 68);
    if (!chars || chars > 240 || size != 72u + 2u * chars) invalid();
    GuardFrame frame;
    frame.role = expectedRole;
    frame.innerPid = u32(bytes + 12); frame.innerCreated = u64(bytes + 16);
    frame.managedPid = u32(bytes + 24); frame.managedCreated = u64(bytes + 28);
    if (!frame.innerPid || !frame.managedPid || !frame.innerCreated || !frame.managedCreated ||
        frame.innerCreated > INT64_MAX || frame.managedCreated > INT64_MAX) invalid();
    std::copy_n(bytes + 36, 32, frame.manifestSha256.begin());
    if (std::all_of(frame.manifestSha256.begin(), frame.manifestSha256.end(), [](unsigned char c) { return c == 0; })) invalid();
    for (unsigned i = 0; i < chars; ++i) {
        auto c = u16(bytes + 72 + 2u * i);
        if (!c) invalid();
        if (c >= 0xd800 && c <= 0xdbff) {
            if (++i >= chars) invalid();
            auto low = u16(bytes + 72 + 2u * i);
            if (low < 0xdc00 || low > 0xdfff) invalid();
            frame.kitRoot.push_back(static_cast<wchar_t>(c)); frame.kitRoot.push_back(static_cast<wchar_t>(low));
        } else {
            if (c >= 0xdc00 && c <= 0xdfff) invalid();
            frame.kitRoot.push_back(static_cast<wchar_t>(c));
        }
    }
    const auto& root = frame.kitRoot;
    const bool drive = root.size() >= 3 && ((root[0] >= L'A' && root[0] <= L'Z') || (root[0] >= L'a' && root[0] <= L'z')) && root[1] == L':' && root[2] == L'\\';
    const bool unc = root.size() >= 5 && root[0] == L'\\' && root[1] == L'\\' && root[2] != L'?' && root[2] != L'.';
    if ((!drive && !unc) || root.find(L'/') != std::wstring::npos || root.find_first_of(L"<>\"|?*\r\n") != std::wstring::npos ||
        root.find(L':', drive ? 2 : 0) != std::wstring::npos) invalid();
    if (unc) {
        const size_t serverEnd = root.find(L'\\', 2);
        if (serverEnd == std::wstring::npos || serverEnd == 2 || serverEnd + 1 >= root.size() || root[serverEnd + 1] == L'\\') invalid();
    }
    size_t start = drive ? 3 : 2;
    while (start < root.size()) {
        const size_t end = root.find(L'\\', start);
        const size_t count = (end == std::wstring::npos ? root.size() : end) - start;
        if (!count || root[start + count - 1] == L'.' || root[start + count - 1] == L' ') invalid();
        std::wstring base = root.substr(start, count);
        const auto dot = base.find(L'.');
        if (dot != std::wstring::npos) base.resize(dot);
        for (auto& c : base) if (c >= L'a' && c <= L'z') c = static_cast<wchar_t>(c - L'a' + L'A');
        if (base == L"CON" || base == L"PRN" || base == L"AUX" || base == L"NUL" ||
            (base.size() == 4 && (base.compare(0, 3, L"COM") == 0 || base.compare(0, 3, L"LPT") == 0) && base[3] >= L'1' && base[3] <= L'9')) invalid();
        if (end == std::wstring::npos) break;
        start = end + 1;
    }
    std::vector<wchar_t> canonical(32768);
    DWORD actual = GetFullPathNameW(root.c_str(), static_cast<DWORD>(canonical.size()), canonical.data(), nullptr);
    if (!actual || actual >= canonical.size() || root != std::wstring(canonical.data(), actual)) invalid();
    return frame;
}

std::array<unsigned char, 20> EncodeGuardReadiness(std::uint16_t role, std::uint32_t innerPid, std::uint64_t innerCreated) {
    if ((role != 1 && role != 2) || !innerPid || !innerCreated || innerCreated > INT64_MAX) invalid();
    std::array<unsigned char, 20> bytes{};
    bytes[0]=0x50; bytes[1]=0x47; bytes[2]=0x53; bytes[3]=0x52;
    bytes[4]=1; bytes[6]=static_cast<unsigned char>(role);
    for (unsigned i=0;i<4;++i) bytes[8+i]=static_cast<unsigned char>(innerPid >> (8*i));
    for (unsigned i=0;i<8;++i) bytes[12+i]=static_cast<unsigned char>(innerCreated >> (8*i));
    return bytes;
}

std::vector<std::uintptr_t> ParseGuardCustody(const unsigned char* bytes, size_t size) {
    if (!bytes || size < 24 || size > 512u * 1024u || bytes[0]!=0x50 || bytes[1]!=0x47 || bytes[2]!=0x53 || bytes[3]!=0x48 ||
        u16(bytes+4)!=1 || u16(bytes+6)!=0) invalid();
    const auto count=u32(bytes+8);
    if (!count || count>60000 || size != 16u + static_cast<size_t>(count)*8u || u32(bytes+12)!=size) invalid();
    std::vector<std::uintptr_t> result;
    result.reserve(count);
    std::unordered_set<std::uintptr_t> unique;
    unique.reserve(count);
    for (std::uint32_t i=0;i<count;++i) {
        auto value=u64(bytes+16+static_cast<size_t>(i)*8u);
        if (!value || value>(std::numeric_limits<std::uintptr_t>::max)() || !unique.insert(static_cast<std::uintptr_t>(value)).second) invalid();
        result.push_back(static_cast<std::uintptr_t>(value));
    }
    return result;
}
