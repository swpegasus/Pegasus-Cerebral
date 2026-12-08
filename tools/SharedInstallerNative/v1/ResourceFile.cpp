#include "ResourceFile.h"
#include <bcrypt.h>
#include <cstring>
#include <stdexcept>
#include <vector>

namespace {
[[noreturn]] void fail() { throw std::runtime_error("bootstrap resource admission failed"); }
struct CloseFile { HANDLE h; ~CloseFile() { if (h && h != INVALID_HANDLE_VALUE) CloseHandle(h); } };
class SystemSha256 {
    using Open = NTSTATUS (WINAPI*)(BCRYPT_ALG_HANDLE*, LPCWSTR, LPCWSTR, ULONG);
    using Close = NTSTATUS (WINAPI*)(BCRYPT_ALG_HANDLE, ULONG);
    using Property = NTSTATUS (WINAPI*)(BCRYPT_HANDLE, LPCWSTR, PUCHAR, ULONG, ULONG*, ULONG);
    using Create = NTSTATUS (WINAPI*)(BCRYPT_ALG_HANDLE, BCRYPT_HASH_HANDLE*, PUCHAR, ULONG, PUCHAR, ULONG, ULONG);
    using Add = NTSTATUS (WINAPI*)(BCRYPT_HASH_HANDLE, PUCHAR, ULONG, ULONG);
    using Finish = NTSTATUS (WINAPI*)(BCRYPT_HASH_HANDLE, PUCHAR, ULONG, ULONG);
    using Destroy = NTSTATUS (WINAPI*)(BCRYPT_HASH_HANDLE);
    HMODULE module_{}; BCRYPT_ALG_HANDLE algorithm_{}; BCRYPT_HASH_HANDLE hash_{};
    Close close_{}; Add add_{}; Finish finish_{}; Destroy destroy_{};
    std::vector<unsigned char> object_;
    template<class T> T symbol(const char* name) { auto p = GetProcAddress(module_, name); if (!p) fail(); return reinterpret_cast<T>(p); }
public:
    SystemSha256() {
        try {
            // Load only the OS copy, never a DLL from the launched installer's directory.
            module_ = LoadLibraryExW(L"bcrypt.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
            if (!module_) fail();
            std::vector<wchar_t> system(32768), actual(32768);
            UINT count = GetSystemDirectoryW(system.data(), static_cast<UINT>(system.size()));
            DWORD got = GetModuleFileNameW(module_, actual.data(), static_cast<DWORD>(actual.size()));
            if (!count || count >= system.size() || !got || got >= actual.size()) fail();
            const std::wstring expected = std::wstring(system.data(), count) + L"\\bcrypt.dll";
            if (CompareStringOrdinal(expected.c_str(), -1, actual.data(), -1, TRUE) != CSTR_EQUAL) fail();
            auto open = symbol<Open>("BCryptOpenAlgorithmProvider");
            close_ = symbol<Close>("BCryptCloseAlgorithmProvider");
            auto property = symbol<Property>("BCryptGetProperty");
            auto create = symbol<Create>("BCryptCreateHash");
            add_ = symbol<Add>("BCryptHashData");
            finish_ = symbol<Finish>("BCryptFinishHash");
            destroy_ = symbol<Destroy>("BCryptDestroyHash");
            if (open(&algorithm_, BCRYPT_SHA256_ALGORITHM, MS_PRIMITIVE_PROVIDER, 0) < 0) fail();
            ULONG length = 0, received = 0;
            if (property(algorithm_, BCRYPT_OBJECT_LENGTH, reinterpret_cast<PUCHAR>(&length), sizeof length, &received, 0) < 0 ||
                received != sizeof length || !length || length > 1024 * 1024) fail();
            object_.resize(length);
            if (create(algorithm_, &hash_, object_.data(), length, nullptr, 0, 0) < 0) fail();
        } catch (...) { release(); throw; }
    }
    ~SystemSha256() { release(); }
    void update(const unsigned char* data, ULONG length) { if (add_(hash_, const_cast<PUCHAR>(data), length, 0) < 0) fail(); }
    std::array<unsigned char, 32> finish() {
        std::array<unsigned char, 32> value{};
        if (finish_(hash_, value.data(), static_cast<ULONG>(value.size()), 0) < 0) fail();
        return value;
    }
private:
    void release() noexcept {
        if (hash_ && destroy_) destroy_(hash_);
        hash_ = nullptr;
        if (algorithm_ && close_) close_(algorithm_, 0);
        algorithm_ = nullptr;
        if (module_) FreeLibrary(module_);
        module_ = nullptr;
    }
};
std::wstring finalPath(HANDLE handle) {
    std::vector<wchar_t> buffer(32768);
    DWORD size = GetFinalPathNameByHandleW(handle, buffer.data(), static_cast<DWORD>(buffer.size()), FILE_NAME_NORMALIZED | VOLUME_NAME_DOS);
    if (!size || size >= buffer.size()) fail();
    return std::wstring(buffer.data(), size);
}
}

void VerifyEmbeddedIdentity(HMODULE image, size_t expectedLength,
    const std::array<unsigned char, 32>& expectedSha256) {
    if (!image || !expectedLength || expectedLength > 65536) fail();
    HRSRC resource = FindResourceW(image, MAKEINTRESOURCEW(103), RT_RCDATA);
    if (!resource) fail();
    DWORD length = SizeofResource(image, resource);
    HGLOBAL loaded = LoadResource(image, resource);
    auto* bytes = static_cast<const unsigned char*>(LockResource(loaded));
    if (!loaded || !bytes || length != expectedLength) fail();
    SystemSha256 hash;
    hash.update(bytes, length);
    if (hash.finish() != expectedSha256) fail();
}

void VerifyPinnedFile(HANDLE file, size_t expectedLength,
    const std::array<unsigned char, 32>& expectedSha256) {
    if (!file || file == INVALID_HANDLE_VALUE || !expectedLength || expectedLength > 512u * 1024u * 1024u) fail();
    LARGE_INTEGER size{}, beginning{};
    if (!GetFileSizeEx(file, &size) || size.QuadPart != expectedLength || !SetFilePointerEx(file, beginning, nullptr, FILE_BEGIN)) fail();
    SystemSha256 hash;
    std::array<unsigned char, 64 * 1024> buffer{};
    DWORD count = 0;
    while (true) {
        if (!ReadFile(file, buffer.data(), static_cast<DWORD>(buffer.size()), &count, nullptr)) fail();
        if (!count) break;
        hash.update(buffer.data(), count);
    }
    if (hash.finish() != expectedSha256 || !SetFilePointerEx(file, beginning, nullptr, FILE_BEGIN)) fail();
}

HANDLE MaterializePinnedResource(HMODULE image, unsigned id, const ProtectedStage& stage,
    size_t expectedLength, const std::array<unsigned char, 32>& expectedSha256) {
    if (!image || (id != 101 && id != 102) || !expectedLength || expectedLength > 512u * 1024u * 1024u) fail();
    const std::wstring destination = stage.path() + (id == 101 ? L"\\managed-verifier.exe" : L"\\inner-installer.exe");
    if (destination.size() > 240) fail();
    HRSRC resource = FindResourceW(image, MAKEINTRESOURCEW(id), RT_RCDATA);
    if (!resource) fail();
    DWORD length = SizeofResource(image, resource);
    HGLOBAL loaded = LoadResource(image, resource);
    auto* bytes = static_cast<const unsigned char*>(LockResource(loaded));
    if (!loaded || !bytes || length != expectedLength) fail();

    SystemSha256 hash;
    hash.update(bytes, length);
    if (hash.finish() != expectedSha256) fail();

    // CREATE_NEW refuses a planted path. The stage DACL and retained directory
    // handle protect the narrow write-to-read-handle transition below.
    CloseFile output{CreateFileW(destination.c_str(), GENERIC_WRITE | FILE_READ_ATTRIBUTES, FILE_SHARE_READ, nullptr,
        CREATE_NEW, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT, nullptr)};
    if (output.h == INVALID_HANDLE_VALUE) fail();
    FILE_ID_INFO originalId{};
    if (!GetFileInformationByHandleEx(output.h, FileIdInfo, &originalId, sizeof originalId)) fail();
    DWORD written = 0;
    if (!WriteFile(output.h, bytes, length, &written, nullptr) || written != length || !FlushFileBuffers(output.h)) fail();
    CloseHandle(output.h); output.h = nullptr;
    CloseFile pinnedFile{CreateFileW(destination.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr,
        OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT, nullptr)};
    HANDLE pinned = pinnedFile.h;
    if (pinned == INVALID_HANDLE_VALUE) fail();
    FILE_ATTRIBUTE_TAG_INFO attributes{};
    FILE_ID_INFO reopenedId{};
    LARGE_INTEGER actual{};
    if (!GetFileInformationByHandleEx(pinned, FileAttributeTagInfo, &attributes, sizeof attributes) ||
        (attributes.FileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) ||
        !GetFileInformationByHandleEx(pinned, FileIdInfo, &reopenedId, sizeof reopenedId) ||
        originalId.VolumeSerialNumber != reopenedId.VolumeSerialNumber ||
        std::memcmp(&originalId.FileId, &reopenedId.FileId, sizeof originalId.FileId) != 0 ||
        !GetFileSizeEx(pinned, &actual) || actual.QuadPart != length) {
        fail();
    }
    const std::wstring expectedFinal = finalPath(stage.directory()) +
        (id == 101 ? L"\\managed-verifier.exe" : L"\\inner-installer.exe");
    const std::wstring actualFinal = finalPath(pinned);
    if (CompareStringOrdinal(expectedFinal.c_str(), -1, actualFinal.c_str(), -1, TRUE) != CSTR_EQUAL) {
        fail();
    }
    VerifyPinnedFile(pinned, expectedLength, expectedSha256);
    pinnedFile.h = nullptr;
    return pinned;
}
