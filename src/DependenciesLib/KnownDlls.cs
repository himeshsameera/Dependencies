using NtApiDotNet;
using System.Collections.Frozen;

namespace Dependencies;

/// <summary>DLL names from the live Windows object directories, including sections absent from the registry.</summary>
public static class KnownDlls
{
    public static FrozenSet<string> Native { get; } = Read(@"\KnownDlls");
    public static FrozenSet<string> Wow64 { get; } = Read(@"\KnownDlls32");

    private static FrozenSet<string> Read(string path)
    {
        try
        {
            using var directory = NtDirectory.Open(path, null, DirectoryAccessRights.Query);
            return directory.Query()
                .Where(entry => entry.NtTypeName.Equals("Section", StringComparison.OrdinalIgnoreCase))
                .Select(entry => entry.Name)
                .ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (NtException)
        {
            // The object directory may be unavailable, e.g. on systems without WOW64.
            return FrozenSet.Create<string>(StringComparer.OrdinalIgnoreCase);
        }
    }
}
