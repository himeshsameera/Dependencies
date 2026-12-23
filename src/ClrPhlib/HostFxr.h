#pragma once

#include <Windows.h>
#include <hostfxr.h>
#include <vcclr.h>

namespace Dependencies::ClrPh {

using namespace System;

static void HOSTFXR_CALLTYPE IgnoreError(const char_t*) {}

static void HOSTFXR_CALLTYPE CopyFrameworkPaths(const hostfxr_resolve_frameworks_result* result, void* context)
{
    // Copy the strings before the callback returns, using the host's record sizes.
    auto paths = gcnew array<String^>(static_cast<int>(result->resolved_count));
    auto cursor = reinterpret_cast<const BYTE*>(result->resolved_frameworks);
    for (int i = 0; i < paths->Length; ++i)
    {
        const auto* framework = reinterpret_cast<const hostfxr_framework_result*>(cursor);
        paths[i] = gcnew String(framework->resolved_path);
        cursor += framework->size;
    }
    *static_cast<array<String^>^*>(context) = paths;
}

public ref class HostFxr abstract sealed
{
public:
    static array<String^>^ GetFrameworks(String^ config, String^ install)
    {
        // Use the analyzer's loaded hostfxr, never a DLL from the inspected installation.
        static const auto library = GetModuleHandleW(L"hostfxr.dll");
        if (!library)
            return Array::Empty<String^>();

        static const auto resolve = reinterpret_cast<hostfxr_resolve_frameworks_for_runtime_config_fn>(
            GetProcAddress(library, "hostfxr_resolve_frameworks_for_runtime_config"));
        static const auto setWriter = reinterpret_cast<hostfxr_set_error_writer_fn>(
            GetProcAddress(library, "hostfxr_set_error_writer"));
        if (!resolve || !setWriter)
            return Array::Empty<String^>();

        pin_ptr<const wchar_t> configPath = PtrToStringChars(config);
        pin_ptr<const wchar_t> dotnetRoot = PtrToStringChars(install);
        const hostfxr_initialize_parameters parameters{sizeof(hostfxr_initialize_parameters), nullptr, dotnetRoot};
        auto paths = Array::Empty<String^>();

        // Silence startup diagnostics for this thread only while inspecting the config.
        const auto previous = setWriter(IgnoreError);
        try
        {
            return resolve(configPath, &parameters, CopyFrameworkPaths, &paths) == 0 ? paths : Array::Empty<String^>();
        }
        finally
        {
            setWriter(previous);
        }
    }
};

} // namespace Dependencies::ClrPh
