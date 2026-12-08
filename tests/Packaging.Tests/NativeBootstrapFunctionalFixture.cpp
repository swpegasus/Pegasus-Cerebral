#include "ProtectedStage.h"
#include <windows.h>
#include <cwchar>
#include <cstdint>
#include <cstring>
#include <stdexcept>
#include <string>
#include <vector>

// All modes are test-only images. The Outer mode links the unchanged production
// entry/resource/launch sources; this file substitutes ONLY ProtectedStage.
namespace {
constexpr wchar_t rootPrefix[] = L"C:\\CodexProjects\\Pegasus Cerebral\\build\\NativeBootstrapFunctionalS2\\run-";
std::wstring fixtureRunRoot(const std::wstring& candidate) {
    const size_t prefix = (sizeof rootPrefix / sizeof *rootPrefix) - 1;
    if (candidate.size() != prefix + 32 || _wcsnicmp(candidate.c_str(), rootPrefix, prefix) != 0)
        throw std::runtime_error("wrong fixed fixture root");
    for (size_t i = prefix; i < candidate.size(); ++i)
        if (!((candidate[i] >= L'0' && candidate[i] <= L'9') ||
              (candidate[i] >= L'a' && candidate[i] <= L'f')))
            throw std::runtime_error("wrong fixed fixture leaf");
    const DWORD attributes = GetFileAttributesW(candidate.c_str());
    if (attributes == INVALID_FILE_ATTRIBUTES || !(attributes & FILE_ATTRIBUTE_DIRECTORY) ||
        (attributes & FILE_ATTRIBUTE_REPARSE_POINT)) throw std::runtime_error("fixture root unavailable");
    return candidate;
}
std::wstring fixtureScenarioRoot(const std::wstring& candidate) {
    const size_t slash = candidate.find_last_of(L'\\');
    if (slash == std::wstring::npos) throw std::runtime_error("scenario has no owned parent");
    const std::wstring architecture = candidate.substr(0, slash);
    const size_t architectureSlash = architecture.find_last_of(L'\\');
    if (architectureSlash == std::wstring::npos) throw std::runtime_error("scenario has no fixed architecture");
    fixtureRunRoot(architecture.substr(0, architectureSlash));
    const auto architectureName = architecture.substr(architectureSlash + 1);
    if (architectureName != L"x64" && architectureName != L"Win32")
        throw std::runtime_error("scenario architecture is not fixed");
    const DWORD architectureAttributes = GetFileAttributesW(architecture.c_str());
    if (architectureAttributes == INVALID_FILE_ATTRIBUTES || !(architectureAttributes & FILE_ATTRIBUTE_DIRECTORY) ||
        (architectureAttributes & FILE_ATTRIBUTE_REPARSE_POINT)) throw std::runtime_error("architecture directory unavailable");
    const std::wstring name = candidate.substr(slash + 1);
    constexpr const wchar_t* names[] = { L"success", L"nonzero", L"crash", L"missing101", L"missing102", L"missing103",
        L"length101", L"length102", L"length103", L"digest101", L"digest102", L"digest103" };
    bool selected = false;
    for (const auto* expected : names) if (name == expected) selected = true;
    if (!selected) throw std::runtime_error("scenario mode is not fixed");
    const DWORD attributes = GetFileAttributesW(candidate.c_str());
    if (attributes == INVALID_FILE_ATTRIBUTES || !(attributes & FILE_ATTRIBUTE_DIRECTORY) ||
        (attributes & FILE_ATTRIBUTE_REPARSE_POINT)) throw std::runtime_error("scenario directory unavailable");
    return candidate;
}
std::wstring rootFromEnvironment() {
    wchar_t value[512]{};
    const DWORD length = GetEnvironmentVariableW(L"PEGASUS_TEST_STAGE_ROOT", value, 512);
    if (!length || length >= 512) throw std::runtime_error("fixed fixture root missing");
    return fixtureScenarioRoot(std::wstring(value, length));
}
void writeReceipt(const std::wstring& path, const std::wstring& text) {
    const int count = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text.c_str(),
        static_cast<int>(text.size()), nullptr, 0, nullptr, nullptr);
    if (count <= 0 || count > 16384) throw std::runtime_error("receipt encoding failed");
    std::string bytes(static_cast<size_t>(count), '\0');
    if (WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text.c_str(),
        static_cast<int>(text.size()), bytes.data(), count, nullptr, nullptr) != count)
        throw std::runtime_error("receipt changed during encoding");
    HANDLE file = CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) throw std::runtime_error("receipt collision or unavailable parent");
    DWORD written = 0;
    const bool okay = WriteFile(file, bytes.data(), static_cast<DWORD>(bytes.size()), &written, nullptr) &&
        written == bytes.size() && FlushFileBuffers(file);
    const bool closed = CloseHandle(file);
    if (!okay || !closed) throw std::runtime_error("receipt write or close failed");
}
struct ControlRecord {
    std::uint32_t magic;
    std::uint32_t outerPid;
    std::uint64_t outerBirth;
    FILE_ID_INFO stage;
};
static_assert(sizeof(ControlRecord) == 40);
constexpr std::uint32_t controlMagic = 0x50474631;
std::uint64_t birthValue(const FILETIME& time) {
    return (static_cast<std::uint64_t>(time.dwHighDateTime) << 32) | time.dwLowDateTime;
}
std::uint64_t processBirth(HANDLE process) {
    FILETIME created{}, exited{}, kernel{}, user{};
    if (!GetProcessTimes(process, &created, &exited, &kernel, &user))
        throw std::runtime_error("process birth is unavailable");
    return birthValue(created);
}
FILE_ID_INFO directoryId(HANDLE directory) {
    FILE_ID_INFO value{};
    if (!GetFileInformationByHandleEx(directory, FileIdInfo, &value, sizeof value))
        throw std::runtime_error("stage file identity is unavailable");
    return value;
}
bool sameDirectory(const FILE_ID_INFO& left, const FILE_ID_INFO& right) {
    return left.VolumeSerialNumber == right.VolumeSerialNumber &&
        std::memcmp(&left.FileId, &right.FileId, sizeof left.FileId) == 0;
}
void writeControl(const std::wstring& root, const ControlRecord& record) {
    const auto path = root + L"\\outer-control.bin";
    HANDLE file = CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) throw std::runtime_error("owned outer control collision");
    DWORD written = 0;
    const bool okay = WriteFile(file, &record, sizeof record, &written, nullptr) &&
        written == sizeof record && FlushFileBuffers(file);
    const bool closed = CloseHandle(file) != 0;
    if (!okay || !closed) throw std::runtime_error("owned outer control write failed");
}
ControlRecord readControl(const std::wstring& root) {
    const auto path = root + L"\\outer-control.bin";
    HANDLE file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
        FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    if (file == INVALID_HANDLE_VALUE) throw std::runtime_error("owned outer control is absent");
    ControlRecord record{};
    LARGE_INTEGER size{};
    DWORD received = 0;
    const bool okay = GetFileSizeEx(file, &size) && size.QuadPart == sizeof record &&
        ReadFile(file, &record, sizeof record, &received, nullptr) && received == sizeof record;
    const bool closed = CloseHandle(file) != 0;
    if (!okay || !closed || record.magic != controlMagic)
        throw std::runtime_error("owned outer control differs");
    return record;
}
unsigned long long decimalHandle(const wchar_t* value) {
    if (!value || !*value) throw std::runtime_error("missing inherited handle");
    unsigned long long result = 0;
    for (const wchar_t* p = value; *p; ++p) {
        if (*p < L'0' || *p > L'9' || result > (UINT64_MAX - (*p - L'0')) / 10)
            throw std::runtime_error("nondecimal inherited handle");
        result = result * 10 + static_cast<unsigned>(*p - L'0');
    }
    return result;
}
}

