using NUnit.Framework;
using System.Buffers.Binary;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Text.Json;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class PeTests
{
    [Test]
    public void ReadsThePe32ImageBaseAndKeepsImportsAfterUnmapping()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "cmd.exe");
        using var reader = new BinaryReader(File.OpenRead(path));
        reader.BaseStream.Position = 0x3c;
        var ntHeaders = reader.ReadInt32();
        // PE signature + COFF header + offset of ImageBase within IMAGE_OPTIONAL_HEADER32.
        reader.BaseStream.Position = ntHeaders + 4 + 20 + 28;
        var expectedBase = reader.ReadUInt32();

        var image = PeSnapshot.Read(path);
        Assert.That(image.Properties.ImageBase, Is.EqualTo(expectedBase));
        var imports = image.Imports;
        Assert.That(imports, Is.Not.Empty);
        Assert.That(imports[0].Name, Is.Not.Empty);
        Assert.That(imports[0].ImportList, Is.Not.Empty);
        Assert.That(imports[0].ImportList[0].ModuleName, Is.EqualTo(imports[0].Name));
    }

    [Test]
    public void SkippingChecksumVerificationPreservesHeaderAndImports()
    {
        var path = TestEnvironment.TestDataPath("DevicePairingFolder.dll");
        var verified = PeSnapshot.Read(path);
        var uncheckedImage = PeSnapshot.Read(path, PeReadOptions.Imports);

        Assert.That(verified.Properties.ChecksumVerified, Is.True);
        Assert.That(verified.Properties.CorrectChecksum, Is.True);
        Assert.That(uncheckedImage.Properties.ChecksumVerified, Is.False);
        Assert.That(uncheckedImage.Properties.Checksum, Is.EqualTo(verified.Properties.Checksum));
        Assert.That(uncheckedImage.Imports.Select(import => import.Name),
            Is.EqualTo(verified.Imports.Select(import => import.Name)));
    }

    [Test]
    public void DependencyListingSkipsSymbolsAndChecksums()
    {
        var path = TestEnvironment.TestDataPath("DevicePairingFolder.dll");
        var full = PeSnapshot.Read(path);
        var listing = PeSnapshot.Read(path, PeReadOptions.Dependencies);
        Assert.That(listing.Properties.ChecksumVerified, Is.False);
        Assert.That(listing.Exports, Is.Empty);
        Assert.That(listing.Imports.Select(import => (import.Name, import.IsDelayLoad())),
            Is.EqualTo(full.Imports.Select(import => (import.Name, import.IsDelayLoad()))));
        Assert.That(listing.Imports.SelectMany(import => import.ImportList), Is.Empty);
        Assert.That(listing.Imports.Select(import => import.GetUnreadableEntryCount()), Is.All.Zero);
    }

    [TestCase("changepk.exe", 1)]
    [TestCase("SystemSettings.exe", 2)]
    [TestCase("DevicePairingFolder.dll", 123)]
    public void ReadsOnlyTheRequestedManifestId(string image, int id)
    {
        using var file = File.OpenRead(TestEnvironment.TestDataPath(image));
        using var reader = new ClrPh.PeReader(file, false);
        var first = reader.GetManifest();
        Assert.That(first, Is.Not.Empty);
        Assert.That(reader.GetManifest(id), Is.EqualTo(first));
        Assert.That(reader.GetManifest(id == 2 ? 1 : 2), Is.Empty);
        Assert.That(reader.GetManifest(-1), Is.Empty);
        Assert.That(reader.GetManifest(0x10000 + id), Is.Empty);
    }

    [Test]
    public void FindsManifestAfterAnUnreadableEntry()
    {
        var bytes = File.ReadAllBytes(TestEnvironment.TestDataPath("SystemSettings.exe"));
        using var pe = new PEReader(new MemoryStream(bytes));
        var name = ManifestTestImage.Offsets(bytes, pe).Name;

        // Move #2 into the next eight bytes (unused fields of an unrelated directory).
        // Insert #1 pointing outside the resource table.
        bytes.AsSpan(name, 8).CopyTo(bytes.AsSpan(name + 8));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(name - 2), 2);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(name), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(name + 4), -1);

        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, bytes);
            using var file = File.OpenRead(path);
            using var reader = new ClrPh.PeReader(file, false);
            Assert.That(reader.GetManifest(), Is.Empty);
            Assert.That(reader.GetManifest(1), Is.Empty);
            Assert.That(reader.GetManifest(2), Is.Not.Empty);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void InvalidManifestRangesPreserveNativeImports()
    {
        var source = TestEnvironment.TestDataPath("changepk.exe");
        var original = PeSnapshot.Read(source, PeReadOptions.Dependencies);
        Assert.That(original.Manifest, Is.Not.Empty);
        var bytes = File.ReadAllBytes(source);
        using var pe = new PEReader(new MemoryStream(bytes));
        var resources = pe.PEHeaders.PEHeader.ResourceTableDirectory;
        var (type, _, language, data) = ManifestTestImage.Offsets(bytes, pe);

        var path = Path.GetTempFileName();
        try
        {
            Check(type + 4, int.MinValue | (resources.Size - 4)); // Truncated name directory.
            Check(language + 4, resources.Size - 4); // Truncated data entry.
            Check(data, 0); // No section contains this RVA.
            Check(data + 4, bytes.Length); // The payload would extend past the file.
            Check(data + 4, -1); // The unsigned size cannot fit the UTF-8 decoder's length.
        }
        finally
        {
            File.Delete(path);
        }

        void Check(int offset, int value)
        {
            var changed = bytes.ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(changed.AsSpan(offset), value);
            File.WriteAllBytes(path, changed);
            var image = PeSnapshot.Read(path, PeReadOptions.Dependencies);
            Assert.That(image.Manifest, Is.Empty, $"Field at {offset} set to {value}");
            using var file = File.OpenRead(path);
            using var reader = new ClrPh.PeReader(file, false);
            Assert.That(reader.GetManifest(1), Is.Empty);
            Assert.That(image.Imports.Select(dll => dll.Name), Is.EqualTo(original.Imports.Select(dll => dll.Name)));
        }
    }

    [Test]
    public void ReportsUnreadableImportsWhileKeepingOtherSymbols()
    {
        var path = Path.GetTempFileName();
        try
        {
            WriteWithUnreadableImport(path);
            var image = PeSnapshot.Read(path, PeReadOptions.Imports);
            var descriptor = image.Imports[0];
            Assert.That(descriptor.GetUnreadableEntryCount(), Is.EqualTo(1));
            Assert.That(descriptor.NumberOfEntries, Is.EqualTo(descriptor.ImportList.Count + 1));
            Assert.That(descriptor.ImportList.Select(import => import.Name), Does.Contain("EventRegister"));

            var result = new DependencyResult(image);
            var target = PeSnapshot.Read(Path.Combine(Environment.SystemDirectory, descriptor.Name), PeReadOptions.Exports);
            var module = new ModuleData(descriptor.Name, target, ModuleSearchStrategy.WellKnownDlls);
            result.AddNativeImport(module, [descriptor]);
            Assert.That(result.Error, Does.Contain("unreadable").IgnoreCase);
            Assert.That(module.Flags.HasFlag(ModuleFlag.UnreadableImports), Is.True);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ImportListingReportsUnreadableEntriesOnStandardError(bool json)
    {
        var path = Path.GetTempFileName();
        try
        {
            WriteWithUnreadableImport(path);
            var (exitCode, output, error) = TestEnvironment.RunCli(json ? ["-json", "-imports", path] : ["-imports", path]);
            Assert.That(exitCode, Is.Zero, error);
            Assert.That(error, Does.Contain("unreadable").And.Contain("ADVAPI32.dll").And.Contain(path));
            Assert.That(output, Does.Contain("EventRegister"));
            if (json)
            {
                using var document = JsonDocument.Parse(output);
                var descriptor = document.RootElement.GetProperty("Imports")[0];
                Assert.That(descriptor.GetProperty("NumberOfEntries").GetInt32(),
                    Is.EqualTo(descriptor.GetProperty("ImportList").GetArrayLength() + 1));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void WriteWithUnreadableImport(string path)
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
