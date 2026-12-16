using Newtonsoft.Json.Linq;
using NUnit.Framework;
using System;
using System.IO;
using System.Xml.Linq;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class CommandLineTests
{
    [TestCase]
    [TestCase("-h", "-imports")]
    [TestCase("-help", "-imports")]
    public void PrintsUsage(params string[] arguments)
    {
        string output = RunSuccessfully(arguments);

        Assert.That(output, Does.Contain("Usage : Dependencies.exe [-h] [-json] [-cache] [-depth DEPTH]"));
    }

    [TestCase("-knowndll", "ntdll.dll")]
    [TestCase("-apisets", "api-ms-win-")]
    public void PrintsSystemInformation(string command, string expectedOutput)
    {
        string output = RunSuccessfully(command);

        Assert.That(output, Does.Contain(expectedOutput).IgnoreCase);
    }

    [Test]
    public void PrintsOnlyHeaderWhenNoSideBySideDependencies()
    {
        string executable = TestEnvironment.TestDataPath("changepk.exe");
        string output = RunSuccessfully("-sxsentries", executable);

        Assert.That(output.TrimEnd(), Is.EqualTo($"[-] sxs dependencies for executable : {executable}"));
    }

    [Test]
    public void PrintsSideBySideEntries()
    {
        string executable = TestEnvironment.TestDataPath("SystemSettings.exe");
        string output = RunSuccessfully("-sxsentries", executable);

        // The AMD64 Common Controls assembly requested by SystemSettings.exe may be absent on ARM64.
        const string assemblyPrefix = "amd64_microsoft.windows.common-controls_6595b64144ccf1df_6.0.";
        string expectedEntry = Directory.GetFiles(SxsSearcher.WinSxsManifestDir, assemblyPrefix + "*.manifest").Length > 0
            ? $@"[+] comctl32.dll : {SxsSearcher.WinSxsDir}\{assemblyPrefix}"
            : "[x] Microsoft.Windows.Common-Controls : file ???";

        Assert.That(output, Does.StartWith($"[-] sxs dependencies for executable : {executable}"));
        Assert.That(output, Does.Contain(expectedEntry).IgnoreCase);
    }

    [TestCase("apisetschema.v2.dll")]
    [TestCase("apisetschema.v4.dll")]
    [TestCase("apisetschema.v6.dll")]
    public void PrintsApiSetSchema(string fileName)
    {
        string output = RunSuccessfully("-apisetsdll", TestEnvironment.TestDataPath(fileName));

        // The v2/v4 readers omit the "api-" prefix used by the v6 reader.
        Assert.That(output, Does.Contain("ms-win-core-handle-l1-1-0 -> [ kernelbase.dll ]"));
    }

    [TestCase("-imports", "changepk.exe", "Function EventRegister")]
    [TestCase("-exports", "DevicePairingFolder.dll", "Name : DllGetClassObject")]
    [TestCase("-manifest", "apisetschema.v6.dll", "No embedded pe manifest")]
    public void PrintsFileInformation(string command, string fileName, string expectedOutput)
    {
        string output = RunSuccessfully(command, TestEnvironment.TestDataPath(fileName));

        Assert.That(output, Does.Contain(expectedOutput));
    }

    [TestCase("schedsvc.dll.manifest.dcm", "schedsvc.dll.manifest")]
    [TestCase("schedsvc.dll.manifest", "schedsvc.dll.manifest")]
    [TestCase("with-declaration.manifest", "with-declaration.manifest")]
    public void PrintsManifestXmlVerbatim(string inputFile, string expectedXmlFile)
    {
        string output = RunSuccessfully("-wcpex", TestEnvironment.TestDataPath(inputFile));
        string expected = File.ReadAllText(TestEnvironment.TestDataPath(expectedXmlFile));

        Assert.That(output, Is.EqualTo(expected + Environment.NewLine));
    }

    [TestCase("-assemblyrefs", typeof(BinaryCache), "-ClrPhlib : ClrPhlib,")]
    [TestCase("-assemblyrefs", typeof(BinaryCache), "-LibSxS : LibSxS,")]
    [TestCase("-modulerefs", typeof(LibSxS.Delta.DeltaAPI), "-msdelta.dll")]
    public void PrintsManagedReferences(string command, Type type, string expectedReference)
    {
        string output = RunSuccessfully(command, type.Assembly.Location);

        Assert.That(output, Does.Contain(expectedReference));
    }

    [Test]
    public void PrintsExportsAsJson()
    {
        string output = RunSuccessfully("-json", "-exports", TestEnvironment.TestDataPath("DevicePairingFolder.dll"));

        var exports = JObject.Parse(output)["Exports"];
        Assert.That(exports.Values<string>("Name"), Is.EquivalentTo(new[] { "DllCanUnloadNow", "DllGetClassObject" }));
    }

    [Test]
    public void PrintsOnlyDirectImportsAtDepthOne()
    {
        string output = RunSuccessfully("-chain", "-depth", "1", TestEnvironment.TestDataPath("changepk.exe"));

        Assert.That(output, Does.Contain("changepk.exe (ROOT)"));
        Assert.That(output, Does.Contain("KERNEL32.dll ("));
        Assert.That(output, Does.Not.Contain("|  |  "), "Second-level dependency rows");
    }

    [Test]
    public void PrintsTransitiveImportsAtDepthTwo()
    {
        string output = RunSuccessfully("-json", "-chain", "-d", "2", TestEnvironment.TestDataPath("changepk.exe"));

        var chain = JObject.Parse(output);
        Assert.That(chain.Value<int>("MaxRecursion"), Is.EqualTo(2));
        Assert.That(chain.SelectTokens("Root.Dependencies[*].Dependencies[*].ModuleName"), Is.Not.Empty);
    }

    [Test]
    public void ListsResolvedModulesWithCacheEnabled()
    {
        string executable = TestEnvironment.TestDataPath("changepk.exe");
        string kernel32 = Path.Combine(Environment.SystemDirectory, "kernel32.dll");
        string output = RunSuccessfully("-cache", "-modules", "-depth", "1", executable);

        Assert.That(output, Does.Contain($"[ROOT] changepk.exe : {executable}"));
        Assert.That(output, Does.Contain($"KERNEL32.dll : {kernel32}").IgnoreCase);
    }

    [Test]
    public void ReportsUnsupportedJsonModuleListing()
    {
        var (_, output, error) = TestEnvironment.RunCli("-json", "-modules", TestEnvironment.TestDataPath("apisetschema.v6.dll"));

        Assert.That(error, Does.Contain("Json output is not currently supported").IgnoreCase);
        Assert.That(output, Is.Empty);
    }

    [TestCase("changepk.exe", "<requestedExecutionLevel level=\"requireAdministrator\" />")]
    [TestCase("SystemSettings.exe", "<assembly xmlns=\"urn:schemas-microsoft-com:asm.v1\" xmlns:asmv3=\"urn:schemas-microsoft-com:asm.v3\" manifestVersion=\"1.0\">")]
    [TestCase("DevicePairingFolder.dll", "<assemblyIdentity name=\"Microsoft.Windows.Shell.DevicePairingFolder\" processorArchitecture=\"amd64\"")]
    public void PrintsEmbeddedManifest(string fileName, string expectedManifest)
    {
        var (exitCode, standardOutput, standardError) = TestEnvironment.RunCli("-manifest", TestEnvironment.TestDataPath(fileName));

        Assert.That(standardOutput, Does.Contain(expectedManifest).IgnoreCase);
        Assert.That(standardOutput, Does.Not.Contain("System.Xml.XmlException"));
    }

    [Test]
    public void PrintsCorrectNamespacesForUndeclaredAssemblyV3Prefix()
    {
        var (exitCode, output, error) = TestEnvironment.RunCli("-manifest", TestEnvironment.TestDataPath("changepk.exe"));
        Assert.That(exitCode, Is.Zero, error);
        Assert.That(output, Does.Contain("xmlns:asmv3=\"urn:schemas-microsoft-com:asm.v3\""));
        Assert.That(output, Does.Contain("<asmv3:application>"));
        Assert.That(output, Does.Contain("<asmv3:windowsSettings xmlns=\"http://schemas.microsoft.com/SMI/2005/WindowsSettings\">"));
        Assert.That(output, Does.Contain("<dpiAware>true</dpiAware>"));

        using var reader = new StringReader(output);
        reader.ReadLine(); // Skip the filename printed before the manifest.
        Assert.That(() => XElement.Load(reader), Throws.Nothing);
    }
    private static string RunSuccessfully(params string[] arguments)
    {
        var (exitCode, output, error) = TestEnvironment.RunCli(arguments);
        Assert.That(exitCode, Is.Zero, error);
        Assert.That(error, Is.Empty);
        return output;
    }
}
