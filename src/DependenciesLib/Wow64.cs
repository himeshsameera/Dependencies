namespace Dependencies;

internal static class Wow64
{
    private static readonly string System32 = Environment.SystemDirectory + Path.DirectorySeparatorChar;

    // https://learn.microsoft.com/windows/win32/winprog64/file-system-redirector
    private static readonly string[] ExemptDirectories =
        [@"catroot\", @"catroot2\", @"driverstore\", @"drivers\etc\", @"logfiles\", @"spool\"];

    // The analyzer is 64-bit, so Windows does not redirect its own file opens.
    public static string RedirectSystemPath(string path, string processor)
    {
        if (!string.Equals(processor, "x86", StringComparison.OrdinalIgnoreCase))
            return path;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            // Let the normal file probe handle an invalid import.
            return path;
        }

        var prefixLength = fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            fullPath.StartsWith(@"\\.\", StringComparison.Ordinal) ? 4 : 0;
        if (!fullPath.AsSpan(prefixLength).StartsWith(System32, StringComparison.OrdinalIgnoreCase))
            return path;

        var relative = fullPath.AsSpan(prefixLength + System32.Length);
        foreach (var directory in ExemptDirectories)
        {
            if (relative.StartsWith(directory, StringComparison.OrdinalIgnoreCase))
                return path;
        }
        return fullPath[..prefixLength] + Path.Join(FindPe.GetSystemPath("x86"), relative);
    }
}
