#pragma once

#include "ApiSet.h"
#include "PeReader.h"
#include "SymbolDemangler.h"
#include <phnative.h>
#include <ntpsapi.h>

namespace Dependencies::ClrPh {

using namespace System;
using namespace System::Collections::Generic;

public enum class CLRPH_ARCH
{
    x64 = 1,
    ARM64 = 3
};

inline BOOLEAN NTAPI AddKnownDll(PPH_STRINGREF name, PPH_STRINGREF type, PVOID context)
{
    static PH_STRINGREF section = { sizeof(L"Section") - sizeof(UNICODE_NULL), const_cast<PWSTR>(L"Section") };
    if (PhCompareStringRef(&section, type, TRUE) == 0)
    {
        auto result = *static_cast<List<String^>^*>(context);
        result->Add(gcnew String(name->Buffer, 0, static_cast<int>(name->Length / sizeof(WCHAR))));
    }
    return TRUE;
}

public ref class Phlib abstract sealed
{
public:
    // Architecture of the running analyzer.
    static CLRPH_ARCH GetClrPhArch()
    {
#if defined(_M_ARM64)
        return CLRPH_ARCH::ARM64;
#elif defined(_M_X64)
        return CLRPH_ARCH::x64;
#else
#error ClrPhlib requires x64 or ARM64.
#endif
    }

    // Initialize phlib before calling any other API.
    static bool InitializePhLib()
    {
        if (KnownDll64List != nullptr)
            return true;
        if (!NT_SUCCESS(PhInitializePhLib()))
            return false;

        KnownDll32List = BuildKnownDllList(L"\\KnownDlls32");
        KnownDll64List = BuildKnownDllList(L"\\KnownDlls");
        return true;
    }

    static List<String^>^ GetKnownDlls(_In_ bool Wow64Dlls)
    {
        return Wow64Dlls ? KnownDll32List : KnownDll64List;
    }

    static ApiSetSchema^ GetApiSetSchema()
    {
        PROCESS_BASIC_INFORMATION process{};
        if (!NT_SUCCESS(NtQueryInformationProcess(GetCurrentProcess(), ProcessBasicInformation,
            &process, sizeof(process), nullptr)))
            return gcnew EmptyApiSetSchema();

        const auto* map = reinterpret_cast<const BYTE*>(process.PebBaseAddress->ApiSetMap);
        MEMORY_BASIC_INFORMATION region{};
        if (!map || !VirtualQuery(map, &region, sizeof(region)) || region.State != MEM_COMMIT ||
            (region.Protect & (PAGE_NOACCESS | PAGE_GUARD)) != 0)
            return gcnew EmptyApiSetSchema();

        const auto offset = map - static_cast<const BYTE*>(region.BaseAddress);
        return ApiSetSchemaParser::Parse({map, region.RegionSize - offset});
    }

private:
    static List<String^>^ BuildKnownDllList(const wchar_t* directory)
    {
        auto result = gcnew List<String^>();
        UNICODE_STRING name;
        RtlInitUnicodeString(&name, directory);
        OBJECT_ATTRIBUTES attributes;
        InitializeObjectAttributes(&attributes, &name, 0, nullptr, nullptr);

        HANDLE handle;
        if (NT_SUCCESS(NtOpenDirectoryObject(&handle, DIRECTORY_QUERY, &attributes)))
        {
            PhEnumDirectoryObjects(handle, AddKnownDll, &result);
            NtClose(handle);
            result->Sort();
        }
        return result;
    }

    static List<String^>^ KnownDll64List;
    static List<String^>^ KnownDll32List;
};

} // namespace Dependencies::ClrPh