#if defined(PEGASUS_TEST_STAGE_SHIM)
ProtectedStage::ProtectedStage() {
    const std::wstring root = rootFromEnvironment();
    path_ = root + L"\\stage";
    if (!CreateDirectoryW(path_.c_str(), nullptr)) throw std::runtime_error("owned test stage collision");
    HANDLE directory = CreateFileW(path_.c_str(), FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES | READ_CONTROL,
        FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING,
        FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    if (directory == INVALID_HANDLE_VALUE) throw std::runtime_error("owned test stage cannot be held");
    try {
        const ControlRecord record{controlMagic, GetCurrentProcessId(), processBirth(GetCurrentProcess()), directoryId(directory)};
        writeControl(root, record);
        handles_.push_back(directory);
    } catch (...) { CloseHandle(directory); throw; }
}
ProtectedStage::~ProtectedStage() {
    if (cleanupAllowed_ && !cleaned_) cleanup();
    for (auto it = handles_.rbegin(); it != handles_.rend(); ++it) CloseHandle(*it);
}
bool ProtectedStage::cleanup() noexcept {
    if (!cleanupAllowed_ || path_.empty() || handles_.empty()) return false;
    // Test-stage cleanup is intentionally narrow. It proves the entrypoint's
    // call order, not production ACL, label, directory creation or cleanup.
    const std::wstring managed = path_ + L"\\managed-verifier.exe";
    const std::wstring inner = path_ + L"\\inner-installer.exe";
    const bool managedGone = DeleteFileW(managed.c_str()) || GetLastError() == ERROR_FILE_NOT_FOUND;
    const bool innerGone = DeleteFileW(inner.c_str()) || GetLastError() == ERROR_FILE_NOT_FOUND;
    if (!managedGone || !innerGone) return false;
    CloseHandle(handles_.back()); handles_.pop_back();
    cleaned_ = RemoveDirectoryW(path_.c_str()) != 0;
    return cleaned_;
}
#endif

#if defined(PEGASUS_INERT_VERIFIER)
int wmain(int argc, wchar_t** argv) {
    try {
        if (argc != 7 || wcscmp(argv[1], L"--original-command-line") != 0 ||
            wcscmp(argv[3], L"--bootstrap-parent-handle") != 0 ||
            wcscmp(argv[5], L"--bootstrap-stage-handle") != 0 ||
            !wcsstr(argv[2], L"--functional-fixed-case")) return 31;
        HANDLE parent = reinterpret_cast<HANDLE>(static_cast<std::uintptr_t>(decimalHandle(argv[4])));
        HANDLE stage = reinterpret_cast<HANDLE>(static_cast<std::uintptr_t>(decimalHandle(argv[6])));
        const DWORD inheritedPid = GetProcessId(parent);
        if (!inheritedPid) return 32;
        FILE_ATTRIBUTE_TAG_INFO info{};
        if (!GetFileInformationByHandleEx(stage, FileAttributeTagInfo, &info, sizeof info) ||
            !(info.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) ||
            (info.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT)) return 33;
        wchar_t cwd[512]{};
        const DWORD length = GetCurrentDirectoryW(512, cwd);
        if (!length || length >= 512) return 34;
        const std::wstring stagePath(cwd, length);
        if (stagePath.size() < 6 || stagePath.compare(stagePath.size() - 6, 6, L"\\stage") != 0) return 35;
        const std::wstring root = fixtureScenarioRoot(stagePath.substr(0, stagePath.size() - 6));
        if (_wcsicmp(stagePath.c_str(), (root + L"\\stage").c_str()) != 0) return 35;
        const auto control = readControl(root);
        if (control.outerPid != inheritedPid || control.outerBirth != processBirth(parent) ||
            !sameDirectory(control.stage, directoryId(stage))) return 39;
        HANDLE cwdDirectory = CreateFileW(stagePath.c_str(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE,
            nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        if (cwdDirectory == INVALID_HANDLE_VALUE) return 40;
        FILE_ID_INFO cwdId{};
        try { cwdId = directoryId(cwdDirectory); }
        catch (...) { CloseHandle(cwdDirectory); throw; }
        const bool cwdClosed = CloseHandle(cwdDirectory) != 0;
        if (!cwdClosed || !sameDirectory(control.stage, cwdId)) return 45;
        wchar_t diagnostics[8]{};
        if (GetEnvironmentVariableW(L"DOTNET_EnableDiagnostics", diagnostics, 8) != 1 ||
            wcscmp(diagnostics, L"0") != 0 || GetEnvironmentVariableW(L"COR_ENABLE_PROFILING", diagnostics, 8) != 0)
            return 36;
        const std::wstring receipt = root + L"\\child-receipt.txt";
        writeReceipt(receipt, L"original=" + std::wstring(argv[2]) +
            L"\nparentIdentityMatched=1\nstageIdentityMatched=1\ncwdIdentityMatched=1\nenvironmentSentinelsMatched=1\n");
#if defined(PEGASUS_INERT_NONZERO)
        return 7;
#elif defined(PEGASUS_INERT_CRASH)
        SetErrorMode(SEM_NOGPFAULTERRORBOX | SEM_FAILCRITICALERRORS);
        RaiseFailFastException(nullptr, nullptr, 0); // only this inert child
        return 37;
#else
        return 0;
#endif
    } catch (...) { return 38; }
}
#endif

#if defined(PEGASUS_STAGE_REFUSAL)
int wmain(int argc, wchar_t** argv) {
    if (argc != 2) return 41;
    try {
        const std::wstring root = fixtureRunRoot(argv[1]);
        HANDLE directory = CreateFileW(root.c_str(), READ_CONTROL | FILE_READ_ATTRIBUTES,
            FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        if (directory == INVALID_HANDLE_VALUE) return 42;
        bool refused = false;
        try { VerifyProtectedStageHandle(directory); }
        catch (const std::runtime_error&) { refused = true; }
        const bool closed = CloseHandle(directory) != 0;
        return refused && closed ? 0 : 43;
    } catch (...) { return 44; }
}
#endif
