using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security;

namespace Dependencies;

public sealed record ManagedAssemblyReference(string Name, Version Version, bool IsWindowsRuntime)
{
    internal LegacyAssemblyIdentity StrongName { get; init; }
}

internal sealed record LegacyAssemblyIdentity(string FullName, string Culture, string PublicKeyToken);
public sealed record ManagedAssemblyFile(string Filepath, PeSnapshot Module);

internal sealed class ManagedMetadata
{
    public string AssemblyName { get; }
    public string AssemblyFullName { get; }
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
        AssemblyFullName = assembly.FullName;

        foreach (var handle in metadata.AssemblyFiles)
        {
            var file = metadata.GetAssemblyFile(handle);
            if (!file.ContainsMetadata)
                continue;

            string name = metadata.GetString(file.Name);
            if (IsFileName(name))
                AssemblyFiles.Add(Path.Combine(Path.GetDirectoryName(path), name));
        }
    }

    // AssemblyRef and File entries are names relative to a probe directory, never paths.
    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();
    internal static bool IsFileName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name is not ("." or "..") && name.IndexOfAny(InvalidChars) < 0;

    private void ReadReferences(MetadataReader metadata)
    {
        bool legacy = metadata.MetadataVersion.StartsWith("v2.", StringComparison.Ordinal);
        foreach (var handle in metadata.AssemblyReferences)
        {
            var reference = metadata.GetAssemblyReference(handle);
            // Validate legacy strong names while still inside the metadata reader's error handling.
            var identity = legacy && !reference.PublicKeyOrToken.IsNil ? reference.GetAssemblyName() : null;
            AssemblyReferences.Add(new(metadata.GetString(reference.Name), reference.Version,
                reference.Flags.HasFlag(AssemblyFlags.WindowsRuntime))
            {
                StrongName = identity?.GetPublicKeyToken() is { Length: 8 } token
                    ? new(identity.FullName, identity.CultureName, Convert.ToHexStringLower(token)) : null
            });
        }

        // ModuleRef also includes P/Invoke targets that have no AssemblyRef.
        int count = metadata.GetTableRowCount(TableIndex.ModuleRef);
        for (int row = 1; row <= count; row++)
        {
            var reference = metadata.GetModuleReference(MetadataTokens.ModuleReferenceHandle(row));
            string name = metadata.GetString(reference.Name);
            if (name.Length > 0)
                ModuleReferences.Add(name);
        }
    }
}
