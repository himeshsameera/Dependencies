#pragma once
#include <ph.h>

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
