#include "ClrPhlib.h"

using namespace Dependencies::ClrPh;

PeExport^ PeExport::FromMapimg(PH_MAPPED_IMAGE_EXPORTS* exports, ULONG index)
{
    PH_MAPPED_IMAGE_EXPORT_ENTRY entry{};
    PH_MAPPED_IMAGE_EXPORT_FUNCTION function{};
    if (!NT_SUCCESS(PhGetMappedImageExportEntry(exports, index, &entry)) ||
        !NT_SUCCESS(PhGetMappedImageExportFunction(exports, nullptr, entry.Ordinal, &function)))
        return nullptr;

    return gcnew PeExport(entry, function);
}

PeExport::PeExport(const PH_MAPPED_IMAGE_EXPORT_ENTRY& entry, const PH_MAPPED_IMAGE_EXPORT_FUNCTION& function)
    : Ordinal(entry.Ordinal), Name(gcnew String(entry.Name)), ExportByOrdinal(entry.Name == nullptr),
      VirtualAddress(reinterpret_cast<Int64>(function.Function)), ForwardedName(gcnew String(function.ForwardedName))
{
}
