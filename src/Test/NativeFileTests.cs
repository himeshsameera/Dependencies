using System;
using System.IO;
using Dependencies.ClrPh;
using NUnit.Framework;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class NativeFileTests
{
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

    [Test]
    public void OpenReadUsesTheMappedImageAndRestoresRedirection()
    {
        string path = Path.Combine(Environment.SystemDirectory, "ntdll.dll");
        long defaultLength = new FileInfo(path).Length;
        using var pe = new PE(path);
        Assert.That(pe.Load(), Is.True);

        using var stream = NativeFile.OpenRead(path);
        Assert.That(stream.Length, Is.EqualTo(pe.Properties.FileSize));
        Assert.That(new FileInfo(path).Length, Is.EqualTo(defaultLength));
    }
}
