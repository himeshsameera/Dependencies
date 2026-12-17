#pragma once

#include <ph.h>
#include <mapimg.h>
#include <span>

// Own a single read-only phlib mapping. Imports and exports are copied to managed objects.
class UnmanagedPE final
{
public:
    explicit UnmanagedPE(const wchar_t* path);
    ~UnmanagedPE();
    UnmanagedPE(const UnmanagedPE&) = delete;
    UnmanagedPE& operator=(const UnmanagedPE&) = delete;

    std::span<BYTE> GetManifest();

    PH_MAPPED_IMAGE image{};
    const bool loaded;
};
