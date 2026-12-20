#include "GuardFrame.h"
#include "ProtectedStage.h"
#include "ResourceFile.h"
#include "PegasusGuardIdentity.generated.h"
static_assert(PegasusGuardIdentity::Role == 2, "This source adaptation admits Cerebral only.");
#include <windows.h>
#include <shellapi.h>
#include <winternl.h>
#include <cstddef>
#include <algorithm>
#include <cstring>
#include <memory>
#include <stdexcept>
#include <string>
#include <vector>

namespace {
struct NsisStack { NsisStack* next; wchar_t text[1]; };
// First members of the stable NSIS v1 extra_parameters / exec_flags ABI.
struct NsisExecFlagsPrefix { int autoclose, allUserVar, execError; };
struct NsisExtraPrefix { NsisExecFlagsPrefix* flags; };
struct CloseHandleOnExit { HANDLE h{}; ~CloseHandleOnExit() { if (h && h != INVALID_HANDLE_VALUE) CloseHandle(h); } };
struct LocalFreeOnExit { void* p{}; ~LocalFreeOnExit() { if (p) LocalFree(p); } };
[[noreturn]] void refuse() { throw std::runtime_error("private installer admission refused"); }

bool push(NsisStack** stack, int size, const std::wstring& value) {
    if (!stack || size < 1 || size > 8192 || value.size() >= static_cast<size_t>(size)) return false;
    auto bytes = offsetof(NsisStack, text) + static_cast<size_t>(size) * sizeof(wchar_t);
    auto* node = static_cast<NsisStack*>(GlobalAlloc(GPTR, bytes));
    if (!node) return false;
    node->next = *stack;
    std::copy(value.begin(), value.end(), node->text);
    node->text[value.size()] = L'\0';
    *stack = node;
    return true;
}

std::wstring pipeName() {
    const wchar_t* raw = GetCommandLineW();
    if (!raw || wcslen(raw) > 25000) refuse();
    int count = 0;
    LPWSTR* argv = CommandLineToArgvW(raw, &count);
    if (!argv || count < 1 || count > 128) { if (argv) LocalFree(argv); refuse(); }
    LocalFreeOnExit release{argv};
    const std::wstring key = L"/PEGASUS_BOOTSTRAP_PIPE=";
    const std::wstring prefix = L"Pegasus.Installer.Bootstrap.v1.";
    std::wstring selected;
    for (int i = 1; i < count; ++i) {
        std::wstring arg(argv[i]);
        if (arg.size() >= 3 && _wcsnicmp(arg.c_str(), L"/D=", 3) == 0) break;
        if (arg.size() >= key.size() && _wcsnicmp(arg.c_str(), key.c_str(), key.size()) == 0) {
            if (!selected.empty() || arg.compare(0, key.size(), key) != 0) refuse();
            selected = arg.substr(key.size());
        }
    }
    if (selected.size() != prefix.size() + 32 || selected.compare(0, prefix.size(), prefix) != 0) refuse();
    for (size_t i = prefix.size(); i < selected.size(); ++i)
        if (!((selected[i] >= L'0' && selected[i] <= L'9') || (selected[i] >= L'a' && selected[i] <= L'f'))) refuse();
    return L"\\\\.\\pipe\\" + selected;
}

DWORD processParentPid(HANDLE process) {
    using Query = NTSTATUS (NTAPI*)(HANDLE, PROCESSINFOCLASS, PVOID, ULONG, PULONG);
    auto module = GetModuleHandleW(L"ntdll.dll");
    auto query = module ? reinterpret_cast<Query>(GetProcAddress(module, "NtQueryInformationProcess")) : nullptr;
    if (!query) refuse();
    PROCESS_BASIC_INFORMATION basic{};
    if (query(process, ProcessBasicInformation, &basic, sizeof basic, nullptr) < 0) refuse();
    const auto pid = reinterpret_cast<ULONG_PTR>(basic.Reserved3);
    if (!pid || pid > MAXDWORD) refuse();
    return static_cast<DWORD>(pid);
}
DWORD parentPid() { return processParentPid(GetCurrentProcess()); }

std::uint64_t creation(HANDLE process) {
    FILETIME start{}, exit{}, kernel{}, user{};
    if (!GetProcessTimes(process, &start, &exit, &kernel, &user)) refuse();
    return (static_cast<std::uint64_t>(start.dwHighDateTime) << 32) | start.dwLowDateTime;
}

void sameElevatedToken(HANDLE parent) {
    CloseHandleOnExit a, b;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &a.h) || !OpenProcessToken(parent, TOKEN_QUERY, &b.h)) refuse();
    DWORD bytesA = 0, bytesB = 0;
    GetTokenInformation(a.h, TokenUser, nullptr, 0, &bytesA);
    GetTokenInformation(b.h, TokenUser, nullptr, 0, &bytesB);
    if (!bytesA || !bytesB || bytesA > 65536 || bytesB > 65536) refuse();
    std::vector<unsigned char> userA(bytesA), userB(bytesB);
    TOKEN_ELEVATION elevationA{}, elevationB{}; DWORD n = 0;
    if (!GetTokenInformation(a.h, TokenUser, userA.data(), bytesA, &bytesA) ||
        !GetTokenInformation(b.h, TokenUser, userB.data(), bytesB, &bytesB) ||
        !EqualSid(reinterpret_cast<TOKEN_USER*>(userA.data())->User.Sid, reinterpret_cast<TOKEN_USER*>(userB.data())->User.Sid) ||
        !GetTokenInformation(a.h, TokenElevation, &elevationA, sizeof elevationA, &n) ||
        !GetTokenInformation(b.h, TokenElevation, &elevationB, sizeof elevationB, &n) ||
        !elevationA.TokenIsElevated || !elevationB.TokenIsElevated) refuse();
    DWORD sessionA = 0, sessionB = 0;
    if (!ProcessIdToSessionId(GetCurrentProcessId(), &sessionA) || !ProcessIdToSessionId(GetProcessId(parent), &sessionB) || sessionA != sessionB) refuse();
}

