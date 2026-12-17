using System;
using System.IO;
using Dependencies.ClrPh;
using NUnit.Framework;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class PeTests
{
    [Test]
    public void ReadsThePe32ImageBaseAndKeepsImportsAfterUnmapping()
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "cmd.exe");
        using var reader = new BinaryReader(File.OpenRead(path));
        reader.BaseStream.Position = 0x3c;
        int ntHeaders = reader.ReadInt32();
        // PE signature + COFF header + offset of ImageBase within IMAGE_OPTIONAL_HEADER32.
        reader.BaseStream.Position = ntHeaders + 4 + 20 + 28;
        uint expectedBase = reader.ReadUInt32();

        using var image = new PE(path);
        Assert.That(image.Load(), Is.True);
        Assert.That(image.Properties.ImageBase, Is.EqualTo(expectedBase));
        var imports = image.GetImports();
        image.Dispose();
        Assert.That(imports, Is.Not.Empty);
        Assert.That(imports[0].Name, Is.Not.Empty);
        Assert.That(imports[0].ImportList, Is.Not.Empty);
        Assert.That(imports[0].ImportList[0].ModuleName, Is.EqualTo(imports[0].Name));
    }

    [Test]
    public void SkippingChecksumVerificationPreservesHeaderAndImports()
    {
        string path = TestEnvironment.TestDataPath("DevicePairingFolder.dll");
        using var verified = new PE(path);
        using var uncheckedImage = new PE(path);
        Assert.That(verified.Load(), Is.True);
        Assert.That(uncheckedImage.Load(verifyChecksum: false), Is.True);

        Assert.That(verified.Properties.ChecksumVerified, Is.True);
        Assert.That(verified.Properties.CorrectChecksum, Is.True);
        Assert.That(uncheckedImage.Properties.ChecksumVerified, Is.False);
        Assert.That(uncheckedImage.Properties.Checksum, Is.EqualTo(verified.Properties.Checksum));
        Assert.That(uncheckedImage.GetImports().ConvertAll(import => import.Name),
            Is.EqualTo(verified.GetImports().ConvertAll(import => import.Name)));
    }
}
