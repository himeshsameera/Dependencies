using NUnit.Framework;
using System.IO;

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
    }
}
