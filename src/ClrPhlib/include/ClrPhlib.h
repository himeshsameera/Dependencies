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

public enum class CLRPH_DEMANGLER
{
    None,
    Demumble,
    LLVMItanium,
    LLVMMicrosoft,
    Microsoft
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
    UInt16 Hint;
    UInt16 Ordinal;
    String ^ Name;
    String ^ ModuleName;
    Boolean ImportByOrdinal;
    Boolean DelayImport;

internal:
    PeImport(const PH_MAPPED_IMAGE_IMPORT_ENTRY& entry, String^ moduleName, bool delayImport);
};

public ref struct PeImportDll {
public:
    Int64 Flags;
    String ^Name;
    Int64 NumberOfEntries;
    List<PeImport^>^ ImportList;

    bool IsDelayLoad();

internal:
    PeImportDll(PH_MAPPED_IMAGE_IMPORTS* imports, ULONG index);
};

public ref struct PeExport {
    UInt16 Ordinal;
    String ^  Name; // may be NULL.
    Boolean ExportByOrdinal;
    Int64   VirtualAddress;
    String ^  ForwardedName;

internal:
    static PeExport^ FromMapimg(PH_MAPPED_IMAGE_EXPORTS* exports, ULONG index);
};

public ref struct PeProperties {
    Int16 Machine;

    Int64 ImageBase;
    Int32  SizeOfImage;
    Int64 EntryPoint;

    Int32 Checksum;
    Boolean ChecksumVerified;
    Boolean CorrectChecksum;

    Int16 Subsystem;
    Tuple<Int16, Int16> ^SubsystemVersion;

    Int16 Characteristics;

    UInt64 FileSize;
};

// C# visible class representing a parsed PE file
public ref class PE
{
public:
    PE(_In_ String^ Filepath);
    ~PE();

    // Map the PE, read its headers and verify the checksum by default.
    bool Load();

    // The header checksum is always available. Only use CorrectChecksum when ChecksumVerified is true.
    bool Load(bool verifyChecksum);

    // Identify I386 inputs, including AnyCPU assemblies.
    bool IsWow64Dll();

    // Check for a CLR header.
    bool IsClrDll();

    // Architecture of the input image.
    String^ GetProcessor();
    bool CheckProcessor(String^ ProcessorArch);

    // Return the ApiSetSchema
    ApiSetSchema^ GetApiSetSchema();

    // Return the list of functions exported by the PE
    List<PeExport ^>^ GetExports();

    // Return the list of functions imported by the PE, bundled by Dll name
    List<PeImportDll ^>^ GetImports();

    // Retrieve the manifest embedded within the PE
    // Return an empty string if there is none.
    String^ GetManifest();

    // PE properties parsed from the NT header
    PeProperties ^Properties;

    // Check if the specified file has been successfully parsed as a PE file.
    Boolean LoadSuccessful;

    // Path to PE file.
    String^ Filepath;

protected:
    // Deallocate the native object on the finalizer just in case no destructor is called
    !PE();

private:

    // C++ part interfacing with phlib
    UnmanagedPE * m_Impl;

    // local cache for imports and exports list
    Lazy<List<PeImportDll^>^>^ m_Imports;
    Lazy<List<PeExport^>^>^ m_Exports;

    List<PeExport^>^ GetExportsInternal();
    List<PeImportDll^>^ GetImportsInternal();
};

}
