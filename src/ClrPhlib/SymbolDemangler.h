#pragma once

#include <llvm/Demangle/Demangle.h>
#include <vcclr.h>

namespace Dependencies::ClrPh {

using namespace System;

public ref class SymbolDemangler abstract sealed
{
public:
    static String^ UndecorateName(String^ decoratedName)
    {
        if (String::IsNullOrEmpty(decoratedName))
            return String::Empty;

        // LLVM accepts MSVC names, underscore-prefixed encodings, and leading dots (including RTTI).
        const auto first = decoratedName[0];
        if (first != L'?' && first != L'_' && first != L'.')
            return String::Empty;

        auto bytes = Text::Encoding::UTF8->GetBytes(decoratedName);
        pin_ptr<Byte> data = &bytes[0];
        std::string_view name(reinterpret_cast<const char*>(data), bytes->Length);
        auto result = llvm::demangle(name);
        return result == name ? String::Empty :
            Text::Encoding::UTF8->GetString(reinterpret_cast<Byte*>(result.data()), static_cast<int>(result.size()));
    }
};

}
