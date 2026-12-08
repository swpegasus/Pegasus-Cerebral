#include "ProtectedStage.h"
#include "ResourceFile.h"
#include "ChildLaunch.h"
#include "BootstrapIdentity.generated.h"
#include <windows.h>
#include <stdexcept>
#include <string>
#include <vector>

namespace {
struct CloseFile { HANDLE h{}; ~CloseFile() { if (h && h != INVALID_HANDLE_VALUE) CloseHandle(h); } };
}

// The resource identity header and .rc are generated together from the same
// admitted payload inputs. The managed verifier separately checks this actual
// parent image and its embedded identity; this entry point is not attestation.
int wmain() {
    try {
        if (!SetDllDirectoryW(L"") || !SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32))
            throw std::runtime_error("DLL search policy unavailable");
        HMODULE self = GetModuleHandleW(nullptr);
        VerifyEmbeddedIdentity(self, PegasusBootstrapIdentity::IdentityLength, PegasusBootstrapIdentity::IdentitySha256);
        const wchar_t* raw = GetCommandLineW();
        if (!raw) throw std::runtime_error("original command line unavailable");
        const std::wstring original(raw);
        if (original.empty() || original.size() > 20000 || original.find_first_of(L"\r\n") != std::wstring::npos)
            throw std::runtime_error("original command line outside admission");
        ProtectedStage stage;
        CloseFile verifier{MaterializePinnedResource(self, 101, stage,
            PegasusBootstrapIdentity::ManagedLength, PegasusBootstrapIdentity::ManagedSha256)};
        CloseFile installer{MaterializePinnedResource(self, 102, stage,
            PegasusBootstrapIdentity::InnerLength, PegasusBootstrapIdentity::InnerSha256)};
        // Forward the bounded original command line as data so the verifier can
        // preserve NSIS's special, final unquoted /D= argument exactly.
        // LaunchManagedVerifier either returns the live process handle, or
        // fails before CreateProcess succeeds; it has no throwing post-launch
        // work. Preserve custody only after that precise dispatch boundary.
        CloseFile child{LaunchManagedVerifier(stage, { L"--original-command-line", original })};
        stage.preserveForChild();
        // A failed wait does not prove the child exited. Keep stage and file
        // custody alive and repeat only the observation; never replay or kill.
        bool reportedWaitFailure = false;
        while (WaitForSingleObject(child.h, INFINITE) != WAIT_OBJECT_0) {
            if (!reportedWaitFailure) {
                OutputDebugStringW(L"Pegasus bootstrap: verifier exit observation failed; custody retained.\n");
                reportedWaitFailure = true;
            }
            Sleep(1000);
        }
        DWORD exitCode = 8;
        if (!GetExitCodeProcess(child.h, &exitCode)) throw std::runtime_error("verifier status unavailable");
        if (exitCode == 0) stage.childCompletedSuccessfully();
        return static_cast<int>(exitCode);
    } catch (...) {
        // Do not replay, kill a child, expose command contents, or claim effects.
        return 8;
    }
}
