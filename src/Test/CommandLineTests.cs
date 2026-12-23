using CliWrap;
using CliWrap.Buffered;
using NUnit.Framework;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class CommandLineTests : ModuleTestFixture
{
    [TestCase]
    [TestCase("--help")]
    [TestCase("help")]
    public void ShowsHelpWithoutAnError(params string[] arguments)
    {
        var (exitCode, output, help) = RunCli(arguments);
        Assert.That(exitCode, Is.Zero, help);
        // CommandLineParser's default help writer is stderr.
        Assert.That(output, Is.Empty);
        Assert.That(help, Does.Contain("imports").And.Contain("chain").And.Contain("knowndll"));
        Assert.That(help, Does.Not.Contain("Copyright"));
        Assert.That(help, Does.Not.Contain("ERROR(S)"));
    }

    [TestCase("chain", "--help")]
    [TestCase("help", "modules")]
    public void ShowsCommandOptions(string first, string second)
    {
        var (exitCode, _, help) = RunCli(first, second);
        Assert.That(exitCode, Is.Zero, help);
        Assert.That(help, Does.Contain("--depth").And.Contain("--json").And.Contain("file"));
    }

    [Test]
    public void ShowsVersion()
    {
        var (exitCode, _, version) = RunCli("--version");
        Assert.That(exitCode, Is.Zero, version);
        Assert.That(version, Does.StartWith("Dependencies "));
    }

    [TestCase("knowndll", "ntdll.dll")]
    [TestCase("apisets", "api-ms-win-")]
    public void PrintsSystemInformation(string command, string expectedOutput)
    {
        var output = RunSuccessfully(command);

        Assert.That(output, Does.Contain(expectedOutput).IgnoreCase);
    }

    [Test]
    public void PrintsKnownDllsByArchitectureAsJson()
    {
        var dlls = RunJson("knowndll");
        foreach (var architecture in new[] { "x64", "x86" })
        {
            var names = dlls[architecture].AsArray().Select(name => (string)name).ToArray();
            Assert.That(names, Is.Ordered, architecture);
            Assert.That(names, Does.Not.Contain("KnownDllPath").IgnoreCase, architecture);
            if (architecture == "x64" || File.Exists(Path.Combine(FindPe.GetSystemPath("x86"), "ntdll.dll")))
                Assert.That(names, Does.Contain("ntdll.dll").IgnoreCase, architecture);
        }
    }

    [Test]
    public void PrintsOnlyHeaderWhenNoSideBySideDependencies()
    {
        var executable = TestEnvironment.TestDataPath("changepk.exe");
        var output = RunSuccessfully("sxsentries", executable);

        Assert.That(output.TrimEnd(), Is.EqualTo($"[-] sxs dependencies for executable : {executable}"));
    }

    [Test]
    public void ReportsCorruptCompressedManifest()
    {
        var host = WriteModule("Host.dll");
        File.WriteAllBytes(host + ".manifest", "DCM\u0001"u8);

        Assert.That(RunSuccessfully("sxsentries", host), Does.Contain("Error:").And.Contain("while parsing sxs dependencies"));
    }

    [Test]
    public void PrintsResolvedAndUnresolvedSideBySideEntries()
    {
        var host = WriteModule("Host.dll");
        File.WriteAllText(host + ".manifest", """
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                <file name="Helper.dll" />
                <file name="Invalid.dll" loadFrom="bad|dir\Invalid.dll" />
            </assembly>
            """);

        var output = RunSuccessfully("sxsentries", host);
        Assert.That(output, Does.StartWith($"[-] sxs dependencies for executable : {host}"));
        Assert.That(output, Does.Contain($@"[+] Helper.dll : {TempDirectory}\Helper.dll"));
        Assert.That(output, Does.Contain("[x] Invalid.dll : file ???"));
    }

    [Test]
    public void PrintsApiSetContractsAndHostsAsJson()
    {
        var schema = RunJson("apisetsdll", TestEnvironment.TestDataPath("apisetschema.v6.dll"))["Schema"];
        var contract = schema.AsArray().Single(entry => (string)entry["Key"] == "api-ms-win-core-file-l1-1-1");
        Assert.That((string)contract["Value"].AsArray().Single(), Is.EqualTo("kernelbase.dll"));
    }

    [TestCase("apisetsdll", "apisetschema.v6.dll", "api-ms-win-core-handle-l1-1-0 -> [ kernelbase.dll ]")]
    [TestCase("imports", "changepk.exe", "Function EventRegister")]
    [TestCase("exports", "DevicePairingFolder.dll", "Name : DllGetClassObject")]
    [TestCase("manifest", "apisetschema.v6.dll", "No embedded pe manifest")]
    public void PrintsFileInformation(string command, string fileName, string expectedOutput)
    {
        var output = RunSuccessfully(command, TestEnvironment.TestDataPath(fileName));

        Assert.That(output, Does.Contain(expectedOutput));
    }

    [Test]
    public void WcpexPrintsOnlyTheDecompressedXml()
    {
        var output = RunSuccessfully("wcpex", TestEnvironment.TestDataPath("schedsvc.dll.manifest.dcm"));
        var expected = File.ReadAllText(TestEnvironment.TestDataPath("schedsvc.dll.manifest"));

        Assert.That(output, Is.EqualTo(expected + Environment.NewLine));
    }

    [TestCase("unknown")]
    [TestCase("imports")]
    [TestCase("modules", "--cache", "example.dll")]
    [TestCase("modules", "example.dll", "-j")]
    [TestCase("chain", "-d", "2", "example.dll")]
    [TestCase("chain", "--depth", "invalid", "example.dll")]
    [TestCase("exports", "--depth", "1", "example.dll")]
    [TestCase("wcpex", "--json", "example.manifest")]
    public void RejectsInvalidArguments(params string[] arguments)
    {
        var (exitCode, output, error) = RunCli(arguments);
        Assert.That(exitCode, Is.Not.Zero);
        Assert.That(output, Is.Empty);
        Assert.That(error, Does.Contain("ERROR(S)"));
    }

    [Test]
    public void NegativeDepthDoesNotStartAnUnlimitedWalk()
    {
        var (exitCode, output, error) = RunCli("chain", WriteModule("Host.dll"), "--depth", "-1");
        Assert.That(exitCode, Is.EqualTo(1));
        Assert.That(output, Is.Empty);
        Assert.That(error, Does.Contain("depth").IgnoreCase);
    }

    [TestCase("")]
    [TestCase(" ")]
    public void WcpexRejectsEmptyPaths(string path)
    {
        var (exitCode, output, error) = RunCli("wcpex", path);
        Assert.That(exitCode, Is.EqualTo(1));
        Assert.That(output, Is.Empty);
        Assert.That(error, Is.Not.Empty);
    }

    [TestCase("assemblyrefs", typeof(BinaryCache), "-ClrPhlib : ClrPhlib,")]
    [TestCase("assemblyrefs", typeof(BinaryCache), "-LibSxS : LibSxS,")]
    [TestCase("modulerefs", typeof(LibSxS.Delta.DeltaAPI), "-msdelta.dll")]
    public void PrintsManagedReferences(string command, Type type, string expectedReference)
    {
        var output = RunSuccessfully(command, type.Assembly.Location);

        Assert.That(output, Does.Contain(expectedReference));
    }

    [Test]
    public void InvalidRuntimeConfigStillAllowsLocalProbingWithoutHostDiagnostics()
    {
        var host = WriteAssembly("Host", "Private");
        var local = WriteModule("Private.dll");
        File.WriteAllText(Path.ChangeExtension(host, ".runtimeconfig.json"), "{");

        var imports = RunJson("chain", "--depth", "1", host)["Dependencies"].AsArray();
        Assert.That((string)imports.Single()["Filepath"], Is.EqualTo(local));
    }

    [Test]
    public void AssemblyReferenceJsonReportsTheRequestedVersion()
    {
        var path = WriteAssembly("Host", "Library", "Missing");
        ManagedTestImage.Write(TempPath("Library.dll"), Machine.Amd64, major: 2);

        var json = RunJson("assemblyrefs", path);
        var expected = JsonNode.Parse("""
            { "AssemblyReferences": [
                { "Name": "Library", "Version": "1.0.0.0", "IsWindowsRuntime": false },
                { "Name": "Missing", "Version": "1.0.0.0", "IsWindowsRuntime": false }
            ] }
            """);
        Assert.That(JsonNode.DeepEquals(json, expected), Is.True, json.ToString());

        var text = RunSuccessfully("assemblyrefs", path);
        Assert.That(text, Does.Contain("-Library : Library, Version=2.0.0.0"));
        Assert.That(text, Does.Contain($"-Missing{Environment.NewLine}"));
    }

    [Test]
    public void PrintsModuleReferencesAsJsonStrings()
    {
        var path = typeof(LibSxS.Delta.DeltaAPI).Assembly.Location;
        var modules = RunJson("modulerefs", path)["ModuleReferences"].AsArray();
        Assert.That(modules.Select(name => (string)name), Does.Contain("msdelta.dll"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ImportListingReportsUnreadableEntriesOnStandardError(bool json)
    {
        var path = TempPath("Unreadable.exe");
        ImportTestImage.WriteWithUnreadableImport(path);
        var (exitCode, output, error) = RunCli(json ? ["imports", "--json", path] : ["imports", path]);
        Assert.That(exitCode, Is.Zero, error);
        Assert.That(error, Does.Contain("unreadable").And.Contain("ADVAPI32.dll").And.Contain(path));
        Assert.That(output, Does.Contain("EventRegister"));
        if (json)
        {
            var descriptor = JsonNode.Parse(output)["Imports"][0];
            Assert.That((int)descriptor["NumberOfEntries"], Is.EqualTo(descriptor["ImportList"].AsArray().Count + 1));
        }
    }

    [Test]
    public void PrintsImportDescriptorsAndSymbolsAsJson()
    {
        var imports = RunJson("imports", TestEnvironment.TestDataPath("changepk.exe"))["Imports"].AsArray();
        var dll = imports.Single(d => (string)d["Name"] == "ADVAPI32.dll");
        var symbol = dll["ImportList"].AsArray().Single(s => (string)s["Name"] == "EventRegister");
        Assert.That((string)symbol["ModuleName"], Is.EqualTo("ADVAPI32.dll"));
        Assert.That((bool)symbol["ImportByOrdinal"], Is.False);
    }

    [Test]
    public void PrintsExportsAsJson()
    {
        var exports = RunJson("exports", TestEnvironment.TestDataPath("DevicePairingFolder.dll"))["Exports"].AsArray();
        Assert.That(exports.Select(e => (string)e["Name"]), Is.EquivalentTo(new[] { "DllCanUnloadNow", "DllGetClassObject" }));
    }

    [Test]
    public void PrintsFlatModulesWithSeparateNamesPathsAndStrategies()
    {
        const string name = "Helper, (1).dll";
        var host = WriteModule("Host.dll", name, "Missing.dll");
        var helper = WriteModule(name, "Transitive.dll");

        var modules = RunJson("modules", "--depth", "1", host)["Modules"];
        var expected = JsonSerializer.SerializeToNode(new[]
        {
            new { ModuleName = "Host.dll", Filepath = host, SearchStrategy = "ROOT" },
            new { ModuleName = name, Filepath = helper, SearchStrategy = "ApplicationDirectory" },
            new { ModuleName = "Missing.dll", Filepath = (string)null, SearchStrategy = "NOT_FOUND" }
        });
        Assert.That(JsonNode.DeepEquals(modules, expected), Is.True, modules.ToString());
        var text = RunSuccessfully("modules", "--depth", "2", host);
        Assert.That(text, Does.Contain("[NOT_FOUND] Transitive.dll :"));
    }

    [Test]
    public void PrintsDelayImportFlagsOnlyInTheChain()
    {
        var host = WriteModule("Host.dll", "Missing.dll", "Plugin.dll");
        var plugin = TempPath("Plugin.dll");
        ImportTestImage.WriteWithDelayImport(plugin);

        var chain = RunSuccessfully("chain", "--depth", "2", host);
        Assert.That(chain, Does.Contain("|  ├ Missing.dll (NOT_FOUND) :"));
        Assert.That(chain, Does.Contain("|  |  ├ Missing.dll (NOT_FOUND) (DELAY_IMPORT) :"));
        Assert.That(RunSuccessfully("modules", "--depth", "1", plugin), Does.Not.Contain("(DELAY_IMPORT)"));

        var imports = RunJson("chain", "--depth", "1", plugin)["Dependencies"].AsArray();
        var delayed = imports.Single(d => (string)d["ModuleName"] == "Missing.dll");
        Assert.That((bool)delayed["DelayImport"], Is.True);
        Assert.That((string)delayed["SearchStrategy"], Is.EqualTo("NOT_FOUND"));
        Assert.That((string)delayed["Filepath"], Is.Null);
        var modules = RunJson("modules", "--depth", "1", plugin)["Modules"].AsArray();
        Assert.That(modules.Any(m => m.AsObject().ContainsKey("DelayImport")), Is.False);
    }

    [Test]
    public void PrintsOnlyDirectImportsAtDepthOne()
    {
        var output = RunSuccessfully("chain", "--depth", "1", TestEnvironment.TestDataPath("changepk.exe"));

        Assert.That(output, Does.StartWith("├ changepk.exe (ROOT)"));
        Assert.That(output, Does.Contain("|  ├ KERNEL32.dll ("));
        Assert.That(output, Does.Not.Contain("|  |  "), "Second-level dependency rows");
    }

    [Test]
    public void PrintsTransitiveImportsAtDepthTwo()
    {
        var chain = RunJson("chain", "--depth", "2", TestEnvironment.TestDataPath("changepk.exe"));
        var transitive = chain["Dependencies"].AsArray().SelectMany(d => d["Dependencies"].AsArray());
        Assert.That(transitive, Is.Not.Empty);
        Assert.That(transitive.SelectMany(d => d["Dependencies"].AsArray()), Is.Empty);
    }

    [Test]
    public void PrintsDirectManagedDependenciesOfTheTestAssembly()
    {
        var path = typeof(CommandLineTests).Assembly.Location;
        var library = typeof(BinaryCache).Assembly.Location;
        var output = RunSuccessfully("chain", "--depth", "1", path);
        Assert.That(output, Does.Contain($"|  ├ DependenciesLib.dll (ClrAssembly) : {library}"));
        Assert.That(output, Does.Not.Contain("|  |  "));

        var root = RunJson("chain", "--depth", "1", path);
        Assert.That(root.AsObject().Select(pair => pair.Key),
            Is.EquivalentTo(new[] { "ModuleName", "Filepath", "SearchStrategy", "DelayImport", "Dependencies" }));
        Assert.That((string)root["ModuleName"], Is.EqualTo(Path.GetFileName(path)));
        Assert.That((string)root["Filepath"], Is.EqualTo(path));
        Assert.That((string)root["SearchStrategy"], Is.EqualTo("ROOT"));
        Assert.That((bool)root["DelayImport"], Is.False);
        var dependency = root["Dependencies"].AsArray().Single(item => (string)item["Filepath"] == library);
        Assert.That((string)dependency["SearchStrategy"], Is.EqualTo("ClrAssembly"));
        Assert.That((bool)dependency["DelayImport"], Is.False);
    }

    [Test]
    public void PrintsChainsBeyondTheDefaultJsonDepth()
    {
        const int depth = 150;
        for (int i = 0; i < depth; i++)
            WriteModule($"Node{i}.dll", $"Node{i + 1}.dll");
        WriteModule($"Node{depth}.dll");

        var item = RunJson("chain", TempPath("Node0.dll"));
        for (int i = 0; i < depth; i++)
            item = item["Dependencies"].AsArray().Single();
        Assert.That((string)item["ModuleName"], Is.EqualTo($"Node{depth}.dll"));
    }

    [Test]
    public void ReportsMissingFile()
    {
        var path = TempPath("Missing file.dll");
        var (exitCode, output, error) = RunCli("modules", path, "--json");
        Assert.That(exitCode, Is.Not.Zero);
        Assert.That(output, Is.Empty);
        Assert.That(error, Does.Contain(path));
    }

    [TestCase("changepk.exe")]
    [TestCase("DevicePairingFolder.dll")]
    [TestCase("apisetschema.v6.dll")]
    public void PrintsRawManifestAsJson(string fileName)
    {
        var path = TestEnvironment.TestDataPath(fileName);
        var json = RunJson("manifest", path);
        Assert.That((string)json["Manifest"], Is.EqualTo(PeSnapshot.Read(path, PeReadOptions.Manifest).Manifest));
    }

    [Test]
    public void EmbeddedManifestBomIsPreservedOnlyInRawJson()
    {
        const string manifest = "\uFEFF" + """
            <?xml version="1.0"?>
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
              <file name="Helper.dll" />
            </assembly>
            """;
        var path = TempPath("WithBom.dll");
        ManifestTestImage.WriteDll(path, 1, manifest);

        Assert.That((string)RunJson("manifest", path)["Manifest"], Is.EqualTo(manifest));
        var text = RunSuccessfully("manifest", path);
        Assert.That(text, Does.Contain("Helper.dll"));
        Assert.That(text.Contains('\uFEFF'), Is.False);
        Assert.That(RunSuccessfully("sxsentries", path), Does.Contain("[+] Helper.dll"));
    }

    [Test]
    public void ManifestJsonPreservesRawTextWhenXmlIsMalformed()
    {
        var bytes = File.ReadAllBytes(TestEnvironment.TestDataPath("changepk.exe"));
        var closingTag = bytes.AsSpan().IndexOf("</assembly>"u8);
        Assert.That(closingTag, Is.GreaterThan(0));
        bytes[closingTag + 2] = (byte)'X';
        var file = TempPath("BadManifest.exe");
        File.WriteAllBytes(file, bytes);

        var json = RunJson("manifest", file);
        Assert.That((string)json["Manifest"], Does.Contain("</Xssembly>"));
    }

    [TestCase("changepk.exe", "<requestedExecutionLevel level=\"requireAdministrator\" />")]
    [TestCase("SystemSettings.exe", "<assembly xmlns=\"urn:schemas-microsoft-com:asm.v1\" xmlns:asmv3=\"urn:schemas-microsoft-com:asm.v3\" manifestVersion=\"1.0\">")]
    [TestCase("DevicePairingFolder.dll", "<assemblyIdentity name=\"Microsoft.Windows.Shell.DevicePairingFolder\" processorArchitecture=\"amd64\"")]
    public void PrintsEmbeddedManifest(string fileName, string expectedManifest)
    {
        var output = RunSuccessfully("manifest", TestEnvironment.TestDataPath(fileName));
        Assert.That(output, Does.Contain(expectedManifest).IgnoreCase);

        using var reader = new StringReader(output);
        reader.ReadLine(); // Skip the filename printed before the manifest.
        Assert.That(() => XElement.Load(reader), Throws.Nothing);
    }

    private static JsonNode RunJson(string verb, params string[] arguments) =>
        JsonNode.Parse(RunSuccessfully([verb, "--json", .. arguments]), documentOptions: new() { MaxDepth = 2048 });

    private static string RunSuccessfully(params string[] arguments)
    {
        var (exitCode, output, error) = RunCli(arguments);
        Assert.That(exitCode, Is.Zero, error);
        Assert.That(error, Is.Empty);
        return output;
    }

    private static (int ExitCode, string StandardOutput, string StandardError) RunCli(params string[] arguments)
    {
        var result = Cli.Wrap(Path.Combine(TestContext.CurrentContext.TestDirectory, "Dependencies.exe"))
            .WithArguments(arguments)
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync()
            .GetAwaiter()
            .GetResult();
        return (result.ExitCode, result.StandardOutput, result.StandardError);
    }
}
