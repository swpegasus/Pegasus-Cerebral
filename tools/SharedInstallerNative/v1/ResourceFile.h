#pragma once
#include <windows.h>
#include <array>
#include <cstddef>
#include <string>
#include "ProtectedStage.h"

// The caller owns a protected, pinned stage and retains the returned read
// handle until every process that uses the file has exited.
HANDLE MaterializePinnedResource(HMODULE image, unsigned id, const ProtectedStage& stage,
    size_t expectedLength, const std::array<unsigned char, 32>& expectedSha256);
void VerifyEmbeddedIdentity(HMODULE image, size_t expectedLength,
    const std::array<unsigned char, 32>& expectedSha256);
void VerifyPinnedFile(HANDLE file, size_t expectedLength,
    const std::array<unsigned char, 32>& expectedSha256);
