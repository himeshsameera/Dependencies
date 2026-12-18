using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Dependencies.ClrPh;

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

    Dependencies = ImportModules | Manifest | ManagedReferences,
    Full = Imports | Exports | Manifest | ManagedReferences | VerifyChecksum
}

/// <summary>Parsed metadata that outlives the file and its mapping.</summary>
public sealed class PeSnapshot
{
    public string Filepath { get; }
    public PeProperties Properties { get; }
    public string Processor { get; }
    public bool IsClr { get; }
    public IReadOnlyList<PeImportDll> Imports { get; }
    public IReadOnlyList<PeExport> Exports { get; }
    public string Manifest { get; }
    public ApiSetSchema ApiSetSchema { get; }
    public string AssemblyName { get; }
    public string AssemblyFullName { get; }
    public IReadOnlyList<ManagedAssemblyReference> AssemblyReferences { get; } = [];
    public IReadOnlyList<string> ModuleReferences { get; } = [];
    public IReadOnlyList<ManagedAssemblyFile> AssemblyFiles => assemblyFiles?.Value ?? [];

    internal bool IsAnyCpu { get; }
    internal bool IsAnyCpuNetmodule => IsAnyCpu && IsNetmodule;
    internal Version MscorlibVersion => AssemblyReferences.FirstOrDefault(
        reference => reference.Name.Equals("mscorlib", StringComparison.OrdinalIgnoreCase))?.Version;
    private bool IsNetmodule { get; }
    private readonly Lazy<IReadOnlyList<ManagedAssemblyFile>> assemblyFiles;

    public IEnumerable<string> ExternalModules =>
        ModuleReferences.Where(name => FindPe.IsExternalModuleReference(AssemblyName, name));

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
        Processor = reader.GetProcessor();
        IsClr = reader.IsClrDll();
        Imports = (options & (PeReadOptions.ImportModules | PeReadOptions.Imports)) != 0
            ? reader.GetImports(options.HasFlag(PeReadOptions.Imports)).AsReadOnly() : [];
        Exports = options.HasFlag(PeReadOptions.Exports) ? reader.GetExports().AsReadOnly() : [];
        Manifest = options.HasFlag(PeReadOptions.Manifest) ? reader.GetManifest() : "";
        if (options.HasFlag(PeReadOptions.ApiSetSchema))
            ApiSetSchema = reader.GetApiSetSchema();

        if (!IsClr || !options.HasFlag(PeReadOptions.ManagedReferences) ||
            ManagedMetadata.Read(stream) is not { } metadata)
            return;

        AssemblyName = metadata.AssemblyName;
        AssemblyFullName = metadata.AssemblyFullName;
        IsAnyCpu = metadata.IsAnyCpu;
        IsNetmodule = AssemblyName == null;
        AssemblyReferences = metadata.AssemblyReferences.AsReadOnly();
        ModuleReferences = metadata.ModuleReferences.AsReadOnly();
        if (metadata.AssemblyFiles.Count > 0)
            assemblyFiles = new(() => ReadModules(metadata, cache ?? new BinaryCache(options)));
    }

    // Both entry points finish merging the module references before exposing the snapshot.
    internal void ReadModules() => _ = assemblyFiles?.Value;

    private static IReadOnlyList<ManagedAssemblyFile> ReadModules(ManagedMetadata metadata, BinaryCache cache)
    {
        var files = new List<ManagedAssemblyFile>();
        foreach (string path in metadata.AssemblyFiles)
        {
            var part = cache.GetSingleFile(path) is { IsNetmodule: true } module ? module : null;
            files.Add(new(path, part));
            if (part == null)
                continue;

            metadata.AssemblyReferences.AddRange(part.AssemblyReferences);
            metadata.ModuleReferences.AddRange(part.ModuleReferences);
        }
        return files.AsReadOnly();
    }
}
