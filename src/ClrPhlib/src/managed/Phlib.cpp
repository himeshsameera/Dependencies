#include "ClrPhlib.h"
#include "ApiSet.h"
#include <phnative.h>
#include <ntpsapi.h>

using namespace Dependencies::ClrPh;

static BOOLEAN NTAPI AddKnownDll(PPH_STRINGREF name, PPH_STRINGREF type, PVOID context)
{
    static PH_STRINGREF section = { sizeof(L"Section") - sizeof(UNICODE_NULL), const_cast<PWSTR>(L"Section") };
    if (PhCompareStringRef(&section, type, TRUE) == 0)
    {
        auto result = *static_cast<List<String^>^*>(context);
        result->Add(gcnew String(name->Buffer, 0, static_cast<int>(name->Length / sizeof(WCHAR))));
    }
    return TRUE;
}

static List<String^>^ BuildKnownDllList(const wchar_t* directory)
{
    auto result = gcnew List<String^>();
    UNICODE_STRING name;
    RtlInitUnicodeString(&name, directory);
    OBJECT_ATTRIBUTES attributes;
    InitializeObjectAttributes(&attributes, &name, 0, nullptr, nullptr);

    HANDLE handle;
    if (NT_SUCCESS(NtOpenDirectoryObject(&handle, DIRECTORY_QUERY, &attributes)))
    {
        PhEnumDirectoryObjects(handle, AddKnownDll, &result);
        NtClose(handle);
        result->Sort();
    }
    return result;
}

bool Phlib::InitializePhLib()
{
    if (KnownDll64List != nullptr)
        return true;
    if (!NT_SUCCESS(PhInitializePhLib()))
        return false;

    KnownDll32List = BuildKnownDllList(L"\\KnownDlls32");
    KnownDll64List = BuildKnownDllList(L"\\KnownDlls");
    return true;
}

List<String^>^ Phlib::GetKnownDlls(bool wow64Dlls)
{
    return wow64Dlls ? KnownDll32List : KnownDll64List;
}

static const DEPENDENCIES_API_SET_NAMESPACE* GetApiSetNamespace()
{
    PROCESS_BASIC_INFORMATION process{};
    if (!NT_SUCCESS(NtQueryInformationProcess(GetCurrentProcess(), ProcessBasicInformation,
        &process, sizeof(process), nullptr)))
        return nullptr;

    return reinterpret_cast<const DEPENDENCIES_API_SET_NAMESPACE*>(process.PebBaseAddress->ApiSetMap);
}

void ApiSetTarget::AddMapping(String^ importer, String^ host)
{
    Add(host);
    hosts[importer] = host;
}

String^ ApiSetTarget::GetHost(String^ importer)
{
    String^ host;
    if (!String::IsNullOrEmpty(importer) && hosts->TryGetValue(importer, host))
        return host;

    return hosts->TryGetValue(String::Empty, host) ? host : String::Empty;
}

template<typename T>
static void AddApiSetMapping(ApiSetTarget^ targets, ULONG_PTR base, const T& entry)
{
    auto importer = gcnew String(reinterpret_cast<PWCHAR>(base + entry.NameOffset), 0, entry.NameLength / sizeof(WCHAR));
    auto host = gcnew String(reinterpret_cast<PWCHAR>(base + entry.ValueOffset), 0, entry.ValueLength / sizeof(WCHAR));
    targets->AddMapping(importer, host);
}

struct ApiSetSchemaImpl
{
    static ApiSetSchema^ ParseApiSetSchema(DEPENDENCIES_API_SET_NAMESPACE const * apiSetMap);

private:
    template<typename Values, typename Map>
    static ApiSetSchema^ GetLegacySchema(const Map& map);
    static ApiSetSchema^ GetApiSetSchemaV6(API_SET_NAMESPACE_V6 const * map);
};

private ref class EmptyApiSetSchema sealed : ApiSetSchema
{
public:
    List<KeyValuePair<String^, ApiSetTarget^>>^ GetAll() override { return gcnew List<KeyValuePair<String^, ApiSetTarget^>>(); }
    ApiSetTarget^ Lookup(String^) override { return nullptr; }
};

private ref class V2V4ApiSetSchema sealed : ApiSetSchema
{
public:
    List<KeyValuePair<String^, ApiSetTarget^>>^ const All = gcnew List<KeyValuePair<String^, ApiSetTarget^>>();

    List<KeyValuePair<String^, ApiSetTarget^>>^ GetAll() override { return All; }
    ApiSetTarget^ Lookup(String^ name) override
    {
        if (!name->StartsWith("api-", StringComparison::OrdinalIgnoreCase))
            return nullptr;

        // V2 and V4 omit the prefix and store the contracts in alphabetical order.
        name = name->Substring(4)->ToLowerInvariant();
        auto min = 0;
        auto max = All->Count - 1;
        while (min <= max)
        {
            auto const cur = (min + max) / 2;
            auto pair = All[cur];

            if (name->StartsWith(pair.Key, StringComparison::Ordinal))
                return pair.Value;

            if (String::CompareOrdinal(name, pair.Key) < 0)
                max = cur - 1;
            else
                min = cur + 1;
        }
        return nullptr;
    }
};

