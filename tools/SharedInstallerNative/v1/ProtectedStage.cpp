#include "ProtectedStage.h"
#include <aclapi.h>
#include <sddl.h>
#include <shlobj.h>
#include <cwchar>
#include <cstdio>
#include <stdexcept>
#include <vector>

namespace {
[[noreturn]] void fail() { throw std::runtime_error("protected stage admission failed"); }
struct LocalDescriptor { PSECURITY_DESCRIPTOR value{}; ~LocalDescriptor() { if (value) LocalFree(value); } };
struct KnownFolderBuffer { PWSTR value{}; ~KnownFolderBuffer() { if (value) CoTaskMemFree(value); } };

void checkParentSecurity(HANDLE directory) {
    PSECURITY_DESCRIPTOR security = nullptr;
    PSID owner = nullptr;
    PACL dacl = nullptr;
    if (GetSecurityInfo(directory, SE_FILE_OBJECT, OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION,
        &owner, nullptr, &dacl, nullptr, &security) != ERROR_SUCCESS) fail();
    struct Release { PSECURITY_DESCRIPTOR p; ~Release() { if (p) LocalFree(p); } } release{security};
    BYTE admins[SECURITY_MAX_SID_SIZE], system[SECURITY_MAX_SID_SIZE];
    DWORD adminsSize = sizeof admins, systemSize = sizeof system;
    if (!CreateWellKnownSid(WinBuiltinAdministratorsSid, nullptr, admins, &adminsSize) ||
        !CreateWellKnownSid(WinLocalSystemSid, nullptr, system, &systemSize) || !owner || !dacl ||
        (!EqualSid(owner, admins) && !EqualSid(owner, system))) fail();
    constexpr ACCESS_MASK dangerous = DELETE | FILE_DELETE_CHILD | WRITE_DAC | WRITE_OWNER | GENERIC_ALL;
    for (DWORD i = 0; i < dacl->AceCount; ++i) {
        void* raw = nullptr;
        if (!GetAce(dacl, i, &raw)) fail();
        auto* header = static_cast<ACE_HEADER*>(raw);
        if (header->AceFlags & INHERIT_ONLY_ACE) continue;
        if (header->AceType == ACCESS_DENIED_ACE_TYPE) continue;
        if (header->AceType != ACCESS_ALLOWED_ACE_TYPE) fail();
        auto* ace = static_cast<ACCESS_ALLOWED_ACE*>(raw);
        auto* sid = reinterpret_cast<PSID>(&ace->SidStart);
        if ((ace->Mask & dangerous) && !EqualSid(sid, admins) && !EqualSid(sid, system)) fail();
    }
}

void checkStageSecurity(HANDLE directory) {
    PSECURITY_DESCRIPTOR security = nullptr;
    PSID owner = nullptr;
    PACL dacl = nullptr;
    PACL label = nullptr;
    if (GetSecurityInfo(directory, SE_FILE_OBJECT, OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION | LABEL_SECURITY_INFORMATION,
        &owner, nullptr, &dacl, &label, &security) != ERROR_SUCCESS) fail();
    struct Release { PSECURITY_DESCRIPTOR p; ~Release() { if (p) LocalFree(p); } } release{security};
    BYTE admins[SECURITY_MAX_SID_SIZE], system[SECURITY_MAX_SID_SIZE];
    DWORD adminsSize = sizeof admins, systemSize = sizeof system;
    if (!CreateWellKnownSid(WinBuiltinAdministratorsSid, nullptr, admins, &adminsSize) ||
        !CreateWellKnownSid(WinLocalSystemSid, nullptr, system, &systemSize) || !owner ||
        (!EqualSid(owner, admins) && !EqualSid(owner, system)) || !dacl) fail();
    SECURITY_DESCRIPTOR_CONTROL control; DWORD revision;
    if (!GetSecurityDescriptorControl(security, &control, &revision) || !(control & SE_DACL_PROTECTED)) fail();
    // Only the two trusted principals can appear in an allow ACE. Refuse
    // unfamiliar ACE kinds rather than infer their effective access.
    bool adminAllow = false, systemAllow = false;
    for (DWORD i = 0; i < dacl->AceCount; ++i) {
        void* raw = nullptr;
        if (!GetAce(dacl, i, &raw)) fail();
        auto* header = static_cast<ACE_HEADER*>(raw);
        if (header->AceType != ACCESS_ALLOWED_ACE_TYPE) fail();
        auto* ace = static_cast<ACCESS_ALLOWED_ACE*>(raw);
        auto* sid = reinterpret_cast<PSID>(&ace->SidStart);
        if (EqualSid(sid, admins)) adminAllow = true;
        else if (EqualSid(sid, system)) systemAllow = true;
        else fail();
    }
    if (!adminAllow || !systemAllow || !label) fail();
    BYTE high[SECURITY_MAX_SID_SIZE]; DWORD highSize = sizeof high;
    if (!CreateWellKnownSid(WinHighLabelSid, nullptr, high, &highSize) || label->AceCount != 1) fail();
    void* labelRaw = nullptr;
    if (!GetAce(label, 0, &labelRaw)) fail();
    auto* mandatory = static_cast<SYSTEM_MANDATORY_LABEL_ACE*>(labelRaw);
    if (mandatory->Header.AceType != SYSTEM_MANDATORY_LABEL_ACE_TYPE ||
        (mandatory->Header.AceFlags & (OBJECT_INHERIT_ACE | CONTAINER_INHERIT_ACE)) != (OBJECT_INHERIT_ACE | CONTAINER_INHERIT_ACE) ||
        !(mandatory->Mask & SYSTEM_MANDATORY_LABEL_NO_WRITE_UP) || !EqualSid(&mandatory->SidStart, high)) fail();
}
}

