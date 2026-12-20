#include "ChildLaunch.h"
#include <cstdint>
#include <cwchar>
#include <stdexcept>
#include <vector>

namespace {
[[noreturn]] void fail() { throw std::runtime_error("bootstrap child launch failed"); }
struct CloseHandleOnExit { HANDLE h{}; ~CloseHandleOnExit() { if (h && h != INVALID_HANDLE_VALUE) CloseHandle(h); } };
struct AttributeList {
    std::vector<unsigned char> storage;
    LPPROC_THREAD_ATTRIBUTE_LIST value{};
    ~AttributeList() { if (value) DeleteProcThreadAttributeList(value); }
};

// Windows argv quoting, including backslashes immediately preceding quotes.
std::wstring quote(const std::wstring& input) {
    std::wstring output = L"\"";
    size_t slashes = 0;
    for (wchar_t c : input) {
        if (c == L'\\') { ++slashes; continue; }
        if (c == L'\"') { output.append(slashes * 2 + 1, L'\\'); output.push_back(c); }
        else { output.append(slashes, L'\\'); output.push_back(c); }
        slashes = 0;
    }
    output.append(slashes * 2, L'\\');
    output.push_back(L'\"');
    return output;
}
void addEnvironment(std::vector<wchar_t>& env, const std::wstring& key, const std::wstring& value) {
    env.insert(env.end(), key.begin(), key.end()); env.push_back(L'=');
    env.insert(env.end(), value.begin(), value.end()); env.push_back(L'\0');
}
}

HANDLE LaunchManagedVerifier(const ProtectedStage& stage, const std::vector<std::wstring>& arguments) {
    if (arguments.size() > 64) fail();
    const std::wstring application = stage.path() + L"\\managed-verifier.exe";
    if (application.size() > 240) fail();
    CloseHandleOnExit parent, directory;
    if (!DuplicateHandle(GetCurrentProcess(), GetCurrentProcess(), GetCurrentProcess(), &parent.h,
            PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, TRUE, 0) ||
        !DuplicateHandle(GetCurrentProcess(), stage.directory(), GetCurrentProcess(), &directory.h,
            FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES | READ_CONTROL, TRUE, 0)) fail();

    std::wstring command = quote(application);
    for (const auto& arg : arguments) {
        if (arg.find(L'\0') != std::wstring::npos || arg.find_first_of(L"\r\n") != std::wstring::npos) fail();
        // The caller cannot supply or shadow the handle selectors we append.
        constexpr wchar_t reserved[] = L"--bootstrap-";
        if (arg.size() >= (sizeof reserved / sizeof *reserved) - 1 &&
            _wcsnicmp(arg.c_str(), reserved, (sizeof reserved / sizeof *reserved) - 1) == 0) fail();
        command += L" " + quote(arg);
        if (command.size() > 24000) fail();
    }
    command += L" --bootstrap-parent-handle " + std::to_wstring(reinterpret_cast<std::uintptr_t>(parent.h));
    command += L" --bootstrap-stage-handle " + std::to_wstring(reinterpret_cast<std::uintptr_t>(directory.h));
    if (command.size() > 25000) fail();

    std::vector<wchar_t> windows(32768);
    UINT length = GetWindowsDirectoryW(windows.data(), static_cast<UINT>(windows.size()));
    if (!length || length >= windows.size()) fail();
    const std::wstring win(windows.data(), length);
    if (win.size() < 3 || !((win[0] >= L'A' && win[0] <= L'Z') ||
        (win[0] >= L'a' && win[0] <= L'z')) || win[1] != L':' || win[2] != L'\\') fail();
    // Reconstruct a minimal environment; never copy inherited DOTNET_*, COR_*,
    // COMPLUS_*, profiler, startup-hook or search-path configuration.
    std::vector<wchar_t> environment;
    addEnvironment(environment, L"DOTNET_BUNDLE_EXTRACT_BASE_DIR", stage.path());
    addEnvironment(environment, L"DOTNET_EnableDiagnostics", L"0");
    addEnvironment(environment, L"PATH", win + L"\\System32");
    // Windows resolves ProgramData through the system drive in its normal
    // known-folder configuration. Derive it without inheriting caller input.
    addEnvironment(environment, L"SystemDrive", win.substr(0, 2));
    addEnvironment(environment, L"SystemRoot", win);
    addEnvironment(environment, L"TEMP", stage.path());
    addEnvironment(environment, L"TMP", stage.path());
    addEnvironment(environment, L"WINDIR", win);
    environment.push_back(L'\0');

    SIZE_T size = 0;
    InitializeProcThreadAttributeList(nullptr, 1, 0, &size);
    if (!size || size > 1024 * 1024) fail();
    AttributeList attributes;
    attributes.storage.resize(size);
    auto* list = reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(attributes.storage.data());
    if (!InitializeProcThreadAttributeList(list, 1, 0, &size)) fail();
    attributes.value = list;
    HANDLE handles[] = { parent.h, directory.h };
    if (!UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handles, sizeof handles, nullptr, nullptr)) fail();
    STARTUPINFOEXW startup{};
    startup.StartupInfo.cb = sizeof startup;
    startup.lpAttributeList = list;
    PROCESS_INFORMATION process{};
    std::vector<wchar_t> mutableCommand(command.begin(), command.end());
    mutableCommand.push_back(L'\0');
    if (!CreateProcessW(application.c_str(), mutableCommand.data(), nullptr, nullptr, TRUE,
        EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT, environment.data(),
        stage.path().c_str(), &startup.StartupInfo, &process)) fail();
    CloseHandle(process.hThread);
    return process.hProcess;
}
