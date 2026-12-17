#pragma once

#include <ph.h>
#include <span>

///////////////////////////////////////////////////////////////////////////////
// ApiSet v2

struct API_SET_VALUE_ENTRY_REDIRECTION_V2 {
    ULONG  NameOffset;
    USHORT NameLength;
    ULONG  ValueOffset;
    USHORT ValueLength;
};

struct API_SET_VALUE_ENTRY_V2 {
    ULONG NumberOfRedirections;
    API_SET_VALUE_ENTRY_REDIRECTION_V2 Redirections[ANYSIZE_ARRAY];
};

struct API_SET_NAMESPACE_ENTRY_V2 {
    ULONG NameOffset;
    ULONG NameLength;
    ULONG DataOffset; // ===> _API_SET_VALUE_ENTRY_V2
};

struct API_SET_NAMESPACE_V2 {
    ULONG Version;
    ULONG Count;
    API_SET_NAMESPACE_ENTRY_V2 Array[ANYSIZE_ARRAY];
};

///////////////////////////////////////////////////////////////////////////////
// ApiSet v4

struct API_SET_VALUE_ENTRY_REDIRECTION_V4 {
    ULONG Flags;
    ULONG NameOffset;
    ULONG NameLength;
    ULONG ValueOffset;
    ULONG ValueLength;
};

struct API_SET_VALUE_ENTRY_V4 {
    ULONG Flags;
    ULONG NumberOfRedirections;
    API_SET_VALUE_ENTRY_REDIRECTION_V4 Redirections[ANYSIZE_ARRAY];
};

struct API_SET_NAMESPACE_ENTRY_V4 {
    ULONG Flags;
    ULONG NameOffset;
    ULONG NameLength;
    ULONG AliasOffset;
    ULONG AliasLength;
    ULONG DataOffset; // ===> _API_SET_VALUE_ENTRY_V4
};

struct API_SET_NAMESPACE_V4 {
    ULONG Version;
    ULONG Size;
    ULONG Flags;
    ULONG Count;
    API_SET_NAMESPACE_ENTRY_V4 Array[ANYSIZE_ARRAY];
};

///////////////////////////////////////////////////////////////////////////////
// ApiSet v6

struct API_SET_NAMESPACE_ENTRY_V6 {
    ULONG Flags;
    ULONG NameOffset;
    ULONG NameLength;
    ULONG HashedLength;
    ULONG ValueOffset;
    ULONG ValueCount;
};

struct API_SET_VALUE_ENTRY_V6 {
    ULONG Flags;
    ULONG NameOffset;
    ULONG NameLength;
    ULONG ValueOffset;
    ULONG ValueLength;
};

struct API_SET_NAMESPACE_V6 {
    ULONG Version;
    ULONG Size;
    ULONG Flags;
    ULONG Count;
    ULONG EntryOffset;
    ULONG HashOffset;
    ULONG HashFactor;
};

///////////////////////////////////////////////////////////////////////////////

struct DEPENDENCIES_API_SET_NAMESPACE {
    union
    {
        ULONG Version;
        API_SET_NAMESPACE_V2 ApiSetNameSpaceV2;
        API_SET_NAMESPACE_V4 ApiSetNameSpaceV4;
        API_SET_NAMESPACE_V6 ApiSetNameSpaceV6;
    };
};

namespace Dependencies::ClrPh {

using namespace System;
using namespace System::Collections::Generic;

// Keep the host list for schema dumps and retain the importer for resolution.
public ref class ApiSetTarget : List<String^>
{
public:
    String^ GetHost(String^ importer)
    {
        String^ host;
        if (!String::IsNullOrEmpty(importer) && hosts->TryGetValue(importer, host))
            return host;

        return hosts->TryGetValue(String::Empty, host) ? host : String::Empty;
    }

internal:
    void AddMapping(String^ importer, String^ host)
    {
        Add(host);
        hosts[importer] = host;
    }

private:
    Dictionary<String^, String^>^ const hosts = gcnew Dictionary<String^, String^>(StringComparer::OrdinalIgnoreCase);
};

public ref class ApiSetSchema abstract
{
public:
    virtual List<KeyValuePair<String^, ApiSetTarget^>>^ GetAll() = 0;
    virtual ApiSetTarget^ Lookup(String^ name) = 0;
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

// Api set schema resolution adapted from https://github.com/zodiacon/WindowsInternals/blob/master/APISetMap/APISetMap.cpp
// References
//      * Windows Internals v7
//      * @aionescu's slides on "Hooking Nirvana" (RECON 2015)
//      * Quarkslab blog posts
//              https://blog.quarkslab.com/runtime-dll-name-resolution-apisetschema-part-i.html
//              https://blog.quarkslab.com/runtime-dll-name-resolution-apisetschema-part-ii.html
struct ApiSetSchemaParser
{
    static ApiSetSchema^ Parse(const DEPENDENCIES_API_SET_NAMESPACE* apiSetMap)
    {
        if (!apiSetMap)
            return gcnew EmptyApiSetSchema();

        switch (apiSetMap->Version)
        {
            case 2: // Win7
                return GetLegacySchema<API_SET_VALUE_ENTRY_V2>(apiSetMap->ApiSetNameSpaceV2);

            case 4: // Win8.1
                return GetLegacySchema<API_SET_VALUE_ENTRY_V4>(apiSetMap->ApiSetNameSpaceV4);

            case 6: // Win10
                return GetV6Schema(&apiSetMap->ApiSetNameSpaceV6);

            default: // unsupported
                return gcnew EmptyApiSetSchema();
        }
    }

private:
    template<typename T>
    static void AddApiSetMapping(ApiSetTarget^ targets, ULONG_PTR base, const T& entry)
    {
        auto importer = gcnew String(reinterpret_cast<PWCHAR>(base + entry.NameOffset), 0, entry.NameLength / sizeof(WCHAR));
        auto host = gcnew String(reinterpret_cast<PWCHAR>(base + entry.ValueOffset), 0, entry.ValueLength / sizeof(WCHAR));
        targets->AddMapping(importer, host);
    }

    template<typename Values, typename Map>
    static ApiSetSchema^ GetLegacySchema(const Map& map)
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

    static ApiSetSchema^ GetV6Schema(const API_SET_NAMESPACE_V6* map)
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
};

} // namespace Dependencies::ClrPh
