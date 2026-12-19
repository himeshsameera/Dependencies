using NUnit.Framework;
using System.Buffers.Binary;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Dependencies.Test;

internal static class ManifestTestImage
{
    public static (int Type, int Name, int Language, int Data) Offsets(byte[] bytes, PEReader pe)
    {
        var resources = pe.PEHeaders.PEHeader.ResourceTableDirectory;
        Assert.That(pe.PEHeaders.TryGetDirectoryOffset(resources, out var root), Is.True);

        // Each resource directory has a 16-byte header followed by 8-byte entries.
        // The high bit of the relative offset marks a subdirectory.
        int Target(int entry) => root + (BitConverter.ToInt32(bytes, entry + 4) & int.MaxValue);
        var count = BitConverter.ToUInt16(bytes, root + 12) + BitConverter.ToUInt16(bytes, root + 14);
        var type = Enumerable.Range(0, count).Select(i => root + 16 + 8 * i)
            .Single(entry => BitConverter.ToInt32(bytes, entry) == 24); // RT_MANIFEST
        var name = Target(type) + 16;
        var language = Target(name) + 16;
        return (type, name, language, Target(language));
    }

    public static void WriteDll(string path, int resourceId, string manifest)
    {
        // Keep the fixture's native import table and replace its single manifest in place.
        var bytes = File.ReadAllBytes(TestEnvironment.TestDataPath("DevicePairingFolder.dll"));
        using var pe = new PEReader(new MemoryStream(bytes));
        var (_, name, _, data) = Offsets(bytes, pe);
        var payload = new DirectoryEntry(BitConverter.ToInt32(bytes, data), BitConverter.ToInt32(bytes, data + 4));
        Assert.That(pe.PEHeaders.TryGetDirectoryOffset(payload, out var offset), Is.True);
        var size = Encoding.UTF8.GetBytes(manifest, bytes.AsSpan(offset, payload.Size));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(name), resourceId);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(data + 4), size);
        File.WriteAllBytes(path, bytes);
    }
}
