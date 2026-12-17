// ClrPhlib.h

#pragma once

#include "UnmanagedPh.h"
#using <System.dll>

using namespace System;
using namespace Collections::Generic;

namespace Dependencies::ClrPh {
#pragma region ENUMS
public enum class CLRPH_ARCH
{
    x64 = 1,
    ARM64 = 3
};

#pragma endregion ENUMS

#pragma region TYPES
// Keep the host list for schema dumps and retain the importer for resolution.
public ref class ApiSetTarget : List<String^>
{
public:
    String^ GetHost(String^ importer);

internal:
    void AddMapping(String^ importer, String^ host);

private:
    Dictionary<String^, String^>^ const hosts = gcnew Dictionary<String^, String^>(StringComparer::OrdinalIgnoreCase);
};

public ref class ApiSetSchema abstract
{
public:
    virtual List<KeyValuePair<String^, ApiSetTarget^>>^ GetAll() = 0;
    virtual ApiSetTarget^ Lookup(String^ name) = 0;
};
#pragma endregion TYPES

public ref class Phlib {
public:

    // Architecture of the running analyzer.
    static CLRPH_ARCH GetClrPhArch();

    // Initialize Process Hacker's phlib internal data
    // Must be called before any other API (kinda like OleInitialize).
    static bool InitializePhLib();

    // Return the list of known DLLs for this system
    static List<String^>^ GetKnownDlls(_In_ bool Wow64Dlls);

    static ApiSetSchema^ GetApiSetSchema();

private:
    static List<String^>^ KnownDll64List;
    static List<String^>^ KnownDll32List;
};

public ref struct PeImport {
    initonly UInt16 Hint;
    initonly UInt16 Ordinal;
    initonly String^ Name;
    initonly String^ ModuleName;
    initonly Boolean ImportByOrdinal;
    initonly Boolean DelayImport;

internal:
    PeImport(const PH_MAPPED_IMAGE_IMPORT_ENTRY& entry, String^ moduleName, bool delayImport);
};

public ref struct PeImportDll {
public:
    initonly Int64 Flags;
    initonly String^ Name;
    initonly Int64 NumberOfEntries;
    initonly IReadOnlyList<PeImport^>^ ImportList;

    bool IsDelayLoad();

internal:
    PeImportDll(PH_MAPPED_IMAGE_IMPORTS* imports, ULONG index, bool includeSymbols);

private:
    static initonly IReadOnlyList<PeImport^>^ EmptyImports = Array::AsReadOnly(Array::Empty<PeImport^>());
};

public ref struct PeExport {
    initonly UInt16 Ordinal;
    initonly String^ Name;
    initonly Boolean ExportByOrdinal;
    initonly Int64 VirtualAddress;
    initonly String^ ForwardedName;

internal:
    static PeExport^ FromMapimg(PH_MAPPED_IMAGE_EXPORTS* exports, ULONG index);

private:
    PeExport(const PH_MAPPED_IMAGE_EXPORT_ENTRY& entry, const PH_MAPPED_IMAGE_EXPORT_FUNCTION& function);
};

public ref struct PeProperties {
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
    PeProperties(PH_MAPPED_IMAGE& image, bool verifyChecksum);
};

// Short-lived reader. Only the managed values returned by it may outlive the mapping.
public ref class PeReader sealed
{
public:
    PeReader(IO::FileStream^ file, bool verifyChecksum);
    ~PeReader();

    // Check for a CLR header.
    bool IsClrDll();

    // Architecture of the input image.
    String^ GetProcessor();

    // Return the ApiSetSchema
    ApiSetSchema^ GetApiSetSchema();

    // Return the list of functions exported by the PE
    List<PeExport ^>^ GetExports();

    // Return the list of functions imported by the PE, bundled by Dll name
    List<PeImportDll ^>^ GetImports(bool includeSymbols);

    // Retrieve the manifest embedded within the PE
    // Return an empty string if there is none.
    String^ GetManifest();

    // PE properties parsed from the NT header
    initonly PeProperties^ Properties;

private:
    !PeReader();
    UnmanagedPE * m_Impl;
};

}
