using NUnit.Framework;
using System.IO;
using System.Xml.Linq;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class SxsManifestTests : ModuleTestFixture
{
    private const string Identity = "x86_microsoft.vc90.atl_1fc8b3b9a1e18e3b";

    private string AddFusionManifest(string version, string language = "none")
    {
        var directory = Directory.CreateDirectory(TempPath($@"Fusion\{Identity}_{language}_abc\9.0\{version}"));
        var path = Path.Combine(directory.FullName, $"{Identity}_{version}_{language}_def.manifest");
        File.WriteAllText(path, "");
        return path;
    }

    private SxsSearcher.ManifestLocation FindAtl(string language = null)
    {
        Directory.CreateDirectory(TempPath("Manifests"));
        return SxsSearcher.FindManifest("x86", "Microsoft.VC90.ATL", "1fc8b3b9a1e18e3b", new Version(9, 0), language, TempDirectory);
    }

    [Test]
    public void ResolvesFusionDllsBesideTheHighestMatchingManifest()
    {
        AddFusionManifest("9.0.1.9");
        var expected = AddFusionManifest("9.0.1.10");
        AddFusionManifest("9.0.2.0", "fr-FR");

        var result = FindAtl();
        Assert.That(result?.ManifestPath, Is.EqualTo(expected));
        Assert.That(result.ContentDirectory, Is.EqualTo(Path.GetDirectoryName(expected)));
    }

    [Test]
    public void ComparesVersionsAcrossMatchingFusionLanguages()
    {
        var english = AddFusionManifest("9.0.1.0", "en-US");
        var french = AddFusionManifest("9.0.2.0", "fr-FR");

        Assert.That(FindAtl("en-us")?.ManifestPath, Is.EqualTo(english));
        Assert.That(FindAtl("*")?.ManifestPath, Is.EqualTo(french));
        Assert.That(FindAtl(), Is.Null);
    }

    [Test]
    public void PrefersTraditionalManifestEvenWhenFusionHasANewerVersion()
    {
        AddFusionManifest("9.0.2.0");
        var directory = Directory.CreateDirectory(TempPath("Manifests"));
        var assembly = $"{Identity}_9.0.1.0_none_abc";
        var expected = Path.Combine(directory.FullName, assembly + ".manifest");
        File.WriteAllText(expected, "");

        var result = FindAtl();
        Assert.That(result?.ManifestPath, Is.EqualTo(expected));
        Assert.That(result.ContentDirectory, Is.EqualTo(TempPath(assembly)));
    }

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
        var document = SxsManifest.ParseSxsManifest(image.Manifest, image.Processor);

        XNamespace assembly = "urn:schemas-microsoft-com:asm.v3";
        XNamespace settings = "http://schemas.microsoft.com/SMI/2005/WindowsSettings";
        Assert.That(document.Root.GetNamespaceOfPrefix("asmv3"), Is.EqualTo(assembly));
        var application = document.Descendants(assembly + "application").Single();
        var windowsSettings = application.Element(assembly + "windowsSettings");
        Assert.That(windowsSettings.GetDefaultNamespace(), Is.EqualTo(settings));
        Assert.That((string)windowsSettings.Element(settings + "dpiAware"), Is.EqualTo("true"));
    }
}
