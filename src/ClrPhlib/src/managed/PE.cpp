#include "ClrPhlib.h"

using namespace Dependencies::ClrPh;

PeReader::~PeReader()
{
    this->!PeReader();
}

PeReader::!PeReader()
{
    delete m_Impl;
    m_Impl = nullptr;
}

PeReader::PeReader(IO::FileStream^ stream, bool verifyChecksum)
{
    // Borrow the caller's handle just for mapping so Cecil can read the same file.
    auto handle = stream->SafeFileHandle;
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

PeProperties::PeProperties(PH_MAPPED_IMAGE& image, bool verifyChecksum)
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

List<PeExport^>^ PeReader::GetExports()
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

List<PeImportDll^>^ PeReader::GetImports(bool includeSymbols)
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

String^ PeReader::GetManifest()
{
    if (!m_Impl || !m_Impl->loaded)
        return String::Empty;

    auto manifest = m_Impl->GetManifest();
    return manifest.empty() ? String::Empty :
        Text::Encoding::UTF8->GetString(manifest.data(), static_cast<int>(manifest.size()));
}

bool PeReader::IsClrDll()
{
    PIMAGE_DATA_DIRECTORY directory;
    return m_Impl && m_Impl->loaded && NT_SUCCESS(PhGetMappedImageDataEntry(&m_Impl->image,
        IMAGE_DIRECTORY_ENTRY_COM_DESCRIPTOR, &directory)) && directory->VirtualAddress != 0;
}

String^ PeReader::GetProcessor()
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