std::wstring finalPath(HANDLE h) {
    std::vector<wchar_t> data(32768);
    DWORD n = GetFinalPathNameByHandleW(h, data.data(), static_cast<DWORD>(data.size()), FILE_NAME_NORMALIZED | VOLUME_NAME_DOS);
    if (!n || n >= data.size()) refuse();
    return std::wstring(data.data(), n);
}

struct ParentCustody {
    CloseHandleOnExit stage, file;
    std::vector<HANDLE> ancestors;
    ~ParentCustody() { for (auto it=ancestors.rbegin(); it!=ancestors.rend(); ++it) CloseHandle(*it); }
    void retainUntilProcessExit() noexcept {
        // NSIS may unload the plugin; the kernel must keep these handles until
        // the process exits, independently of the managed verifier's lifetime.
        stage.h = nullptr; file.h = nullptr; ancestors.clear();
    }
};

void pinStageAncestors(ParentCustody& custody, const std::wstring& stagePath) {
    if (stagePath.size() < 4 || stagePath[1] != L':' || stagePath[2] != L'\\') refuse();
    auto pin = [&](const std::wstring& path) {
        HANDLE h = CreateFileW(path.c_str(), FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES | READ_CONTROL,
            FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        if (h == INVALID_HANDLE_VALUE) refuse();
        FILE_ATTRIBUTE_TAG_INFO attributes{}; FILE_ID_INFO identity{};
        if (!GetFileInformationByHandleEx(h, FileAttributeTagInfo, &attributes, sizeof attributes) ||
            !(attributes.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) || (attributes.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) ||
            !GetFileInformationByHandleEx(h, FileIdInfo, &identity, sizeof identity)) { CloseHandle(h); refuse(); }
        const std::wstring expected = L"\\\\?\\" + path;
        if (CompareStringOrdinal(expected.c_str(), -1, finalPath(h).c_str(), -1, TRUE) != CSTR_EQUAL) { CloseHandle(h); refuse(); }
        try { custody.ancestors.push_back(h); } catch (...) { CloseHandle(h); throw; }
    };
    pin(stagePath.substr(0, 3));
    size_t position = 3;
    while (position < stagePath.size()) {
        const size_t separator = stagePath.find(L'\\', position);
        if (separator == std::wstring::npos) break; // stage itself is checked separately
        pin(stagePath.substr(0, separator));
        position = separator + 1;
    }
}

std::unique_ptr<ParentCustody> admitParentImage(HANDLE parent) {
    std::vector<wchar_t> image(32768); DWORD chars = static_cast<DWORD>(image.size());
    if (!QueryFullProcessImageNameW(parent, 0, image.data(), &chars) || chars == 0 || chars > 240) refuse();
    const std::wstring path(image.data(), chars);
    const auto separator = path.find_last_of(L'\\');
    if (separator == std::wstring::npos || _wcsicmp(path.c_str() + separator + 1, L"managed-verifier.exe") != 0) refuse();
    const std::wstring parentPath = path.substr(0, separator);
    auto custody = std::make_unique<ParentCustody>();
    pinStageAncestors(*custody, parentPath);
    custody->stage.h = CreateFileW(parentPath.c_str(), FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES | READ_CONTROL,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
        FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    if (custody->stage.h == INVALID_HANDLE_VALUE) refuse();
    FILE_ATTRIBUTE_TAG_INFO stageAttributes{};
    if (!GetFileInformationByHandleEx(custody->stage.h, FileAttributeTagInfo, &stageAttributes, sizeof stageAttributes) ||
        !(stageAttributes.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) || (stageAttributes.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT)) refuse();
    VerifyProtectedStageHandle(custody->stage.h);
    custody->file.h = CreateFileW(path.c_str(), GENERIC_READ | FILE_READ_ATTRIBUTES, FILE_SHARE_READ,
        nullptr, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    if (custody->file.h == INVALID_HANDLE_VALUE) refuse();
    FILE_ATTRIBUTE_TAG_INFO fileAttributes{};
    if (!GetFileInformationByHandleEx(custody->file.h, FileAttributeTagInfo, &fileAttributes, sizeof fileAttributes) ||
        (fileAttributes.FileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT))) refuse();
    const std::wstring expected = finalPath(custody->stage.h) + L"\\managed-verifier.exe";
    const std::wstring observed = finalPath(custody->file.h);
    if (CompareStringOrdinal(expected.c_str(), -1, observed.c_str(), -1, TRUE) != CSTR_EQUAL) refuse();
    VerifyPinnedFile(custody->file.h, PegasusGuardIdentity::ManagedLength, PegasusGuardIdentity::ManagedSha256);
    // This handle proves custody of the opened file, not that its bytes are an
    // independently attested copy of the already-mapped parent image section.
    return custody;
}

struct PendingRead {
    OVERLAPPED operation{};
    std::array<unsigned char, 1024> bytes{};
    PendingRead() { operation.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr); if (!operation.hEvent) refuse(); }
    ~PendingRead() { if (operation.hEvent) CloseHandle(operation.hEvent); }
};

void readExact(HANDLE pipe, unsigned char* destination, size_t needed, ULONGLONG deadline) {
    size_t offset = 0;
    while (offset < needed) {
        if (GetTickCount64() >= deadline) refuse();
        auto pending = std::make_unique<PendingRead>();
        DWORD received = 0;
        const DWORD request = static_cast<DWORD>((std::min)(needed - offset, pending->bytes.size()));
        BOOL immediate = ReadFile(pipe, pending->bytes.data(), request, nullptr, &pending->operation);
        DWORD error = immediate ? ERROR_SUCCESS : GetLastError();
        if (!immediate && error != ERROR_IO_PENDING && error != ERROR_MORE_DATA) refuse();
        if (!immediate && error == ERROR_IO_PENDING) {
            ULONGLONG now = GetTickCount64();
            DWORD remaining = now >= deadline ? 0 : static_cast<DWORD>(deadline - now);
            if (WaitForSingleObject(pending->operation.hEvent, remaining) != WAIT_OBJECT_0) {
                CancelIoEx(pipe, &pending->operation);
                if (WaitForSingleObject(pending->operation.hEvent, 1000) != WAIT_OBJECT_0) {
                    // I/O cancellation is uncertain. Keep its buffer/event alive
                    // until process exit rather than release in-flight memory.
                    (void)pending.release();
                }
                refuse();
            }
        }
        if (!GetOverlappedResult(pipe, &pending->operation, &received, FALSE) && GetLastError() != ERROR_MORE_DATA) refuse();
        if (!received || received > request) refuse();
        std::copy_n(pending->bytes.data(), received, destination + offset);
        offset += received;
    }
}

template<size_t N>
void writeFrame(HANDLE pipe, const std::array<unsigned char, N>& bytes, ULONGLONG deadline) {
    static_assert(N <= 1024);
    if (GetTickCount64() >= deadline) refuse();
    auto pending = std::make_unique<PendingRead>();
    std::copy(bytes.begin(), bytes.end(), pending->bytes.begin());
    BOOL immediate = WriteFile(pipe, pending->bytes.data(), static_cast<DWORD>(bytes.size()), nullptr, &pending->operation);
    DWORD error = immediate ? ERROR_SUCCESS : GetLastError();
    if (!immediate && error != ERROR_IO_PENDING) refuse();
    if (!immediate) {
        ULONGLONG now = GetTickCount64();
        DWORD remaining = now >= deadline ? 0 : static_cast<DWORD>(deadline - now);
        if (WaitForSingleObject(pending->operation.hEvent, remaining) != WAIT_OBJECT_0) {
            CancelIoEx(pipe, &pending->operation);
            if (WaitForSingleObject(pending->operation.hEvent, 1000) != WAIT_OBJECT_0) (void)pending.release();
            refuse();
        }
    }
    DWORD sent = 0;
    if (!GetOverlappedResult(pipe, &pending->operation, &sent, FALSE) || sent != bytes.size()) refuse();
}

bool same(const std::wstring& a, const std::wstring& b) {
    return CompareStringOrdinal(a.c_str(), -1, b.c_str(), -1, TRUE) == CSTR_EQUAL;
}

bool within(const std::wstring& candidate, const std::wstring& root) {
    if (candidate.size() < root.size() || CompareStringOrdinal(candidate.c_str(), static_cast<int>(root.size()),
        root.c_str(), static_cast<int>(root.size()), TRUE) != CSTR_EQUAL) return false;
    return candidate.size() == root.size() || root.back() == L'\\' || candidate[root.size()] == L'\\';
}

void validateCustody(const std::vector<std::uintptr_t>& handles, const std::wstring& root, HANDLE stage) {
    const std::wstring expectedRoot = root.size() >= 2 && root[0] == L'\\' && root[1] == L'\\'
        ? L"\\\\?\\UNC\\" + root.substr(2) : L"\\\\?\\" + root;
    const std::wstring expectedStage = finalPath(stage);
    FILE_ID_INFO expectedStageId{};
    if (!GetFileInformationByHandleEx(stage, FileIdInfo, &expectedStageId, sizeof expectedStageId)) refuse();
    bool rootDirectoryHeld = false, stageDirectoryHeld = false;
    for (auto value : handles) {
        HANDLE h = reinterpret_cast<HANDLE>(value);
        if (GetFileType(h) != FILE_TYPE_DISK) refuse();
        FILE_ATTRIBUTE_TAG_INFO attributes{}; FILE_ID_INFO identity{};
        if (!GetFileInformationByHandleEx(h, FileAttributeTagInfo, &attributes, sizeof attributes) ||
            (attributes.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) ||
            !GetFileInformationByHandleEx(h, FileIdInfo, &identity, sizeof identity)) refuse();
        const std::wstring path = finalPath(h);
        if (!within(path, expectedRoot) && !within(expectedRoot, path) && !within(path, expectedStage)) refuse();
        if (same(path, expectedRoot) && (attributes.FileAttributes & FILE_ATTRIBUTE_DIRECTORY)) rootDirectoryHeld = true;
        if (same(path, expectedStage) && (attributes.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) &&
            identity.VolumeSerialNumber == expectedStageId.VolumeSerialNumber &&
            std::memcmp(&identity.FileId, &expectedStageId.FileId, sizeof identity.FileId) == 0) stageDirectoryHeld = true;
    }
    if (!rootDirectoryHeld || !stageDirectoryHeld) refuse();
}

void requireEof(HANDLE pipe, ULONGLONG deadline) {
    if (GetTickCount64() >= deadline) refuse();
    auto pending = std::make_unique<PendingRead>();
    BOOL immediate = ReadFile(pipe, pending->bytes.data(), 1, nullptr, &pending->operation);
    DWORD error = immediate ? ERROR_SUCCESS : GetLastError();
    if (!immediate && error == ERROR_BROKEN_PIPE) return;
    if (!immediate && error != ERROR_IO_PENDING) refuse();
    if (!immediate) {
        ULONGLONG now = GetTickCount64();
        DWORD remaining = now >= deadline ? 0 : static_cast<DWORD>(deadline - now);
        if (WaitForSingleObject(pending->operation.hEvent, remaining) != WAIT_OBJECT_0) {
            CancelIoEx(pipe, &pending->operation);
            if (WaitForSingleObject(pending->operation.hEvent, 1000) != WAIT_OBJECT_0) (void)pending.release();
            refuse();
        }
    }
    DWORD received = 0;
    if (!GetOverlappedResult(pipe, &pending->operation, &received, FALSE)) {
        if (GetLastError() == ERROR_BROKEN_PIPE) return;
        refuse();
    }
    if (received != 0) refuse();
}

struct AdmittedSession {
    CloseHandleOnExit parent;
    DWORD parentId{};
    std::uint64_t parentStart{}, innerStart{};
    std::wstring pipe;
};
std::unique_ptr<AdmittedSession> admittedSession;
SRWLOCK sessionLock = SRWLOCK_INIT;
struct SessionLock {
    SessionLock() { AcquireSRWLockExclusive(&sessionLock); }
    ~SessionLock() { ReleaseSRWLockExclusive(&sessionLock); }
};

std::wstring admit() {
    if (admittedSession) refuse();
    const DWORD expectedParent = parentPid();
    CloseHandleOnExit parent{OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, FALSE, expectedParent)};
    if (!parent.h || WaitForSingleObject(parent.h, 0) != WAIT_TIMEOUT) refuse();
    const auto parentStart = creation(parent.h);
    const auto innerStart = creation(GetCurrentProcess());
    sameElevatedToken(parent.h);
    auto custody = admitParentImage(parent.h);
    const auto name = pipeName();
    CloseHandleOnExit pipe{CreateFileW(name.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
        FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr)};
    if (pipe.h == INVALID_HANDLE_VALUE) refuse();
    ULONG serverPid = 0;
    if (!GetNamedPipeServerProcessId(pipe.h, &serverPid) || serverPid != expectedParent) refuse();
    std::array<unsigned char, 1024> data{};
    const auto deadline = GetTickCount64() + 30000;
    writeFrame(pipe.h, EncodeGuardReadiness(PegasusGuardIdentity::Role, GetCurrentProcessId(), innerStart), deadline);
    readExact(pipe.h, data.data(), 72, deadline);
    const std::uint32_t total = static_cast<std::uint32_t>(data[8]) |
        (static_cast<std::uint32_t>(data[9]) << 8) | (static_cast<std::uint32_t>(data[10]) << 16) |
        (static_cast<std::uint32_t>(data[11]) << 24);
    if (total < 74 || total > data.size()) refuse();
    readExact(pipe.h, data.data() + 72, total - 72, deadline);
    auto frame = ParseGuardFrame(data.data(), total, PegasusGuardIdentity::Role);
    if (frame.innerPid != GetCurrentProcessId() || frame.innerCreated != innerStart ||
        frame.managedPid != expectedParent || frame.managedCreated != parentStart ||
        WaitForSingleObject(parent.h, 0) != WAIT_TIMEOUT || creation(parent.h) != parentStart) refuse();
    std::array<unsigned char, 16> custodyHeader{};
    readExact(pipe.h, custodyHeader.data(), custodyHeader.size(), deadline);
    const std::uint32_t custodyTotal = static_cast<std::uint32_t>(custodyHeader[12]) |
        (static_cast<std::uint32_t>(custodyHeader[13]) << 8) | (static_cast<std::uint32_t>(custodyHeader[14]) << 16) |
        (static_cast<std::uint32_t>(custodyHeader[15]) << 24);
    if (custodyTotal < 24 || custodyTotal > 512u * 1024u) refuse();
    std::vector<unsigned char> custodyBytes(custodyTotal);
    std::copy(custodyHeader.begin(), custodyHeader.end(), custodyBytes.begin());
    readExact(pipe.h, custodyBytes.data() + 16, custodyTotal - 16, deadline);
    auto childHandles = ParseGuardCustody(custodyBytes.data(), custodyBytes.size());
    validateCustody(childHandles, frame.kitRoot, custody->stage.h);
    requireEof(pipe.h, deadline);
    if (WaitForSingleObject(parent.h, 0) != WAIT_TIMEOUT || creation(parent.h) != parentStart) refuse();
    auto session = std::make_unique<AdmittedSession>();
    session->parent.h = parent.h;
    parent.h = nullptr;
    session->parentId = expectedParent;
    session->parentStart = parentStart;
    session->innerStart = innerStart;
    session->pipe = name;
    custody->retainUntilProcessExit();
    // The duplicated numeric handles are deliberately not closed. They belong
    // to this NSIS process and the OS releases them on process exit, preserving
    // the admitted package even if the managed verifier dies after handoff.
    admittedSession = std::move(session);
    return frame.kitRoot;
}

}

// Unicode x86 NSIS ABI; no stack arguments are consumed. The one pushed value
// is empty on every refusal. This executes only after the plugin was loaded,
// so separate pre-load MIC and stage custody qualification remains mandatory.
extern "C" __declspec(dllexport) void Admit(HWND, int stringSize, wchar_t*, NsisStack** stack, NsisExtraPrefix* extra) {
    SessionLock lock;
    const bool hadSession = admittedSession != nullptr;
    std::wstring result;
    try {
        if (!SetDllDirectoryW(L"") || !SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)) refuse();
        result = admit();
    } catch (...) { if (!hadSession) admittedSession.reset(); result.clear(); }
    if (!push(stack, stringSize, result)) {
        if (!hadSession) admittedSession.reset();
        if (extra && extra->flags) ++extra->flags->execError;
    }
}

