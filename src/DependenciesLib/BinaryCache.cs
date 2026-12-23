namespace Dependencies;

/// <summary>Caches one snapshot per path for one analysis. Use one caller at a time.</summary>
public sealed class BinaryCache(PeReadOptions options = PeReadOptions.Full, string manifestRoot = null)
{
    private readonly Dictionary<string, PeSnapshot> binaries = new(StringComparer.OrdinalIgnoreCase);
    private readonly string manifestPath = manifestRoot == null ? null : Path.GetFullPath(manifestRoot);

    public PeSnapshot GetBinary(string path)
    {
        var image = GetSingleFile(path);
        image?.ReadModules();
        return image;
    }

    // Cache the file before following File rows, which can reference the assembly itself.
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
            return cached;
        if (!File.Exists(fullPath))
            return null;

        // During a walk, keep the application manifest on the root and only resource #2 on dependencies.
        var readOptions = options;
        if (manifestPath != null)
            readOptions &= string.Equals(fullPath, manifestPath, StringComparison.OrdinalIgnoreCase)
                ? ~PeReadOptions.IsolationAwareManifest : ~PeReadOptions.Manifest;

        var image = PeSnapshot.ReadFile(fullPath, readOptions, this);
        if (image != null)
            binaries.Add(fullPath, image);
        return image;
    }
}
