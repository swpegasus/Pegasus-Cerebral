#pragma once
#include "ProtectedStage.h"
#include <windows.h>
#include <string>
#include <vector>

// Returns the still-open child process handle; the caller must retain stage and
// resource custody and wait for the child without replaying or terminating it.
HANDLE LaunchManagedVerifier(const ProtectedStage& stage, const std::vector<std::wstring>& arguments);
