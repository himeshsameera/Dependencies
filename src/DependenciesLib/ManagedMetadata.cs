using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security;
using System.Text.Json.Serialization;

namespace Dependencies;

public sealed record ManagedAssemblyReference(string Name, Version Version, bool IsWindowsRuntime)
{
    internal AssemblyIdentity StrongName { get; init; }
    [JsonIgnore] public bool IsForwarderOnly { get; internal init; }
}

internal sealed record AssemblyIdentity(string Name, string FullName, Version Version, string Culture, string PublicKeyToken)
{
    public static AssemblyIdentity From(AssemblyName assembly) =>
        assembly.GetPublicKeyToken() is { Length: 8 } token
            ? new(assembly.Name, assembly.FullName, assembly.Version, assembly.CultureName ?? "", Convert.ToHexStringLower(token)) : null;

    public bool CanUnifyWith(AssemblyIdentity candidate) => FrameworkAssemblyPolicy.CanUnify(this, candidate);
}

public sealed record ManagedAssemblyFile(string Filepath, PeSnapshot Module);

internal sealed class ManagedMetadata
{
    public string AssemblyName { get; }
    public Version AssemblyVersion { get; }
    public string AssemblyFullName { get; }
    public AssemblyIdentity StrongName { get; }
    public bool IsAnyCpu { get; }
    public List<ManagedAssemblyReference> AssemblyReferences { get; } = [];
    public List<string> ModuleReferences { get; } = [];
    public List<string> AssemblyFiles { get; } = [];

    public static ManagedMetadata Read(FileStream stream)
    {
        try
        {
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen | PEStreamOptions.PrefetchMetadata);
            return pe.HasMetadata ? new ManagedMetadata(pe, stream.Name) : null;
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException
            or ArgumentException or SecurityException)
        {
            // Corrupt metadata (including invalid public keys) must not hide the native PE data.
            return null;
        }
    }

    private ManagedMetadata(PEReader pe, string path)
    {
        var metadata = pe.GetMetadataReader(MetadataReaderOptions.None);
        const CorFlags architectureFlags = CorFlags.ILOnly | CorFlags.Requires32Bit | CorFlags.Prefers32Bit;
        IsAnyCpu = pe.PEHeaders.CoffHeader.Machine == Machine.I386 &&
            (pe.PEHeaders.CorHeader.Flags & architectureFlags) == CorFlags.ILOnly;

        ReadReferences(metadata);
        if (!metadata.IsAssembly)
            return; // A standalone netmodule has no assembly manifest.

        var assembly = metadata.GetAssemblyDefinition().GetAssemblyName();
        AssemblyName = assembly.Name;
        AssemblyVersion = assembly.Version;
        StrongName = AssemblyIdentity.From(assembly);
        AssemblyFullName = StrongName?.FullName ?? assembly.FullName;

        foreach (var handle in metadata.AssemblyFiles)
        {
            var file = metadata.GetAssemblyFile(handle);
            if (!file.ContainsMetadata)
                continue;

            var name = metadata.GetString(file.Name);
            if (IsFileName(name))
                AssemblyFiles.Add(Path.Combine(Path.GetDirectoryName(path), name));
        }
    }

    // AssemblyRef and File entries are names relative to a probe directory, never paths.
    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();
    internal static bool IsFileName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name is not ("." or "..") && name.IndexOfAny(InvalidChars) < 0;

    private static HashSet<EntityHandle> GetForwarderOnlyReferences(MetadataReader metadata)
    {
        HashSet<EntityHandle> targets = [];
        foreach (var handle in metadata.ExportedTypes)
        {
            var type = metadata.GetExportedType(handle);
            if (type.IsForwarder)
                targets.Add(type.Implementation);
        }
        if (targets.Count == 0)
            return targets;

        // A facade can also use a target directly. AssemblyRef handles distinguish versions of the same name.
        foreach (var handle in metadata.TypeReferences)
            targets.Remove(metadata.GetTypeReference(handle).ResolutionScope);
        foreach (var handle in metadata.ManifestResources)
            targets.Remove(metadata.GetManifestResource(handle).Implementation);
        return targets;
    }

    private void ReadReferences(MetadataReader metadata)
    {
        var forwarders = GetForwarderOnlyReferences(metadata);
        foreach (var handle in metadata.AssemblyReferences)
        {
            var reference = metadata.GetAssemblyReference(handle);
            // Validate strong names while still inside the metadata reader's error handling.
            AssemblyReferences.Add(new(metadata.GetString(reference.Name), reference.Version,
                reference.Flags.HasFlag(AssemblyFlags.WindowsRuntime))
            {
                StrongName = reference.PublicKeyOrToken.IsNil ? null : AssemblyIdentity.From(reference.GetAssemblyName()),
                IsForwarderOnly = forwarders.Contains(handle)
            });
        }

        // ModuleRef also includes P/Invoke targets that have no AssemblyRef.
        var count = metadata.GetTableRowCount(TableIndex.ModuleRef);
        for (var row = 1; row <= count; row++)
        {
            var reference = metadata.GetModuleReference(MetadataTokens.ModuleReferenceHandle(row));
            var name = metadata.GetString(reference.Name);
            if (name.Length > 0)
                ModuleReferences.Add(name);
        }
    }
}
