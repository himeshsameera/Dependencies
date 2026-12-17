#include "ClrPhlib.h"

using namespace Dependencies::ClrPh;

PeExport^ PeExport::FromMapimg(PH_MAPPED_IMAGE_EXPORTS* exports, ULONG index)
{
    PH_MAPPED_IMAGE_EXPORT_ENTRY entry{};
    PH_MAPPED_IMAGE_EXPORT_FUNCTION function{};
    if (!NT_SUCCESS(PhGetMappedImageExportEntry(exports, index, &entry)) ||
        !NT_SUCCESS(PhGetMappedImageExportFunction(exports, nullptr, entry.Ordinal, &function)))
        return nullptr;

    auto result = gcnew PeExport();
    result->Ordinal = entry.Ordinal;
    result->ExportByOrdinal = entry.Name == nullptr;
    result->Name = gcnew String(entry.Name);
    result->ForwardedName = gcnew String(function.ForwardedName);
    result->VirtualAddress = reinterpret_cast<Int64>(function.Function);
    return result;
}
