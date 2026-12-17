#include <llvm/Demangle/Demangle.h>
#include <vcclr.h>

using namespace System;

namespace Dependencies::ClrPh {

public ref class SymbolDemangler abstract sealed
{
public:
    static String^ UndecorateName(String^ decoratedName)
    {
        if (String::IsNullOrEmpty(decoratedName))
            return String::Empty;

        auto bytes = Text::Encoding::UTF8->GetBytes(decoratedName);
        pin_ptr<Byte> data = &bytes[0];
        std::string_view name(reinterpret_cast<const char*>(data), bytes->Length);
        auto result = llvm::demangle(name);
        // LLVM returns the input unchanged for unrecognized names.
        return result == name ? String::Empty :
            Text::Encoding::UTF8->GetString(reinterpret_cast<Byte*>(result.data()), static_cast<int>(result.size()));
    }
};

}
