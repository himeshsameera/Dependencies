using Dependencies.ClrPh;
using System.Collections.Concurrent;

namespace Dependencies;

/// <summary>One analysis shares a single read of each path across its workers.</summary>
public sealed class BinaryCache(PeReadOptions options = PeReadOptions.Full, string manifestRoot = null)
{
    private readonly ConcurrentDictionary<string, Lazy<PeSnapshot>> binaries = new(StringComparer.OrdinalIgnoreCase);
    private readonly string manifestPath = manifestRoot == null ? null : Path.GetFullPath(manifestRoot);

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
        // During a walk, keep the application manifest on the root and only resource #2 on dependencies.
        var readOptions = options;
        if (manifestPath != null)
            readOptions &= string.Equals(path, manifestPath, StringComparison.OrdinalIgnoreCase)
                ? ~PeReadOptions.IsolationAwareManifest : ~PeReadOptions.Manifest;
        var image = PeSnapshot.ReadFile(path, readOptions, this);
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
            var found = exports.Any(export => MatchesImport(export, import.Name, import.Ordinal, import.ImportByOrdinal));
            yield return (import, found);
        }
    }
}
