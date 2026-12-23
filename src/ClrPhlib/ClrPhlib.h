#pragma once

#include "ApiSet.h"
#include "PeReader.h"
#include "SymbolDemangler.h"
#include <phnative.h>
#include <ntpsapi.h>

namespace Dependencies::ClrPh {

using namespace System;
using namespace System::Collections::Generic;

inline BOOLEAN NTAPI AddKnownDll(PPH_STRINGREF name, PPH_STRINGREF type, PVOID context)
{
    static WCHAR section[] = L"Section";
    if (PhEqualStringRef2(type, section, TRUE))
    {
        auto result = *static_cast<List<String^>^*>(context);
        result->Add(gcnew String(name->Buffer, 0, static_cast<int>(name->Length / sizeof(WCHAR))));
    }
    return TRUE;
}

public ref class Phlib abstract sealed
{
public:
    static bool InitializePhLib()
    {
        static const bool initialized = NT_SUCCESS(PhInitializePhLib());
        return initialized;
    }

    static List<String^>^ GetKnownDlls(bool wow64)
    {
        auto result = gcnew List<String^>();
        UNICODE_STRING name;
        RtlInitUnicodeString(&name, wow64 ? L"\\KnownDlls32" : L"\\KnownDlls");
        OBJECT_ATTRIBUTES attributes;
        InitializeObjectAttributes(&attributes, &name, 0, nullptr, nullptr);

        HANDLE handle;
        if (!InitializePhLib() || !NT_SUCCESS(NtOpenDirectoryObject(&handle, DIRECTORY_QUERY, &attributes)))
            return result;

        try
        {
            PhEnumDirectoryObjects(handle, AddKnownDll, &result);
        }
        finally
        {
            NtClose(handle);
        }
        return result;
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
};

} // namespace Dependencies::ClrPh
