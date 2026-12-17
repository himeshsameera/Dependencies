#pragma once

#include "ClrPhlib.h"
#include <symprv.h>

using namespace Dependencies::ClrPh;

public ref class PhSymbolProvider sealed
{
public:
    PhSymbolProvider();
    ~PhSymbolProvider();

    Tuple<CLRPH_DEMANGLER, String^>^ UndecorateName(String^ decoratedName);

private:
    !PhSymbolProvider();
    String^ UndecorateNamePh(String^ decoratedName);
    PPH_SYMBOL_PROVIDER provider;
};
