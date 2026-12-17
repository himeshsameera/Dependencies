#include "UnmanagedPh.h"

UnmanagedPE::UnmanagedPE(HANDLE file)
    : loaded(NT_SUCCESS(PhLoadMappedImage(nullptr, file, TRUE, &image)))
{
}

UnmanagedPE::~UnmanagedPE()
{
    if (loaded)
        PhUnloadMappedImage(&image);
}

std::span<BYTE> UnmanagedPE::GetManifest()
{
    PH_MAPPED_IMAGE_RESOURCES resources{};
    if (!NT_SUCCESS(PhGetMappedImageResources(&resources, &image)))
        return {};

    // Only the entry table is allocated. The manifest bytes belong to the mapping.
    std::span<BYTE> manifest;
    for (const auto& entry : std::span(resources.ResourceEntries, resources.NumberOfEntries))
    {
        if (entry.Type == reinterpret_cast<ULONG_PTR>(RT_MANIFEST))
        {
            manifest = { static_cast<BYTE*>(entry.Data), entry.Size };
            break;
        }
    }

    PhFree(resources.ResourceEntries);
    return manifest;
}
