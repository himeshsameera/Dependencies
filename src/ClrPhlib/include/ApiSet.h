#pragma once

#include <ph.h>
#include <span>

///////////////////////////////////////////////////////////////////////////////
// ApiSet v2

struct API_SET_VALUE_ENTRY_REDIRECTION_V2 final {
    ULONG  NameOffset;
    USHORT NameLength;
    ULONG  ValueOffset;
    USHORT ValueLength;
};

struct API_SET_VALUE_ENTRY_V2 final {
    using Redirection = API_SET_VALUE_ENTRY_REDIRECTION_V2;
    ULONG NumberOfRedirections;
};

struct API_SET_NAMESPACE_ENTRY_V2 final {
    ULONG NameOffset;
    ULONG NameLength;
    ULONG DataOffset; // ===> _API_SET_VALUE_ENTRY_V2
};

struct API_SET_NAMESPACE_V2 final {
    using Entry = API_SET_NAMESPACE_ENTRY_V2;
    ULONG Version;
    ULONG Count;
};

///////////////////////////////////////////////////////////////////////////////
// ApiSet v4

// The pinned phnt header defines the v6 layout. Its value record is also used in v4.
static_assert(sizeof(API_SET_VALUE_ENTRY) == 5 * sizeof(ULONG));

struct API_SET_VALUE_ENTRY_V4 final {
    using Redirection = API_SET_VALUE_ENTRY;
    ULONG Flags;
    ULONG NumberOfRedirections;
};

struct API_SET_NAMESPACE_ENTRY_V4 final {
    ULONG Flags;
    ULONG NameOffset;
    ULONG NameLength;
    ULONG AliasOffset;
    ULONG AliasLength;
    ULONG DataOffset; // ===> _API_SET_VALUE_ENTRY_V4
};

struct API_SET_NAMESPACE_V4 final {
    using Entry = API_SET_NAMESPACE_ENTRY_V4;
    ULONG Version;
    ULONG Size;
    ULONG Flags;
    ULONG Count;
};

///////////////////////////////////////////////////////////////////////////////

namespace Dependencies::ClrPh {

using namespace System;
using namespace System::Collections::Generic;

// Keep the host list for schema dumps and retain the importer for resolution.
public ref class ApiSetTarget sealed : List<String^>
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
struct ApiSetSchemaParser final
{
    static ApiSetSchema^ Parse(std::span<const BYTE> data)
    {
        try
        {
            ApiSetSchemaParser reader{data};
            const auto version = reader.Read<ULONG>(0).front();
            if (version == 2)
                return reader.GetLegacySchema<API_SET_NAMESPACE_V2, API_SET_VALUE_ENTRY_V2>();

            if (version == 4 || version == 6)
            {
                // V4 and V6 specify their own length, which can exclude section padding.
                const auto size = reader.Read<ULONG>(sizeof(ULONG)).front();
                reader.bytes = reader.Read<BYTE>(0, size);
                if (version == 4)
                    return reader.GetLegacySchema<API_SET_NAMESPACE_V4, API_SET_VALUE_ENTRY_V4>();
                return reader.GetV6Schema();
            }
        }
        catch (BadImageFormatException^)
        {
            // Never expose a partially parsed schema.
        }
        return gcnew EmptyApiSetSchema();
    }

private:
    std::span<const BYTE> bytes;

    explicit ApiSetSchemaParser(std::span<const BYTE> data) : bytes(data) {}

    template<typename T>
    std::span<const T> Read(size_t offset, size_t count = 1) const
    {
        // Check before adding the offset or multiplying an untrusted element count.
        if (offset > bytes.size() || count > (bytes.size() - offset) / sizeof(T) ||
            reinterpret_cast<ULONG_PTR>(bytes.data() + offset) % alignof(T) != 0)
            throw gcnew BadImageFormatException();
        return {reinterpret_cast<const T*>(bytes.data() + offset), count};
    }

    String^ ReadString(ULONG offset, ULONG length) const
    {
        if (length % sizeof(WCHAR) != 0)
            throw gcnew BadImageFormatException();
        const auto text = Read<WCHAR>(offset, length / sizeof(WCHAR));
        return text.empty() ? String::Empty : gcnew String(text.data(), 0, static_cast<int>(text.size()));
    }

    template<typename T>
    void AddApiSetMapping(ApiSetTarget^ targets, const T& entry) const
    {
        auto importer = ReadString(entry.NameOffset, entry.NameLength);
        auto host = ReadString(entry.ValueOffset, entry.ValueLength);
        targets->AddMapping(importer, host);
    }

    template<typename Map, typename Values>
    ApiSetSchema^ GetLegacySchema() const
    {
        const auto& map = Read<Map>(0).front();
        auto schema = gcnew V2V4ApiSetSchema();
        for (const auto& entry : Read<typename Map::Entry>(sizeof(Map), map.Count))
        {
            auto targets = gcnew ApiSetTarget();
            const auto& values = Read<Values>(entry.DataOffset).front();
            for (const auto& redirect : Read<typename Values::Redirection>(
                entry.DataOffset + sizeof(Values), values.NumberOfRedirections))
                AddApiSetMapping(targets, redirect);

            auto name = ReadString(entry.NameOffset, entry.NameLength);
            schema->All->Add(KeyValuePair<String^, ApiSetTarget^>(name->ToLowerInvariant(), targets));
        }
        return schema;
    }

    ApiSetSchema^ GetV6Schema() const
    {
        const auto& map = Read<API_SET_NAMESPACE>(0).front();
        auto const schema = gcnew V6ApiSetSchema();
        for (const auto& entry : Read<API_SET_NAMESPACE_ENTRY>(map.EntryOffset, map.Count))
        {
            if (entry.HashedLength > entry.NameLength)
                throw gcnew BadImageFormatException();
            auto targets = gcnew ApiSetTarget();
            for (const auto& value : Read<API_SET_VALUE_ENTRY>(entry.ValueOffset, entry.ValueCount))
                AddApiSetMapping(targets, value);

            auto name = ReadString(entry.NameOffset, entry.NameLength);
            auto hashName = ReadString(entry.NameOffset, entry.HashedLength);
            schema->All->Add(KeyValuePair<String^, ApiSetTarget^>(name->ToLowerInvariant(), targets));
            schema->TargetsByHashName[hashName] = targets;
        }
        return schema;
    }
};

} // namespace Dependencies::ClrPh
