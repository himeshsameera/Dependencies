using Dependencies.ClrPh;
using NUnit.Framework;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class DemanglerTests
{
    [TestCase("??1type_info@@UEAA@XZ", "public: virtual __cdecl type_info::~type_info(void)")]
    [TestCase("?setbuf@strstreambuf@@UEAAPEAVstreambuf@@PEADH@Z", "public: virtual class streambuf * __cdecl strstreambuf::setbuf(char *, int)")]
    [TestCase("?CreateXBaby@XProvider@DirectUI@@UEAAJPEAVIXElementCP@2@PEAUHWND__@@PEAVElement@2@PEAKPEAPEAUIXBaby@2@@Z", "public: virtual long __cdecl DirectUI::XProvider::CreateXBaby(class DirectUI::IXElementCP *, struct HWND__*, class DirectUI::Element *, unsigned long *, struct DirectUI::IXBaby **)")]
    [TestCase("??0exception@@QEAA@AEBQEBDH@Z", "public: __cdecl exception::exception(char const *const &, int)")]
    [TestCase("?what@exception@@UEBAPEBDXZ", "public: virtual char const * __cdecl exception::what(void) const")]
    [TestCase("?_Execute_once@std@@YAHAEAUonce_flag@1@P6AHPEAX1PEAPEAX@Z1@Z", "int __cdecl std::_Execute_once(struct std::once_flag &, int (__cdecl *)(void *, void *, void **), void *)")]
    [TestCase("?swap@?$basic_streambuf@_WU?$char_traits@_W@std@@@std@@IEAAXAEAV12@@Z", "protected: void __cdecl std::basic_streambuf<wchar_t, struct std::char_traits<wchar_t>>::swap(class std::basic_streambuf<wchar_t, struct std::char_traits<wchar_t>> &)")]
    [TestCase("_Z3foov", "foo()")]
    [TestCase("._Z3foov", ".foo()")]
    [TestCase("_RNvC3foo3bar", "foo::bar")]
    [TestCase("_Dmain", "D main")]
    public void DemanglesKnownSymbols(string decoratedName, string expectedName)
    {
        Assert.That(SymbolDemangler.UndecorateName(decoratedName), Is.EqualTo(expectedName));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("DllCanUnloadNow")]
    [TestCase("i")]
    [TestCase("?")]
    [TestCase("_Z3")]
    public void UnrecognizedNamesHaveNoDisplayOverride(string name)
    {
        Assert.That(SymbolDemangler.UndecorateName(name), Is.Empty);
    }
}
