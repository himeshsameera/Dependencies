using System;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Dependencies.Test;

internal static class ManagedTestImage
{
    public static void Write(string path, Machine machine = Machine.I386, CorFlags flags = CorFlags.ILOnly,
        int major = 1, string[] references = null, string[] imports = null, bool netmodule = false,
        (string Name, bool ContainsMetadata)[] files = null, AssemblyFlags referenceFlags = 0)
    {
        var metadata = new MetadataBuilder();
        var version = new Version(major, 0, 0, 0);
        metadata.AddModule(0, metadata.GetOrAddString(Path.GetFileName(path)),
            metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"),
            default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        if (!netmodule)
            metadata.AddAssembly(metadata.GetOrAddString(Path.GetFileNameWithoutExtension(path)),
                version, default, default, 0, AssemblyHashAlgorithm.None);

        foreach (string reference in references ?? [])
            metadata.AddAssemblyReference(metadata.GetOrAddString(reference), version, default, default, referenceFlags, default);
        foreach (string import in imports ?? [])
            metadata.AddModuleReference(metadata.GetOrAddString(import));
        foreach (var (name, containsMetadata) in files ?? [])
            metadata.AddAssemblyFile(metadata.GetOrAddString(name), default, containsMetadata);

        var characteristics = Characteristics.ExecutableImage;
        if (!Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            characteristics |= Characteristics.Dll;
        var header = new PEHeaderBuilder(machine: machine, imageCharacteristics: characteristics);
        var pe = new ManagedPEBuilder(header, new MetadataRootBuilder(metadata), new BlobBuilder(),
            strongNameSignatureSize: 0, flags: flags);
        var image = new BlobBuilder();
        pe.Serialize(image);
        using var stream = File.Create(path);
        image.WriteContentTo(stream);
    }
}
