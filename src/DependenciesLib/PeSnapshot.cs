using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Dependencies.ClrPh;
using Mono.Cecil;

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

/// <summary>Parsed metadata from one open file. No mapping or Cecil module escapes the read.</summary>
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
    public IReadOnlyList<AssemblyNameReference> AssemblyReferences { get; } = [];
    public IReadOnlyList<ModuleReference> ModuleReferences { get; } = [];

    internal bool IsAnyCpu { get; }
    internal bool IsAnyCpuNetmodule { get; }
    private readonly string assemblyName;

    public IEnumerable<ModuleReference> ExternalModules =>
        ModuleReferences.Where(reference => FindPe.IsExternalModuleReference(assemblyName, reference.Name));

    public static PeSnapshot Read(string path, PeReadOptions options = PeReadOptions.Full)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new PeReader(stream, options.HasFlag(PeReadOptions.VerifyChecksum));
            return reader.Properties == null ? null : new PeSnapshot(stream, reader, options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file may be locked or have disappeared during a rebuild.
            return null;
        }
    }

    private PeSnapshot(FileStream stream, PeReader reader, PeReadOptions options)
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

        if (!IsClr || !options.HasFlag(PeReadOptions.ManagedReferences))
            return;

        try
        {
            // A standalone netmodule has CLR metadata but no assembly manifest.
            var main = ModuleDefinition.ReadModule(stream);
            using var owner = (IDisposable)main.Assembly ?? main;
            assemblyName = main.Assembly?.Name.Name;
            IsAnyCpu = main.Architecture == TargetArchitecture.I386 && main.Attributes.HasFlag(ModuleAttributes.ILOnly)
                && (main.Attributes & (ModuleAttributes.Required32Bit | ModuleAttributes.Preferred32Bit)) == 0;
            IsAnyCpuNetmodule = IsAnyCpu && main.Kind == ModuleKind.NetModule;

            var modules = main.Assembly?.Modules ?? [main];
            AssemblyReferences = modules.SelectMany(module => module.AssemblyReferences).ToList().AsReadOnly();
            ModuleReferences = modules.SelectMany(module => module.ModuleReferences).ToList().AsReadOnly();
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException)
        {
            // Preserve the native image if CLR metadata or a secondary module is unreadable.
        }
    }
}
