using Dependencies.ClrPh;
using System.Collections.Frozen;

namespace Dependencies;

/// <summary>DLL names from the live Windows object directories, including sections absent from the registry.</summary>
public static class KnownDlls
{
    private static readonly Lazy<FrozenSet<string>> NativeNames = new(() => Read(wow64: false));
    private static readonly Lazy<FrozenSet<string>> Wow64Names = new(() => Read(wow64: true));

    public static FrozenSet<string> Native => NativeNames.Value;
    public static FrozenSet<string> Wow64 => Wow64Names.Value;

    private static FrozenSet<string> Read(bool wow64) =>
        Phlib.GetKnownDlls(wow64).ToFrozenSet(StringComparer.OrdinalIgnoreCase);
}
