#include "ClrPhlib.h"
#include <vcclr.h>

using namespace Dependencies::ClrPh;

PE::PE(String^ filepath) : Filepath(filepath)
{
}

PE::~PE()
{
    this->!PE();
}

PE::!PE()
{
    delete m_Impl;
    m_Impl = nullptr;
    LoadSuccessful = false;
}

bool PE::Load()
{
    return Load(true);
}

bool PE::Load(bool verifyChecksum)
{
    pin_ptr<const wchar_t> path = PtrToStringChars(Filepath);
    delete m_Impl;
    m_Impl = nullptr;
    m_Impl = new UnmanagedPE(path);
    LoadSuccessful = m_Impl->loaded;
    if (!LoadSuccessful)
        return false;

    auto& image = m_Impl->image;
    const auto& file = image.NtHeaders->FileHeader;
    const auto& header = image.NtHeaders->OptionalHeader;
    Properties = gcnew PeProperties();
    Properties->Machine = file.Machine;
    Properties->FileSize = image.Size;
    Properties->Characteristics = file.Characteristics;
    Properties->Checksum = header.CheckSum;
    Properties->ChecksumVerified = verifyChecksum;
    Properties->CorrectChecksum = verifyChecksum && header.CheckSum == PhCheckSumMappedImage(&image);
    Properties->Subsystem = header.Subsystem;
    Properties->SubsystemVersion = gcnew Tuple<Int16, Int16>(header.MajorSubsystemVersion, header.MinorSubsystemVersion);
    Properties->SizeOfImage = header.SizeOfImage;
    Properties->EntryPoint = header.AddressOfEntryPoint;

    // ImageBase has a different offset and width in PE32. The fields above share offsets.
    Properties->ImageBase = image.Magic == IMAGE_NT_OPTIONAL_HDR32_MAGIC
        ? image.NtHeaders32->OptionalHeader.ImageBase : header.ImageBase;

    m_Exports = gcnew Lazy<List<PeExport^>^>(gcnew Func<List<PeExport^>^>(this, &PE::GetExportsInternal));
    m_Imports = gcnew Lazy<List<PeImportDll^>^>(gcnew Func<List<PeImportDll^>^>(this, &PE::GetImportsInternal));
    return true;
}

List<PeExport^>^ PE::GetExports()
{
    return LoadSuccessful ? m_Exports->Value : gcnew List<PeExport^>();
}

List<PeExport^>^ PE::GetExportsInternal()
{
    auto result = gcnew List<PeExport^>();
    PH_MAPPED_IMAGE_EXPORTS exports{};
    if (NT_SUCCESS(PhGetMappedImageExports(&exports, &m_Impl->image)))
    {
        for (ULONG i = 0; i < exports.NumberOfEntries; ++i)
        {
            if (auto entry = PeExport::FromMapimg(&exports, i))
                result->Add(entry);
        }
    }
    return result;
}

List<PeImportDll^>^ PE::GetImports()
{
    return LoadSuccessful ? m_Imports->Value : gcnew List<PeImportDll^>();
}

List<PeImportDll^>^ PE::GetImportsInternal()
{
    auto result = gcnew List<PeImportDll^>();
    for (auto readImports : { PhGetMappedImageImports, PhGetMappedImageDelayImports })
    {
        PH_MAPPED_IMAGE_IMPORTS imports{};
        if (!NT_SUCCESS(readImports(&imports, &m_Impl->image)))
            continue;

        for (ULONG i = 0; i < imports.NumberOfDlls; ++i)
            result->Add(gcnew PeImportDll(&imports, i));
    }
    return result;
}

String^ PE::GetManifest()
{
    if (!LoadSuccessful)
        return String::Empty;

    auto manifest = m_Impl->GetManifest();
    return manifest.empty() ? String::Empty :
        Text::Encoding::UTF8->GetString(manifest.data(), static_cast<int>(manifest.size()));
}

bool PE::IsWow64Dll()
{
    return static_cast<USHORT>(Properties->Machine) == IMAGE_FILE_MACHINE_I386;
}

bool PE::IsClrDll()
{
    PIMAGE_DATA_DIRECTORY directory;
    return LoadSuccessful && NT_SUCCESS(PhGetMappedImageDataEntry(&m_Impl->image,
        IMAGE_DIRECTORY_ENTRY_COM_DESCRIPTOR, &directory)) && directory->VirtualAddress != 0;
}

String^ PE::GetProcessor()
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

bool PE::CheckProcessor(String^ processor)
{
    auto machine = GetProcessor();
    return machine == processor || (machine == "arm64" && processor == "amd64");
}
