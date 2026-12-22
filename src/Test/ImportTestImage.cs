using NUnit.Framework;
using System.Buffers.Binary;
using System.IO;
using System.Reflection.PortableExecutable;

namespace Dependencies.Test;

internal static class ImportTestImage
{
    public static void WriteWithDelayImport(string path)
    {
        var bytes = File.ReadAllBytes(TestEnvironment.TestDataPath("changepk.exe"));
        using var pe = new PEReader(new MemoryStream(bytes));
        var imports = pe.PEHeaders.PEHeader.ImportTableDirectory;
        Assert.That(pe.PEHeaders.TryGetDirectoryOffset(imports, out var offset), Is.True);

        // Keep the first 20-byte descriptor (ADVAPI32) and terminate the regular import table.
        // Reuse the remaining space for a delay descriptor, a zero terminator and the DLL name.
        bytes.AsSpan(offset + 20, 20 + 64).Clear();
        var delay = bytes.AsSpan(offset + 40);
        var delayRva = imports.RelativeVirtualAddress + 40;
        BinaryPrimitives.WriteInt32LittleEndian(delay, 1); // RVA-based descriptor
        BinaryPrimitives.WriteInt32LittleEndian(delay[4..], delayRva + 64);
        bytes.AsSpan(offset + 16, 4).CopyTo(delay[12..]); // reuse ADVAPI32's address table
        bytes.AsSpan(offset, 4).CopyTo(delay[16..]); // and name table
        "Missing.dll\0"u8.CopyTo(delay[64..]);

        // Delay imports occupy directory 13 in the PE32+ optional header.
        var directory = bytes.AsSpan(pe.PEHeaders.PEHeaderStartOffset + 112 + 13 * 8);
        BinaryPrimitives.WriteInt32LittleEndian(directory, delayRva);
        BinaryPrimitives.WriteInt32LittleEndian(directory[4..], 64);
        File.WriteAllBytes(path, bytes);
    }

    public static void WriteWithUnreadableImport(string path)
    {
        var bytes = File.ReadAllBytes(TestEnvironment.TestDataPath("changepk.exe"));
        using var pe = new PEReader(new MemoryStream(bytes));
        var headers = pe.PEHeaders;
        int FileOffset(int rva)
        {
            var section = headers.SectionHeaders[headers.GetContainingSectionIndex(rva)];
            return section.PointerToRawData + rva - section.VirtualAddress;
        }

        // The first descriptor imports from ADVAPI32. Leave the DLL and other
        // names intact but point the first PE32+ thunk outside every section.
        var descriptor = FileOffset(headers.PEHeader.ImportTableDirectory.RelativeVirtualAddress);
        var lookupTable = FileOffset(BitConverter.ToInt32(bytes, descriptor));
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(lookupTable), 1);
        File.WriteAllBytes(path, bytes);
    }
}