void VerifyProtectedStageHandle(HANDLE directory) { checkStageSecurity(directory); }

void ProtectedStage::holdDirectory(const std::wstring& path, bool allowOwnedCleanup) {
    HANDLE handle = CreateFileW(path.c_str(), FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES | READ_CONTROL | (allowOwnedCleanup ? DELETE : 0),
        FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING,
        FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    if (handle == INVALID_HANDLE_VALUE) fail();
    FILE_ATTRIBUTE_TAG_INFO info{};
    if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfo, &info, sizeof info) ||
        !(info.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) || (info.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT)) {
        CloseHandle(handle); fail();
    }
    std::vector<wchar_t> finalPath(32768);
    DWORD finalLength = GetFinalPathNameByHandleW(handle, finalPath.data(), static_cast<DWORD>(finalPath.size()),
        FILE_NAME_NORMALIZED | VOLUME_NAME_DOS);
    const std::wstring expected = L"\\\\?\\" + path;
    if (!finalLength || finalLength >= finalPath.size() ||
        CompareStringOrdinal(expected.c_str(), -1, finalPath.data(), -1, TRUE) != CSTR_EQUAL) {
        CloseHandle(handle); fail();
    }
    handles_.push_back(handle); // no FILE_SHARE_DELETE: the held generation cannot be renamed away
}

