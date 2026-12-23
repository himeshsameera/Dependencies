using Dependencies.ClrPh;
using System.Reflection.PortableExecutable;

namespace Dependencies;

[Flags]
public enum PeReadOptions
{
    Headers = 0,
    ImportModules = 1,
    Imports = 2,
    Exports = 4,
    Manifest = 8,
    ManagedReferences = 16,
    ApiSetSchema = 32,
    VerifyChecksum = 64,
    IsolationAwareManifest = 128,

    Dependencies = ImportModules | Manifest | IsolationAwareManifest | ManagedReferences,
    Full = Imports | Exports | Manifest | IsolationAwareManifest | ManagedReferences | VerifyChecksum
}

/// <summary>Parsed metadata that outlives the file and its mapping.</summary>
public sealed class PeSnapshot
{
    public string Filepath { get; }
    public PeProperties Properties { get; }
    public Machine Machine => (Machine)Properties.Machine;
    public string Processor => Machine switch
    {
        Machine.I386 => "x86",
        Machine.ArmThumb2 => "arm",
        Machine.Arm64 => "arm64",
        Machine.Amd64 => "amd64",
        _ => "unknown"
    };
    public bool IsClr { get; }
    public bool HasManagedMetadataError { get; }
    public IReadOnlyList<PeImportDll> Imports { get; }
    public IReadOnlyList<PeExport> Exports { get; }
    public string Manifest { get; }
    public ApiSetSchema ApiSetSchema { get; }
    public string AssemblyName { get; }
    public string AssemblyFullName { get; }
    // Metadata dumps include all readable parts. Dependency resolution filters them for the host.
    public IReadOnlyList<ManagedAssemblyReference> AssemblyReferences => GetAssemblyReferences(null);
    public IReadOnlyList<string> ModuleReferences => GetReferences(null, image => image.moduleReferences);
    public IReadOnlyList<ManagedAssemblyFile> AssemblyFiles => assemblyFiles?.Value ?? [];

    internal string IsolationAwareManifest { get; }
    internal AssemblyIdentity StrongName { get; }
    internal Version AssemblyVersion { get; }
    internal bool IsAnyCpu { get; }
    internal bool IsNetmodule { get; }
    internal Version MscorlibVersion => GetMscorlibVersion(DefaultProcessor);
    internal Version GetMscorlibVersion(string processor) => GetAssemblyReferences(processor).FirstOrDefault(
        reference => reference.Name.Equals("mscorlib", StringComparison.OrdinalIgnoreCase))?.Version;
    private readonly IReadOnlyList<ManagedAssemblyReference> assemblyReferences = [];
    private readonly IReadOnlyList<string> moduleReferences = [];
    private readonly Lazy<IReadOnlyList<ManagedAssemblyFile>> assemblyFiles;
    private string DefaultProcessor => assemblyFiles == null ? Processor : FindPe.GetTargetProcessor(this);

    public bool SupportsProcessor(string processor, bool allowAnyCpu) =>
        Processor == processor || (processor == "amd64" && Properties.IsArm64X) || (allowAnyCpu && IsAnyCpu);

    public IEnumerable<string> ExternalModules => GetExternalModules(DefaultProcessor);

    public IEnumerable<string> GetExternalModules(string processor) =>
        GetReferences(processor, image => image.moduleReferences)
            .Where(name => FindPe.IsExternalModuleReference(AssemblyName, name));

    internal IReadOnlyList<ManagedAssemblyReference> GetAssemblyReferences(string processor) =>
        GetReferences(processor, image => image.assemblyReferences);

    private IReadOnlyList<T> GetReferences<T>(string processor, Func<PeSnapshot, IReadOnlyList<T>> select)
    {
        var own = select(this);
        if (assemblyFiles == null)
            return own;

        var references = new List<T>(own);
        foreach (var file in AssemblyFiles)
        {
            if (file.Module is { } part && (processor == null || part.SupportsProcessor(processor, allowAnyCpu: true)))
                references.AddRange(select(part));
        }
        return references.AsReadOnly();
    }

    public static PeSnapshot Read(string path, PeReadOptions options = PeReadOptions.Full)
    {
        var image = ReadFile(path, options, null);
        image?.ReadModules();
        return image;
    }

    internal static PeSnapshot ReadFile(string path, PeReadOptions options, BinaryCache cache)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new PeReader(stream, options.HasFlag(PeReadOptions.VerifyChecksum));
            return reader.Properties == null ? null : new PeSnapshot(stream, reader, options, cache);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file may be locked or have disappeared during a rebuild.
            return null;
        }
    }

    private PeSnapshot(FileStream stream, PeReader reader, PeReadOptions options, BinaryCache cache)
    {
        Filepath = stream.Name;
        Properties = reader.Properties;
        IsClr = reader.IsClrDll();
        Imports = (options & (PeReadOptions.ImportModules | PeReadOptions.Imports)) != 0
            ? reader.GetImports(options.HasFlag(PeReadOptions.Imports)).AsReadOnly() : [];
        Exports = options.HasFlag(PeReadOptions.Exports) ? reader.GetExports().AsReadOnly() : [];
        Manifest = options.HasFlag(PeReadOptions.Manifest) ? reader.GetManifest() : "";
        // Only ISOLATIONAWARE_MANIFEST_RESOURCE_ID governs a DLL's static imports.
        IsolationAwareManifest = options.HasFlag(PeReadOptions.IsolationAwareManifest) ? reader.GetManifest(2) : "";
        if (options.HasFlag(PeReadOptions.ApiSetSchema))
            ApiSetSchema = reader.GetApiSetSchema();

        if (!IsClr || !options.HasFlag(PeReadOptions.ManagedReferences))
            return;

        if (ManagedMetadata.Read(stream) is not { } metadata)
        {
            HasManagedMetadataError = true;
            return;
        }

        AssemblyName = metadata.AssemblyName;
        AssemblyFullName = metadata.AssemblyFullName;
        AssemblyVersion = metadata.AssemblyVersion;
        StrongName = metadata.StrongName;
        IsAnyCpu = metadata.IsAnyCpu;
        IsNetmodule = AssemblyName == null;
        assemblyReferences = metadata.AssemblyReferences.AsReadOnly();
        moduleReferences = metadata.ModuleReferences.AsReadOnly();
        if (metadata.AssemblyFiles.Count > 0)
            assemblyFiles = new(() => ReadModules(metadata, cache ?? new BinaryCache(options)), isThreadSafe: false);
    }

    // Both entry points snapshot the files before exposing the assembly.
    internal void ReadModules() => _ = assemblyFiles?.Value;

    private static IReadOnlyList<ManagedAssemblyFile> ReadModules(ManagedMetadata metadata, BinaryCache cache)
    {
        var files = new List<ManagedAssemblyFile>();
        foreach (var path in metadata.AssemblyFiles)
        {
            var part = cache.GetSingleFile(path) is { IsNetmodule: true } module ? module : null;
            files.Add(new(path, part));
        }
        return files.AsReadOnly();
    }
}
