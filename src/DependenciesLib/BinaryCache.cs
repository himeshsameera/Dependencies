using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Dependencies.ClrPh;

namespace Dependencies;

/// <summary>One analysis shares a single read of each path across its workers.</summary>
public sealed class BinaryCache(PeReadOptions options = PeReadOptions.Full)
{
    private readonly ConcurrentDictionary<string, Lazy<PeSnapshot>> binaries = new(StringComparer.OrdinalIgnoreCase);

    public PeSnapshot GetBinary(string path)
    {
        var image = GetSingleFile(path);
        image?.ReadModules();
        return image;
    }

    // Publish the single-file snapshot before following File rows. Even malformed
    // manifests that name each other cannot recursively wait on a cache entry.
    internal PeSnapshot GetSingleFile(string path)
    {
        if (string.IsNullOrEmpty(path))
            return null;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }

        // Reuse a parsed image even if its file has since been replaced or deleted.
        if (binaries.TryGetValue(fullPath, out var cached))
            return cached.Value;
        if (!File.Exists(fullPath))
            return null;

        return binaries.GetOrAdd(fullPath, key => new Lazy<PeSnapshot>(() => Read(key))).Value;
    }

    private PeSnapshot Read(string path)
    {
        var image = PeSnapshot.ReadFile(path, options, this);
        // A failed probe (for example during linking) should be retryable.
        if (image == null)
            binaries.TryRemove(path, out _);
        return image;
    }

    public ModuleResolution ResolveModule(string moduleName)
    {
        var root = GetBinary(Path.Combine(Environment.SystemDirectory, "ntdll.dll"));
        return root == null ? ModuleResolution.Missing : new ModuleResolver(this, root).ResolveImport(moduleName);
    }

    public static bool MatchesImport(PeExport export, string name, int ordinal, bool byOrdinal) =>
        byOrdinal ? export.Ordinal == ordinal : export.Name == name || export.ForwardedName == name;

    public static IEnumerable<(PeImport Import, bool Found)> LookupImports(PeImportDll descriptor, IReadOnlyList<PeExport> exports)
    {
        foreach (var import in descriptor.ImportList)
        {
            bool found = exports.Any(export => MatchesImport(export, import.Name, import.Ordinal, import.ImportByOrdinal));
            yield return (import, found);
        }
    }
}