template<typename Values, typename Map>
ApiSetSchema^ ApiSetSchemaImpl::GetLegacySchema(const Map& map)
{
    const auto base = reinterpret_cast<ULONG_PTR>(&map);
    auto schema = gcnew V2V4ApiSetSchema();
    for (const auto& entry : std::span(map.Array, map.Count))
    {
        auto targets = gcnew ApiSetTarget();
        const auto* values = reinterpret_cast<const Values*>(base + entry.DataOffset);
        for (const auto& redirect : std::span(values->Redirections, values->NumberOfRedirections))
            AddApiSetMapping(targets, base, redirect);

        auto name = gcnew String(reinterpret_cast<PWCHAR>(base + entry.NameOffset), 0, entry.NameLength / sizeof(WCHAR));
        schema->All->Add(KeyValuePair<String^, ApiSetTarget^>(name->ToLowerInvariant(), targets));
    }
    return schema;
}

private ref class V6ApiSetSchema sealed : ApiSetSchema
{
public:
    List<KeyValuePair<String^, ApiSetTarget^>>^ const All = gcnew List<KeyValuePair<String^, ApiSetTarget^>>();
    Dictionary<String^, ApiSetTarget^>^ const TargetsByHashName = gcnew Dictionary<String^, ApiSetTarget^>(StringComparer::OrdinalIgnoreCase);

    List<KeyValuePair<String^, ApiSetTarget^>>^ GetAll() override { return All; }
    ApiSetTarget^ Lookup(String^ name) override
    {
        // V6 hashes the contract up to, but excluding, the final revision.
        // Different versions of a contract need not be in lexical order.
        auto const revision = name->LastIndexOf(L'-');
        if (revision < 0)
            return nullptr;

        ApiSetTarget^ targets;
        return TargetsByHashName->TryGetValue(name->Substring(0, revision), targets) ? targets : nullptr;
    }
};

ApiSetSchema^ ApiSetSchemaImpl::GetApiSetSchemaV6(API_SET_NAMESPACE_V6 const * const map)
{
    auto const base = reinterpret_cast<ULONG_PTR>(map);
    auto const schema = gcnew V6ApiSetSchema();
    const auto* entries = reinterpret_cast<const API_SET_NAMESPACE_ENTRY_V6*>(base + map->EntryOffset);
    for (const auto& entry : std::span(entries, map->Count))
    {
        auto targets = gcnew ApiSetTarget();
        const auto* values = reinterpret_cast<const API_SET_VALUE_ENTRY_V6*>(base + entry.ValueOffset);
        for (const auto& value : std::span(values, entry.ValueCount))
            AddApiSetMapping(targets, base, value);

        const auto* buffer = reinterpret_cast<const WCHAR*>(base + entry.NameOffset);
        auto name = gcnew String(buffer, 0, entry.NameLength / sizeof(WCHAR));
        auto hashName = gcnew String(buffer, 0, entry.HashedLength / sizeof(WCHAR));
        schema->All->Add(KeyValuePair<String^, ApiSetTarget^>(name->ToLowerInvariant(), targets));
        schema->TargetsByHashName[hashName] = targets;
    }
    return schema;
}

ApiSetSchema^ Phlib::GetApiSetSchema()
{
    // Api set schema resolution adapted from https://github.com/zodiacon/WindowsInternals/blob/master/APISetMap/APISetMap.cpp
    // References :
    //      * Windows Internals v7
    //      * @aionescu's slides on "Hooking Nirvana" (RECON 2015)
    //      * Quarkslab blog posts :
    //              https://blog.quarkslab.com/runtime-dll-name-resolution-apisetschema-part-i.html
    //              https://blog.quarkslab.com/runtime-dll-name-resolution-apisetschema-part-ii.html
    return ApiSetSchemaImpl::ParseApiSetSchema(GetApiSetNamespace());
}

ApiSetSchema^ PeReader::GetApiSetSchema()
{
    if (!m_Impl || !m_Impl->loaded)
        return gcnew EmptyApiSetSchema();

    const auto& mappedImage = m_Impl->image;
    for (auto n = 0u; n < mappedImage.NumberOfSections; ++n)
    {
        IMAGE_SECTION_HEADER const & section = mappedImage.Sections[n];
        if (strncmp(".apiset", reinterpret_cast<char const*>(section.Name), IMAGE_SIZEOF_SHORT_NAME) == 0)
            return ApiSetSchemaImpl::ParseApiSetSchema(reinterpret_cast<const DEPENDENCIES_API_SET_NAMESPACE*>(PTR_ADD_OFFSET(mappedImage.ViewBase, section.PointerToRawData)));
    }
    return gcnew EmptyApiSetSchema();
}

ApiSetSchema^ ApiSetSchemaImpl::ParseApiSetSchema(DEPENDENCIES_API_SET_NAMESPACE const * const apiSetMap)
{
    // Check the returned api namespace is correct
    if (!apiSetMap)
        return gcnew EmptyApiSetSchema();

    switch (apiSetMap->Version)
    {
        case 2: // Win7
            return GetLegacySchema<API_SET_VALUE_ENTRY_V2>(apiSetMap->ApiSetNameSpaceV2);

        case 4: // Win8.1
            return GetLegacySchema<API_SET_VALUE_ENTRY_V4>(apiSetMap->ApiSetNameSpaceV4);

        case 6: // Win10
            return GetApiSetSchemaV6(&apiSetMap->ApiSetNameSpaceV6);

        default: // unsupported
            return gcnew EmptyApiSetSchema();
    }
}
