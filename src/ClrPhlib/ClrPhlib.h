#pragma once

#include "ApiSet.h"
#include "PeReader.h"
#include "SymbolDemangler.h"
#include <ntpsapi.h>

namespace Dependencies::ClrPh {

using namespace System;

public ref class Phlib abstract sealed
{
public:
    static bool InitializePhLib()
    {
        static const bool initialized = NT_SUCCESS(PhInitializePhLib());
        return initialized;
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
