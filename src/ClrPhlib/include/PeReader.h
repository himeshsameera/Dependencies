#pragma once

#include "ApiSet.h"
#include <mapimg.h>
#include <span>

namespace Dependencies::ClrPh {

using namespace System;
using namespace System::Collections::Generic;

// Own a single read-only phlib mapping. Imports and exports are copied to managed objects.
class UnmanagedPE final
{
public:
    explicit UnmanagedPE(HANDLE file)
        : loaded(NT_SUCCESS(PhLoadMappedImage(nullptr, file, TRUE, &image)))
    {
    }

    ~UnmanagedPE()
    {
        if (loaded)
            PhUnloadMappedImage(&image);
    }

    UnmanagedPE(const UnmanagedPE&) = delete;
    UnmanagedPE& operator=(const UnmanagedPE&) = delete;

    std::span<BYTE> GetManifest()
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

    PH_MAPPED_IMAGE image{};
    const bool loaded;
};

public ref struct PeImport sealed
{
    initonly UInt16 Hint;
    initonly UInt16 Ordinal;
    initonly String^ Name;
    initonly String^ ModuleName;
    initonly Boolean ImportByOrdinal;
    initonly Boolean DelayImport;

internal:
    PeImport(const PH_MAPPED_IMAGE_IMPORT_ENTRY& entry, String^ moduleName, bool delayImport)
        : Hint(entry.NameHint), Ordinal(entry.Ordinal), Name(gcnew String(entry.Name)), ModuleName(moduleName),
          ImportByOrdinal(entry.Name == nullptr), DelayImport(delayImport)
    {
    }
};

public ref struct PeImportDll sealed
{
public:
    initonly Int64 Flags;
    initonly String^ Name;
    initonly Int64 NumberOfEntries;
    initonly IReadOnlyList<PeImport^>^ ImportList;

    bool IsDelayLoad()
    {
        return (Flags & PH_MAPPED_IMAGE_DELAY_IMPORTS) != 0;
    }

internal:
    PeImportDll(PH_MAPPED_IMAGE_IMPORTS* imports, ULONG index, bool includeSymbols)
    {
        PH_MAPPED_IMAGE_IMPORT_DLL dll{};
        if (!NT_SUCCESS(PhGetMappedImageImportDll(imports, index, &dll)))
        {
            Name = "## PeImportDll error: Invalid DllName ##";
            ImportList = EmptyImports;
            return;
        }

        Flags = dll.Flags;
        Name = gcnew String(dll.Name);
        NumberOfEntries = dll.NumberOfEntries;
        if (!includeSymbols)
        {
            ImportList = EmptyImports;
            return;
        }

        auto entries = gcnew List<PeImport^>();
        const bool delayImport = IsDelayLoad();
        for (ULONG i = 0; i < dll.NumberOfEntries; ++i)
        {
            PH_MAPPED_IMAGE_IMPORT_ENTRY entry{};
            if (NT_SUCCESS(PhGetMappedImageImportEntry(&dll, i, &entry)))
                entries->Add(gcnew PeImport(entry, Name, delayImport));
        }
        ImportList = entries->AsReadOnly();
    }

private:
    static initonly IReadOnlyList<PeImport^>^ EmptyImports = Array::AsReadOnly(Array::Empty<PeImport^>());
};

public ref struct PeExport sealed
{
    initonly UInt16 Ordinal;
    initonly String^ Name;
    initonly Boolean ExportByOrdinal;
    initonly Int64 VirtualAddress;
    initonly String^ ForwardedName;

internal:
    static PeExport^ FromMapimg(PH_MAPPED_IMAGE_EXPORTS* exports, ULONG index)
    {
        PH_MAPPED_IMAGE_EXPORT_ENTRY entry{};
        PH_MAPPED_IMAGE_EXPORT_FUNCTION function{};
        if (!NT_SUCCESS(PhGetMappedImageExportEntry(exports, index, &entry)) ||
            !NT_SUCCESS(PhGetMappedImageExportFunction(exports, nullptr, entry.Ordinal, &function)))
            return nullptr;

        return gcnew PeExport(entry, function);
    }

private:
    PeExport(const PH_MAPPED_IMAGE_EXPORT_ENTRY& entry, const PH_MAPPED_IMAGE_EXPORT_FUNCTION& function)
        : Ordinal(entry.Ordinal), Name(gcnew String(entry.Name)), ExportByOrdinal(entry.Name == nullptr),
          VirtualAddress(reinterpret_cast<Int64>(function.Function)), ForwardedName(gcnew String(function.ForwardedName))
    {
    }
};

public ref struct PeProperties sealed
{
    initonly Int16 Machine;
    initonly Int64 ImageBase;
    initonly Int32 SizeOfImage;
    initonly Int64 EntryPoint;
    initonly Int32 Checksum;
    initonly Boolean ChecksumVerified;
    initonly Boolean CorrectChecksum;
    initonly Int16 Subsystem;
    initonly Tuple<Int16, Int16>^ SubsystemVersion;
    initonly Int16 Characteristics;
    initonly UInt64 FileSize;

internal:
    PeProperties(PH_MAPPED_IMAGE& image, bool verifyChecksum)
    {
        const auto& file = image.NtHeaders->FileHeader;
        const auto& header = image.NtHeaders->OptionalHeader;
        Machine = file.Machine;
        FileSize = image.Size;
        Characteristics = file.Characteristics;
        Checksum = header.CheckSum;
        ChecksumVerified = verifyChecksum;
        CorrectChecksum = verifyChecksum && header.CheckSum == PhCheckSumMappedImage(&image);
        Subsystem = header.Subsystem;
        SubsystemVersion = gcnew Tuple<Int16, Int16>(header.MajorSubsystemVersion, header.MinorSubsystemVersion);
        SizeOfImage = header.SizeOfImage;
        EntryPoint = header.AddressOfEntryPoint;

        // ImageBase has a different offset and width in PE32. The fields above share offsets.
        ImageBase = image.Magic == IMAGE_NT_OPTIONAL_HDR32_MAGIC
            ? image.NtHeaders32->OptionalHeader.ImageBase : header.ImageBase;
    }
};

// Short-lived reader. Only the managed values returned by it may outlive the mapping.
public ref class PeReader sealed
{
public:
    initonly PeProperties^ Properties;

    PeReader(IO::FileStream^ file, bool verifyChecksum)
    {
        // Borrow the caller's handle so the CLR metadata reader can use the same file.
        auto handle = file->SafeFileHandle;
        bool added = false;
        try
        {
            handle->DangerousAddRef(added);
            m_Impl = new UnmanagedPE(handle->DangerousGetHandle().ToPointer());
        }
        finally
        {
            if (added)
                handle->DangerousRelease();
        }
        if (m_Impl->loaded)
            Properties = gcnew PeProperties(m_Impl->image, verifyChecksum);
    }

    // Dispose releases the mapping immediately. The finalizer also covers undisposed readers.
    ~PeReader()
    {
        this->!PeReader();
    }

    bool IsClrDll()
    {
        PIMAGE_DATA_DIRECTORY directory;
        return m_Impl && m_Impl->loaded && NT_SUCCESS(PhGetMappedImageDataEntry(&m_Impl->image,
            IMAGE_DIRECTORY_ENTRY_COM_DESCRIPTOR, &directory)) && directory->VirtualAddress != 0;
    }

    // Architecture of the input image.
    String^ GetProcessor()
    {
        switch (static_cast<USHORT>(Properties->Machine))
        {
            case IMAGE_FILE_MACHINE_I386: return "x86";
            case IMAGE_FILE_MACHINE_ARMNT: return "arm";
            case IMAGE_FILE_MACHINE_ARM64: return "arm64";
            case IMAGE_FILE_MACHINE_AMD64: return "amd64";
            default: return "unknown";
        }
    }

    ApiSetSchema^ GetApiSetSchema()
    {
        if (!m_Impl || !m_Impl->loaded)
            return gcnew EmptyApiSetSchema();

        const auto& mappedImage = m_Impl->image;
        for (auto n = 0u; n < mappedImage.NumberOfSections; ++n)
        {
            const auto& section = mappedImage.Sections[n];
            if (strncmp(".apiset", reinterpret_cast<const char*>(section.Name), IMAGE_SIZEOF_SHORT_NAME) == 0)
            {
                const auto* data = PTR_ADD_OFFSET(mappedImage.ViewBase, section.PointerToRawData);
                return ApiSetSchemaParser::Parse(reinterpret_cast<const DEPENDENCIES_API_SET_NAMESPACE*>(data));
            }
        }
        return gcnew EmptyApiSetSchema();
    }

    List<PeExport^>^ GetExports()
    {
        auto result = gcnew List<PeExport^>();
        PH_MAPPED_IMAGE_EXPORTS exports{};
        if (m_Impl && m_Impl->loaded && NT_SUCCESS(PhGetMappedImageExports(&exports, &m_Impl->image)))
        {
            for (ULONG i = 0; i < exports.NumberOfEntries; ++i)
            {
                if (auto entry = PeExport::FromMapimg(&exports, i))
                    result->Add(entry);
            }
        }
        return result;
    }

    List<PeImportDll^>^ GetImports(bool includeSymbols)
    {
        auto result = gcnew List<PeImportDll^>();
        if (!m_Impl || !m_Impl->loaded)
            return result;

        for (auto readImports : { PhGetMappedImageImports, PhGetMappedImageDelayImports })
        {
            PH_MAPPED_IMAGE_IMPORTS imports{};
            if (!NT_SUCCESS(readImports(&imports, &m_Impl->image)))
                continue;

            for (ULONG i = 0; i < imports.NumberOfDlls; ++i)
                result->Add(gcnew PeImportDll(&imports, i, includeSymbols));
        }
        return result;
    }

    String^ GetManifest()
    {
        if (!m_Impl || !m_Impl->loaded)
            return String::Empty;

        auto manifest = m_Impl->GetManifest();
        return manifest.empty() ? String::Empty :
            Text::Encoding::UTF8->GetString(manifest.data(), static_cast<int>(manifest.size()));
    }

private:
    !PeReader()
    {
        delete m_Impl;
        m_Impl = nullptr;
    }

    UnmanagedPE* m_Impl;
};

} // namespace Dependencies::ClrPh
