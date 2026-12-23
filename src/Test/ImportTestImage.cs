using NUnit.Framework;
using System.Buffers.Binary;
using System.IO;
using System.Reflection.PortableExecutable;

namespace Dependencies.Test;

internal static class ImportTestImage
{
    private static (byte[] Bytes, PEHeaders Headers, int ImportOffset) ReadImage()
    {
        var bytes = File.ReadAllBytes(TestEnvironment.TestDataPath("changepk.exe"));
        using var pe = new PEReader(new MemoryStream(bytes));
        var imports = pe.PEHeaders.PEHeader.ImportTableDirectory;
        Assert.That(pe.PEHeaders.TryGetDirectoryOffset(imports, out var offset), Is.True);
        return (bytes, pe.PEHeaders, offset);
    }

    public static void WriteWithRepeatedImport(string path)
    {
        var (bytes, _, offset) = ReadImage();
        // Point the third descriptor's name at ADVAPI32, leaving its CRT symbols and KERNEL32 in between.
        const int descriptorSize = 20, nameOffset = 12;
        bytes.AsSpan(offset + nameOffset, 4).CopyTo(bytes.AsSpan(offset + 2 * descriptorSize + nameOffset));
        File.WriteAllBytes(path, bytes);
    }

    public static void WriteWithDelayImport(string path)
    {
        var (bytes, headers, offset) = ReadImage();

        // Keep the first 20-byte descriptor (ADVAPI32) and terminate the regular import table.
        // Reuse the remaining space for a delay descriptor, a zero terminator and the DLL name.
        bytes.AsSpan(offset + 20, 20 + 64).Clear();
        var delay = bytes.AsSpan(offset + 40);
        var delayRva = headers.PEHeader.ImportTableDirectory.RelativeVirtualAddress + 40;
        BinaryPrimitives.WriteInt32LittleEndian(delay, 1); // RVA-based descriptor
        BinaryPrimitives.WriteInt32LittleEndian(delay[4..], delayRva + 64);
        bytes.AsSpan(offset + 16, 4).CopyTo(delay[12..]); // reuse ADVAPI32's address table
        bytes.AsSpan(offset, 4).CopyTo(delay[16..]); // and name table
        "Missing.dll\0"u8.CopyTo(delay[64..]);

        // Delay imports occupy directory 13 in the PE32+ optional header.
        var directory = bytes.AsSpan(headers.PEHeaderStartOffset + 112 + 13 * 8);
        BinaryPrimitives.WriteInt32LittleEndian(directory, delayRva);
        BinaryPrimitives.WriteInt32LittleEndian(directory[4..], 64);
        File.WriteAllBytes(path, bytes);
    }

    public static void WriteWithUnreadableImport(string path)
    {
        // The first descriptor imports from ADVAPI32. Leave the DLL and other
        // names intact but point the first PE32+ thunk outside every section.
        var (bytes, headers, descriptor) = ReadImage();
        var table = new DirectoryEntry(BitConverter.ToInt32(bytes, descriptor), sizeof(ulong));
        Assert.That(headers.TryGetDirectoryOffset(table, out var lookupTable), Is.True);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(lookupTable), 1);
        File.WriteAllBytes(path, bytes);
    }
}
