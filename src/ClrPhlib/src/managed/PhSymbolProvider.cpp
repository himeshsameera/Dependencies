#include "ClrPhSymbolProvider.h"
#include <llvm/Demangle/Demangle.h>
#include <memory>
#include <msclr/marshal.h>
#include <vcclr.h>

extern "C" char* __cxa_demangle(const char* name, char* buffer, size_t* length, int* status);

PhSymbolProvider::PhSymbolProvider() : provider(PhCreateSymbolProvider(nullptr))
{
}

PhSymbolProvider::~PhSymbolProvider()
{
    this->!PhSymbolProvider();
}

PhSymbolProvider::!PhSymbolProvider()
{
    if (provider)
    {
        PhDereferenceObject(provider);
        provider = nullptr;
    }
}

String^ PhSymbolProvider::UndecorateNamePh(String^ decoratedName)
{
    if (!provider || String::IsNullOrEmpty(decoratedName))
        return String::Empty;

    pin_ptr<const wchar_t> name = PtrToStringChars(decoratedName);
    auto symbol = PhUndecorateSymbolName(provider, const_cast<PWSTR>(name));
    if (!symbol)
        return String::Empty;

    auto result = gcnew String(symbol->Buffer);
    PhDereferenceObject(symbol);
    return result == decoratedName ? String::Empty : result;
}

Tuple<CLRPH_DEMANGLER, String^>^ PhSymbolProvider::UndecorateName(String^ decoratedName)
{
    using Result = Tuple<CLRPH_DEMANGLER, String^>;
    if (!provider || String::IsNullOrEmpty(decoratedName))
        return gcnew Result(CLRPH_DEMANGLER::None, String::Empty);

    msclr::interop::marshal_context context;
    auto name = context.marshal_as<const char*>(decoratedName);

    // All three demanglers allocate their results with malloc.
    int status;
    std::unique_ptr<char, decltype(&free)> result(__cxa_demangle(name, nullptr, nullptr, &status), &free);
    if (status == 0 && result)
        return gcnew Result(CLRPH_DEMANGLER::Demumble, gcnew String(result.get()));

    if (decoratedName->StartsWith("_Z", StringComparison::OrdinalIgnoreCase))
    {
        result.reset(llvm::itaniumDemangle(name, nullptr, nullptr, &status));
        if (status == 0 && result)
            return gcnew Result(CLRPH_DEMANGLER::LLVMItanium, gcnew String(result.get()));
    }

    auto microsoft = UndecorateNamePh(decoratedName);
    if (microsoft->Length != 0)
        return gcnew Result(CLRPH_DEMANGLER::Microsoft, microsoft);

    result.reset(llvm::microsoftDemangle(name, nullptr, nullptr, &status));
    if (status == 0 && result)
        return gcnew Result(CLRPH_DEMANGLER::LLVMMicrosoft, gcnew String(result.get()));

    return gcnew Result(CLRPH_DEMANGLER::None, String::Empty);
}
