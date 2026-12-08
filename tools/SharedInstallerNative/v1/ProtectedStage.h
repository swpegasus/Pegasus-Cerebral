#pragma once
#include <windows.h>
#include <string>
#include <vector>

// Validates the ACL and mandatory label on the exact already-open handle.
void VerifyProtectedStageHandle(HANDLE directory);

// This is a custody primitive, not an installer or an authorization decision.
// Its handles must remain live through every child that uses the stage.
class ProtectedStage final {
public:
    ProtectedStage();
    ~ProtectedStage();
    ProtectedStage(const ProtectedStage&) = delete;
    ProtectedStage& operator=(const ProtectedStage&) = delete;
    const std::wstring& path() const noexcept { return path_; }
    HANDLE directory() const noexcept { return handles_.back(); }
    void preserveForChild() noexcept { cleanupAllowed_ = false; }
    void childCompletedSuccessfully() noexcept { cleanupAllowed_ = true; }
    bool cleanup() noexcept;
private:
    void holdDirectory(const std::wstring& path, bool allowOwnedCleanup = false);
    std::vector<HANDLE> handles_;
    std::wstring path_;
    bool cleanupAllowed_{true};
    bool cleaned_{false};
};
