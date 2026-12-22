using NUnit.Framework;
using System.IO;
using System.Text;
using System.Xml.Linq;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class SxsManifestTests
{
    [TestCase("schedsvc.dll.manifest.dcm", "schedsvc.dll.manifest")]
    [TestCase("schedsvc.dll.manifest", "schedsvc.dll.manifest")]
    [TestCase("with-declaration.manifest", "with-declaration.manifest")]
    public void ReadsManifestXmlVerbatim(string inputFile, string expectedXmlFile)
    {
        using var stream = File.OpenRead(TestEnvironment.TestDataPath(inputFile));
        var expected = File.ReadAllText(TestEnvironment.TestDataPath(expectedXmlFile));
        Assert.That(SxsManifest.ReadManifest(stream), Is.EqualTo(expected));
    }

    [Test]
    public void ResolvesCommonControlsWhenTheRequestedAssemblyIsInstalled()
    {
        var image = PeSnapshot.Read(TestEnvironment.TestDataPath("SystemSettings.exe"), PeReadOptions.Manifest);
        var entries = SxsManifest.GetSxsEntries(image);

        // The AMD64 Common Controls assembly may be absent on ARM64.
        const string prefix = "amd64_microsoft.windows.common-controls_6595b64144ccf1df_6.0.";
        if (Directory.EnumerateFiles(SxsSearcher.WinSxsManifestDir, prefix + "*.manifest").Any())
        {
            var controls = entries.Single(entry => entry.Name.Equals("comctl32.dll", StringComparison.OrdinalIgnoreCase));
            Assert.That(controls.Path, Does.StartWith(Path.Combine(SxsSearcher.WinSxsDir, prefix)).IgnoreCase);
        }
        else
        {
            var unresolved = entries.Single(entry => entry.Name == "Microsoft.Windows.Common-Controls");
            Assert.That(unresolved.Path, Is.EqualTo(SxsEntry.UnresolvedPath));
        }
    }

    [Test]
    public void PreservesNamespacesForUndeclaredAssemblyV3Prefix()
    {
        var image = PeSnapshot.Read(TestEnvironment.TestDataPath("changepk.exe"), PeReadOptions.Manifest);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(image.Manifest));
        var document = SxsManifest.ParseSxsManifest(stream, image.Processor);

        XNamespace assembly = "urn:schemas-microsoft-com:asm.v3";
        XNamespace settings = "http://schemas.microsoft.com/SMI/2005/WindowsSettings";
        Assert.That(document.Root.GetNamespaceOfPrefix("asmv3"), Is.EqualTo(assembly));
        var application = document.Descendants(assembly + "application").Single();
        var windowsSettings = application.Element(assembly + "windowsSettings");
        Assert.That(windowsSettings.GetDefaultNamespace(), Is.EqualTo(settings));
        Assert.That((string)windowsSettings.Element(settings + "dpiAware"), Is.EqualTo("true"));
    }
}
