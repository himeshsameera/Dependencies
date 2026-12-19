#pragma once

#include "ApiSet.h"
#include <mapimg.h>
#include <climits>
#include <cstddef>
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

    std::span<BYTE> GetManifest(int resourceId)
    {
        const auto directoryOffset = image.Magic == IMAGE_NT_OPTIONAL_HDR32_MAGIC
            ? offsetof(IMAGE_OPTIONAL_HEADER32, DataDirectory) : offsetof(IMAGE_OPTIONAL_HEADER64, DataDirectory);
        PIMAGE_DATA_DIRECTORY directory;
        if (image.NtHeaders->FileHeader.SizeOfOptionalHeader <
                directoryOffset + (IMAGE_DIRECTORY_ENTRY_RESOURCE + 1) * sizeof(IMAGE_DATA_DIRECTORY) ||
            !NT_SUCCESS(PhGetMappedImageDataEntry(&image, IMAGE_DIRECTORY_ENTRY_RESOURCE, &directory)))
            return {};

        // phlib's full resource enumeration follows unchecked subdirectory offsets.
        // Walk only the requested manifest's type, name and language, checking each level.
        const auto resources = ReadRva(directory->VirtualAddress, directory->Size);
        for (const auto& type : ReadDirectory(resources, 0))
        {
            if (type.Name != reinterpret_cast<ULONG_PTR>(RT_MANIFEST) || !type.DataIsDirectory)
                continue;

            const auto names = ReadDirectory(resources, type.OffsetToDirectory);
            auto name = names.begin();
            if (resourceId >= 0)
            {
                // Compare the full field so a string name's offset cannot match a numeric ID.
                while (name != names.end() && name->Name != static_cast<DWORD>(resourceId))
                    ++name;
            }
            if (name == names.end() || !name->DataIsDirectory)
                return {};
            const auto languages = ReadDirectory(resources, name->OffsetToDirectory);
            if (languages.empty() || languages.front().DataIsDirectory)
                return {};

            // The payload uses an image RVA, unlike the directory-relative offsets above.
            const auto data = ReadResource<IMAGE_RESOURCE_DATA_ENTRY>(resources, languages.front().OffsetToData);
            if (data.empty() || data.front().Size > static_cast<ULONG>(INT_MAX))
                return {};
            return ReadRva(data.front().OffsetToData, data.front().Size);
        }
        return {};
    }

    PH_MAPPED_IMAGE image{};
    const bool loaded;

private:
    std::span<BYTE> ReadRva(ULONG rva, ULONG size)
    {
        const auto* section = PhMappedImageRvaToSection(&image, rva);
        if (!section)
            return {};

        const auto displacement = rva - section->VirtualAddress;
        const auto offset = static_cast<size_t>(section->PointerToRawData) + displacement;
        if (size > section->SizeOfRawData - displacement || offset > image.Size || size > image.Size - offset)
            return {};
        return {static_cast<BYTE*>(image.ViewBase) + offset, size};
    }

    template<typename T>
    static std::span<const T> ReadResource(std::span<const BYTE> bytes, size_t offset, size_t count = 1)
    {
        if (offset > bytes.size() || count > (bytes.size() - offset) / sizeof(T) ||
            reinterpret_cast<ULONG_PTR>(bytes.data() + offset) % alignof(T) != 0)
            return {};
        return {reinterpret_cast<const T*>(bytes.data() + offset), count};
    }

    static std::span<const IMAGE_RESOURCE_DIRECTORY_ENTRY> ReadDirectory(std::span<const BYTE> bytes, size_t offset)
    {
        const auto directory = ReadResource<IMAGE_RESOURCE_DIRECTORY>(bytes, offset);
        if (directory.empty())
            return {};
        const auto& header = directory.front();
        return ReadResource<IMAGE_RESOURCE_DIRECTORY_ENTRY>(bytes, offset + sizeof(header),
            header.NumberOfNamedEntries + header.NumberOfIdEntries);
    }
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

    // A module-only read deliberately leaves ImportList empty.
    int GetUnreadableEntryCount()
    {
        return unreadableEntryCount;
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
            else
                ++unreadableEntryCount;
        }
        ImportList = entries->AsReadOnly();
    }

private:
    initonly Int32 unreadableEntryCount;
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
    initonly Boolean IsArm64X;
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
        // ARM64X DLLs expose an ARM64 header and hybrid metadata for x64 processes.
        PIMAGE_LOAD_CONFIG_DIRECTORY64 config;
        IsArm64X = file.Machine == IMAGE_FILE_MACHINE_ARM64 &&
            NT_SUCCESS(PhGetMappedImageLoadConfig64(&image, &config)) &&
            RTL_CONTAINS_FIELD(config, config->Size, CHPEMetadataPointer) && config->CHPEMetadataPointer != 0;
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
                const auto offset = section.PointerToRawData;
                auto length = section.SizeOfRawData;
                if (offset > mappedImage.Size || length > mappedImage.Size - offset)
                    return gcnew EmptyApiSetSchema();
                if (section.Misc.VirtualSize && section.Misc.VirtualSize < length)
                    length = section.Misc.VirtualSize;
                return ApiSetSchemaParser::Parse({static_cast<const BYTE*>(mappedImage.ViewBase) + offset, length});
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
        return ReadManifest(-1); // The manifest dump uses the first entry regardless of its ID.
    }

    String^ GetManifest(int resourceId)
    {
        return resourceId < 0 || resourceId > USHRT_MAX ? String::Empty : ReadManifest(resourceId);
    }

private:
    String^ ReadManifest(int resourceId)
    {
        if (!m_Impl || !m_Impl->loaded)
            return String::Empty;

        auto manifest = m_Impl->GetManifest(resourceId);
        return manifest.empty() ? String::Empty :
            Text::Encoding::UTF8->GetString(manifest.data(), static_cast<int>(manifest.size()));
    }

    !PeReader()
    {
        delete m_Impl;
        m_Impl = nullptr;
    }

    UnmanagedPE* m_Impl;
};

} // namespace Dependencies::ClrPh
