// Native.h
#pragma once

#include "UnmanagedPh.h"
#include <stdint.h>
#using <System.dll>

using namespace System;

namespace Dependencies::ClrPh {

class Wow64FsRedirectionGuard final
{
public:
    Wow64FsRedirectionGuard()
        : disabled(PhIsExecutingInWow64() && Wow64DisableWow64FsRedirection(&previous))
    {
    }

    ~Wow64FsRedirectionGuard()
    {
        if (disabled)
            Wow64RevertWow64FsRedirection(previous);
    }

    Wow64FsRedirectionGuard(const Wow64FsRedirectionGuard&) = delete;
    Wow64FsRedirectionGuard& operator=(const Wow64FsRedirectionGuard&) = delete;

private:
    void* previous = nullptr;
    bool disabled;
};

// Partial rewrite of System.IO.File in order to circumvent the wow64 system folder redirection
// that is not properly handled in .Net Core.
public ref class NativeFile {
public:

    // @return true if the path actually points to a file on the disk
    static bool Exists(_In_ String^ Path);
    static bool Exists(_In_ String^ Path, bool IsFolder);

    // Open a stream on the same file that the native PE loader maps.
    static System::IO::FileStream^ OpenRead(_In_ String^ Path);

    // Zero means the filesystem cannot supply a change time for this handle.
    static Int64 GetChangeTime(System::IO::FileStream^ stream);

    // Copy a filename to a new location
    static void Copy(_In_ String^ sourceFileName, _In_ String^ destFileName);

    // Hash the first FileSize bytes of a file, using SHA256.
    static String^ GetPartialHashFile(_In_ String^ Path, _In_ size_t FileSize);

private:

    // Hash buffer using bcrypt library
    static bool HashBuffer(_In_ uint8_t *Buffer, _In_ size_t BufferSize, _In_ const wchar_t *HASH_ALGORITHM, _Outptr_ void **Hash, _Out_ size_t *HashSize);

    // @return a hex string representing the buffer values, kinda like Python's binascii.hexlify
    static String^ GetHexString(_In_ uint8_t *Buffer, _In_ size_t BufferSize);
};

}
