#include "ClrPhlib.h"

using namespace Dependencies;

ClrPh::CLRPH_ARCH ClrPh::Phlib::GetClrPhArch()
{
#if defined(_M_ARM64)
    return ClrPh::CLRPH_ARCH::ARM64;
#elif defined(_M_X64)
    return ClrPh::CLRPH_ARCH::x64;
#else
#error ClrPhlib requires x64 or ARM64.
#endif
}