ProtectedStage::ProtectedStage() {
    bool stageCreated = false;
    try {
        // The API may allocate on failure, and constructing the string may
        // throw. Keep its allocation owned across both failure boundaries.
        KnownFolderBuffer known;
        if (FAILED(SHGetKnownFolderPath(FOLDERID_ProgramData, KF_FLAG_DEFAULT, nullptr, &known.value)) || !known.value) fail();
        const std::wstring parent(known.value);
        if (parent.size() < 3 || parent[1] != L':' || parent[2] != L'\\' || parent.back() == L'\\') fail();
        holdDirectory(parent.substr(0, 3));
        // Pin each existing parent component; do not follow a substituted link.
        size_t position = 3;
        while (position < parent.size()) {
            size_t end = parent.find(L'\\', position);
            holdDirectory(parent.substr(0, end));
            if (end == std::wstring::npos) break;
            position = end + 1;
        }
        // CREATE_NEW is not enough if an untrusted principal can remove its
        // parent entry before the stage handle is obtained.
        checkParentSecurity(handles_.back());
        LocalDescriptor descriptor;
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
            L"O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)S:(ML;OICI;NW;;;HI)", SDDL_REVISION_1, &descriptor.value, nullptr)) fail();
        SECURITY_ATTRIBUTES attributes{sizeof attributes, descriptor.value, FALSE};
        for (unsigned attempt = 0; attempt < 64; ++attempt) {
            const std::wstring candidate = parent + L"\\PegasusSetup-" +
                std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(GetTickCount64()) + L"-" + std::to_wstring(attempt);
            if (candidate.size() > 200) fail();
            // Retain the exact creation coordinate before calling the OS, so
            // an admission failure can report a possible retained directory.
            path_ = candidate;
            if (CreateDirectoryW(candidate.c_str(), &attributes)) {
                stageCreated = true;
                holdDirectory(candidate, true);
                FILE_ID_INFO createdIdentity{};
                if (!GetFileInformationByHandleEx(handles_.back(), FileIdInfo, &createdIdentity, sizeof createdIdentity)) fail();
                checkStageSecurity(handles_.back());
                return;
            }
            path_.clear();
            if (GetLastError() != ERROR_ALREADY_EXISTS) break;
        }
        fail();
    } catch (...) {
        if (stageCreated) {
            // A failed admission does not authorize path-based cleanup of an
            // object whose identity/security checks may not have completed.
            OutputDebugStringW(L"Pegasus bootstrap: unadmitted stage may remain at ");
            OutputDebugStringW(path_.c_str());
            OutputDebugStringW(L"\n");
            std::fwprintf(stderr, L"Bootstrap admission failed; a temporary stage may remain at %ls.\n", path_.c_str());
        }
        for (auto it = handles_.rbegin(); it != handles_.rend(); ++it) CloseHandle(*it);
        handles_.clear();
        throw;
    }
}

ProtectedStage::~ProtectedStage() {
    if (cleanupAllowed_ && !cleaned_ && !path_.empty() && !cleanup())
        OutputDebugStringW(L"Pegasus bootstrap: protected stage cleanup remains pending.\n");
    for (auto it = handles_.rbegin(); it != handles_.rend(); ++it) CloseHandle(*it);
}

namespace {
bool clearOwnedDirectory(const std::wstring& path) {
    if (path.size() > 238) return false;
    WIN32_FIND_DATAW entry{};
    HANDLE scan = FindFirstFileW((path + L"\\*").c_str(), &entry);
    if (scan == INVALID_HANDLE_VALUE) return GetLastError() == ERROR_FILE_NOT_FOUND;
    bool ok = true;
    do {
        if (wcscmp(entry.cFileName, L".") == 0 || wcscmp(entry.cFileName, L"..") == 0) continue;
        const std::wstring child = path + L"\\" + entry.cFileName;
        if (child.size() > 240) { ok = false; break; }
        const bool directory = (entry.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
        HANDLE held = CreateFileW(child.c_str(), DELETE | FILE_READ_ATTRIBUTES | (directory ? FILE_LIST_DIRECTORY : 0),
            FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING,
            FILE_FLAG_OPEN_REPARSE_POINT | (directory ? FILE_FLAG_BACKUP_SEMANTICS : 0), nullptr);
        if (held == INVALID_HANDLE_VALUE) { ok = false; break; }
        FILE_ATTRIBUTE_TAG_INFO attributes{};
        if (!GetFileInformationByHandleEx(held, FileAttributeTagInfo, &attributes, sizeof attributes) ||
            (attributes.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) ||
            ((attributes.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0) != directory ||
            (directory && !clearOwnedDirectory(child))) {
            CloseHandle(held); ok = false; break;
        }
        FILE_DISPOSITION_INFO disposition{TRUE};
        if (!SetFileInformationByHandle(held, FileDispositionInfo, &disposition, sizeof disposition)) ok = false;
        CloseHandle(held);
        if (!ok) break;
    } while (FindNextFileW(scan, &entry));
    if (ok && GetLastError() != ERROR_NO_MORE_FILES) ok = false;
    FindClose(scan);
    return ok;
}
}

bool ProtectedStage::cleanup() noexcept {
    if (!cleanupAllowed_ || path_.empty() || handles_.empty()) return false;
    try {
        if (!clearOwnedDirectory(path_)) return false;
        FILE_DISPOSITION_INFO disposition{TRUE};
        if (!SetFileInformationByHandle(handles_.back(), FileDispositionInfo, &disposition, sizeof disposition)) return false;
        cleaned_ = true;
        return true;
    } catch (...) { return false; }
}
