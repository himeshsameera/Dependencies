#include "ClrPhlib.h"

using namespace Dependencies::ClrPh;

PeImport::PeImport(const PH_MAPPED_IMAGE_IMPORT_ENTRY& entry, String^ moduleName, bool delayImport)
    : Hint(entry.NameHint), Ordinal(entry.Ordinal), Name(gcnew String(entry.Name)), ModuleName(moduleName),
      ImportByOrdinal(entry.Name == nullptr), DelayImport(delayImport)
{
}

PeImportDll::PeImportDll(PH_MAPPED_IMAGE_IMPORTS* imports, ULONG index)
{
    PH_MAPPED_IMAGE_IMPORT_DLL dll{};
    ImportList = gcnew List<PeImport^>();
    if (!NT_SUCCESS(PhGetMappedImageImportDll(imports, index, &dll)))
    {
        Name = "## PeImportDll error: Invalid DllName ##";
        return;
    }

    Flags = dll.Flags;
    Name = gcnew String(dll.Name);
    NumberOfEntries = dll.NumberOfEntries;
    const bool delayImport = IsDelayLoad();
    for (ULONG i = 0; i < dll.NumberOfEntries; ++i)
    {
        PH_MAPPED_IMAGE_IMPORT_ENTRY entry{};
        if (NT_SUCCESS(PhGetMappedImageImportEntry(&dll, i, &entry)))
            ImportList->Add(gcnew PeImport(entry, Name, delayImport));
    }
}

bool PeImportDll::IsDelayLoad()
{
    return (Flags & PH_MAPPED_IMAGE_DELAY_IMPORTS) != 0;
}
