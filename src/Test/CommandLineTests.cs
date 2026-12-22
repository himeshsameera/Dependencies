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
    [TestCase("-h", "-imports")]
    [TestCase("-help", "-imports")]
    public void PrintsUsage(params string[] arguments)
    {
        var output = RunSuccessfully(arguments);

        Assert.That(output, Does.Contain("Usage : Dependencies.exe [-h] [-json] [-depth DEPTH]"));
        Assert.That(output, Does.Not.Contain("-cache"));
    }

    [TestCase("-knowndll", "ntdll.dll")]
    [TestCase("-apisets", "api-ms-win-")]
    public void PrintsSystemInformation(string command, string expectedOutput)
    {
        var output = RunSuccessfully(command);

        Assert.That(output, Does.Contain(expectedOutput).IgnoreCase);
    }

    [Test]
    public void PrintsKnownDllsByArchitectureAsJson()
    {
        var dlls = RunJson("-knowndll");
        Assert.That(dlls["x64"].AsArray().Select(name => (string)name), Does.Contain("ntdll.dll").IgnoreCase);
        Assert.That(dlls["x86"], Is.TypeOf<JsonArray>());
    }

    [Test]
    public void PrintsOnlyHeaderWhenNoSideBySideDependencies()
    {
        var executable = TestEnvironment.TestDataPath("changepk.exe");
        var output = RunSuccessfully("-sxsentries", executable);

        Assert.That(output.TrimEnd(), Is.EqualTo($"[-] sxs dependencies for executable : {executable}"));
    }

    [Test]
    public void ReportsCorruptCompressedManifest()
    {
        var host = WriteModule("Host.dll");
        File.WriteAllBytes(host + ".manifest", "DCM\u0001"u8);

        Assert.That(RunSuccessfully("-sxsentries", host), Does.Contain("[x] Error while parsing sxs dependencies"));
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

        var output = RunSuccessfully("-sxsentries", host);
        Assert.That(output, Does.StartWith($"[-] sxs dependencies for executable : {host}"));
        Assert.That(output, Does.Contain($@"[+] Helper.dll : {TempDirectory}\Helper.dll"));
        Assert.That(output, Does.Contain("[x] Invalid.dll : file ???"));
    }

    [Test]
    public void PrintsApiSetContractsAndHostsAsJson()
    {
        var schema = RunJson("-apisetsdll", TestEnvironment.TestDataPath("apisetschema.v6.dll"))["Schema"];
        var contract = schema.AsArray().Single(entry => (string)entry["Key"] == "api-ms-win-core-file-l1-1-1");
        Assert.That((string)contract["Value"].AsArray().Single(), Is.EqualTo("kernelbase.dll"));
    }

    [TestCase("-apisetsdll", "apisetschema.v6.dll", "api-ms-win-core-handle-l1-1-0 -> [ kernelbase.dll ]")]
    [TestCase("-imports", "changepk.exe", "Function EventRegister")]
    [TestCase("-exports", "DevicePairingFolder.dll", "Name : DllGetClassObject")]
    [TestCase("-manifest", "apisetschema.v6.dll", "No embedded pe manifest")]
    public void PrintsFileInformation(string command, string fileName, string expectedOutput)
    {
        var output = RunSuccessfully(command, TestEnvironment.TestDataPath(fileName));

        Assert.That(output, Does.Contain(expectedOutput));
    }

    [TestCase(192, 128, true)]
    [TestCase(192, 16, false)]  // Inside the DOS header
    [TestCase(129, 128, false)] // Truncated signature
    [TestCase(32, 128, false)]  // Truncated DOS header
    public void IdentifiesUnsupportedNeFilesOnlyWithACompleteSignature(int length, int offset, bool isNe)
    {
        var path = Path.Combine(TempDirectory, "example.tmp");
        var bytes = new byte[192];
        "MZ"u8.CopyTo(bytes);
        bytes[0x3c] = (byte)offset; // e_lfanew
        "NE"u8.CopyTo(bytes.AsSpan(offset));
        File.WriteAllBytes(path, bytes.AsSpan(0, length));

        var (exitCode, output, error) = RunCli("-json", "-imports", path);
        Assert.That(output, Is.Empty);
        Assert.That(error, Does.Contain(path));
        if (isNe)
        {
            Assert.That(exitCode, Is.Not.Zero);
            Assert.That(error, Does.Contain("Unsupported 16-bit NE"));
        }
        else
            Assert.That(error, Does.Contain("Could not load file"));
    }

    [Test]
    public void WcpexPrintsOnlyTheDecompressedXml()
    {
        var output = RunSuccessfully("-wcpex", TestEnvironment.TestDataPath("schedsvc.dll.manifest.dcm"));
        var expected = File.ReadAllText(TestEnvironment.TestDataPath("schedsvc.dll.manifest"));

        Assert.That(output, Is.EqualTo(expected + Environment.NewLine));
    }

    [TestCase("-wcpex", "-json")]
    [TestCase("-json", "-wcpex")]
    public void RejectsJsonForWcpex(string first, string second)
    {
        var (exitCode, output, error) = RunCli(first, second, TestEnvironment.TestDataPath("schedsvc.dll.manifest.dcm"));
        Assert.That(exitCode, Is.Not.Zero);
        Assert.That(output, Is.Empty);
        Assert.That(error, Does.Contain("-json is not supported with -wcpex"));
    }

    [TestCase("-assemblyrefs", typeof(BinaryCache), "-ClrPhlib : ClrPhlib,")]
    [TestCase("-assemblyrefs", typeof(BinaryCache), "-LibSxS : LibSxS,")]
    [TestCase("-modulerefs", typeof(LibSxS.Delta.DeltaAPI), "-msdelta.dll")]
    public void PrintsManagedReferences(string command, Type type, string expectedReference)
    {
        var output = RunSuccessfully(command, type.Assembly.Location);

        Assert.That(output, Does.Contain(expectedReference));
    }

    [Test]
    public void InvalidRuntimeConfigStillAllowsLocalProbingWithoutHostDiagnostics()
    {
        var host = Path.Combine(TempDirectory, "Host.dll");
        ManagedTestImage.Write(host, Machine.Amd64, references: ["Private"]);
        var local = WriteModule("Private.dll");
        File.WriteAllText(Path.ChangeExtension(host, ".runtimeconfig.json"), "{");

        var imports = RunJson("-chain", "-depth", "1", host)["Dependencies"].AsArray();
        Assert.That((string)imports.Single()["Filepath"], Is.EqualTo(local));
    }

    [Test]
    public void AssemblyReferenceJsonReportsTheRequestedVersion()
    {
        var path = Path.Combine(TempDirectory, "Host.dll");
        ManagedTestImage.Write(path, Machine.Amd64, major: 1, references: ["Library", "Missing"]);
        ManagedTestImage.Write(Path.Combine(TempDirectory, "Library.dll"), Machine.Amd64, major: 2);

        var json = RunJson("-assemblyrefs", path);
        var expected = JsonNode.Parse("""
            { "AssemblyReferences": [
                { "Name": "Library", "Version": "1.0.0.0", "IsWindowsRuntime": false },
                { "Name": "Missing", "Version": "1.0.0.0", "IsWindowsRuntime": false }
            ] }
            """);
        Assert.That(JsonNode.DeepEquals(json, expected), Is.True, json.ToString());

        var text = RunSuccessfully("-assemblyrefs", path);
        Assert.That(text, Does.Contain("-Library : Library, Version=2.0.0.0"));
        Assert.That(text, Does.Contain($"-Missing{Environment.NewLine}"));
    }

    [Test]
    public void PrintsModuleReferencesAsJsonStrings()
    {
        var path = typeof(LibSxS.Delta.DeltaAPI).Assembly.Location;
        var modules = RunJson("-modulerefs", path)["ModuleReferences"].AsArray();
        Assert.That(modules.Select(name => (string)name), Does.Contain("msdelta.dll"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ImportListingReportsUnreadableEntriesOnStandardError(bool json)
    {
        var path = Path.Combine(TempDirectory, "Unreadable.exe");
        ImportTestImage.WriteWithUnreadableImport(path);
        var (exitCode, output, error) = RunCli(json ? ["-json", "-imports", path] : ["-imports", path]);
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
        var imports = RunJson("-imports", TestEnvironment.TestDataPath("changepk.exe"))["Imports"].AsArray();
        var dll = imports.Single(d => (string)d["Name"] == "ADVAPI32.dll");
        var symbol = dll["ImportList"].AsArray().Single(s => (string)s["Name"] == "EventRegister");
        Assert.That((string)symbol["ModuleName"], Is.EqualTo("ADVAPI32.dll"));
        Assert.That((bool)symbol["ImportByOrdinal"], Is.False);
    }

    [Test]
    public void PrintsExportsAsJson()
    {
        var exports = RunJson("-exports", TestEnvironment.TestDataPath("DevicePairingFolder.dll"))["Exports"].AsArray();
        Assert.That(exports.Select(e => (string)e["Name"]), Is.EquivalentTo(new[] { "DllCanUnloadNow", "DllGetClassObject" }));
    }

    [Test]
    public void PrintsFlatModulesWithSeparateNamesPathsAndStrategies()
    {
        const string name = "Helper, (1).dll";
        var host = WriteModule("Host.dll", name, "Missing.dll");
        var helper = WriteModule(name, "Transitive.dll");

        var modules = RunJson("-modules", "-depth", "1", host)["Modules"];
        var expected = JsonSerializer.SerializeToNode(new[]
        {
            new { ModuleName = "Host.dll", Filepath = host, SearchStrategy = "ROOT" },
            new { ModuleName = name, Filepath = helper, SearchStrategy = "ApplicationDirectory" },
            new { ModuleName = "Missing.dll", Filepath = (string)null, SearchStrategy = "NOT_FOUND" }
        });
        Assert.That(JsonNode.DeepEquals(modules, expected), Is.True, modules.ToString());
        var text = RunSuccessfully("-modules", "-depth", "2", host);
        Assert.That(text, Does.Contain("[NOT_FOUND] Transitive.dll :"));
    }

    [Test]
    public void PrintsDelayImportFlagsOnlyInTheChain()
    {
        var host = WriteModule("Host.dll", "Missing.dll", "Plugin.dll");
        var plugin = Path.Combine(TempDirectory, "Plugin.dll");
        ImportTestImage.WriteWithDelayImport(plugin);

        var chain = RunSuccessfully("-chain", "-depth", "2", host);
        Assert.That(chain, Does.Contain("|  ├ Missing.dll (NOT_FOUND) :"));
        Assert.That(chain, Does.Contain("|  |  ├ Missing.dll (NOT_FOUND) (DELAY_IMPORT) :"));
        Assert.That(RunSuccessfully("-modules", "-depth", "1", plugin), Does.Not.Contain("(DELAY_IMPORT)"));

        var imports = RunJson("-chain", "-depth", "1", plugin)["Dependencies"].AsArray();
        var delayed = imports.Single(d => (string)d["ModuleName"] == "Missing.dll");
        Assert.That((bool)delayed["DelayImport"], Is.True);
        Assert.That((string)delayed["SearchStrategy"], Is.EqualTo("NOT_FOUND"));
        Assert.That((string)delayed["Filepath"], Is.Null);
        var modules = RunJson("-modules", "-depth", "1", plugin)["Modules"].AsArray();
        Assert.That(modules.Any(m => m.AsObject().ContainsKey("DelayImport")), Is.False);
    }

    [Test]
    public void PrintsOnlyDirectImportsAtDepthOne()
    {
        var output = RunSuccessfully("-chain", "-depth", "1", TestEnvironment.TestDataPath("changepk.exe"));

        Assert.That(output, Does.StartWith("├ changepk.exe (ROOT)"));
        Assert.That(output, Does.Contain("|  ├ KERNEL32.dll ("));
        Assert.That(output, Does.Not.Contain("|  |  "), "Second-level dependency rows");
    }

    [Test]
    public void PrintsTransitiveImportsAtDepthTwo()
    {
        var chain = RunJson("-chain", "-d", "2", TestEnvironment.TestDataPath("changepk.exe"));
        var transitive = chain["Dependencies"].AsArray().SelectMany(d => d["Dependencies"].AsArray());
        Assert.That(transitive, Is.Not.Empty);
        Assert.That(transitive.SelectMany(d => d["Dependencies"].AsArray()), Is.Empty);
    }

    [Test]
    public void PrintsDirectManagedDependenciesOfTheTestAssembly()
    {
        var path = typeof(CommandLineTests).Assembly.Location;
        var library = typeof(BinaryCache).Assembly.Location;
        var output = RunSuccessfully("-chain", "-depth", "1", path);
        Assert.That(output, Does.Contain($"|  ├ DependenciesLib.dll (ClrAssembly) : {library}"));
        Assert.That(output, Does.Not.Contain("|  |  "));

        var root = RunJson("-chain", "-depth", "1", path);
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

        var item = RunJson("-chain", Path.Combine(TempDirectory, "Node0.dll"));
        for (int i = 0; i < depth; i++)
            item = item["Dependencies"].AsArray().Single();
        Assert.That((string)item["ModuleName"], Is.EqualTo($"Node{depth}.dll"));
    }

    [TestCase("-cache", "-modules")]
    [TestCase("-modules", "-cache")]
    public void RejectsRemovedCacheSwitch(string first, string second)
    {
        var (exitCode, output, error) = RunCli(first, second, TestEnvironment.TestDataPath("changepk.exe"));
        Assert.That(exitCode, Is.Not.Zero);
        Assert.That(output, Is.Empty);
        Assert.That(error, Does.Contain("Unknown option: -cache"));
    }

    [TestCase("changepk.exe")]
    [TestCase("DevicePairingFolder.dll")]
    [TestCase("apisetschema.v6.dll")]
    public void PrintsRawManifestAsJson(string fileName)
    {
        var path = TestEnvironment.TestDataPath(fileName);
        var json = RunJson("-manifest", path);
        Assert.That((string)json["Manifest"], Is.EqualTo(PeSnapshot.Read(path, PeReadOptions.Manifest).Manifest));
    }

    [Test]
    public void ManifestJsonPreservesRawTextWhenXmlIsMalformed()
    {
        var bytes = File.ReadAllBytes(TestEnvironment.TestDataPath("changepk.exe"));
        var closingTag = bytes.AsSpan().IndexOf("</assembly>"u8);
        Assert.That(closingTag, Is.GreaterThan(0));
        bytes[closingTag + 2] = (byte)'X';
        var file = Path.Combine(TempDirectory, "BadManifest.exe");
        File.WriteAllBytes(file, bytes);

        var json = RunJson("-manifest", file);
        Assert.That((string)json["Manifest"], Does.Contain("</Xssembly>"));
    }

    [TestCase("changepk.exe", "<requestedExecutionLevel level=\"requireAdministrator\" />")]
    [TestCase("SystemSettings.exe", "<assembly xmlns=\"urn:schemas-microsoft-com:asm.v1\" xmlns:asmv3=\"urn:schemas-microsoft-com:asm.v3\" manifestVersion=\"1.0\">")]
    [TestCase("DevicePairingFolder.dll", "<assemblyIdentity name=\"Microsoft.Windows.Shell.DevicePairingFolder\" processorArchitecture=\"amd64\"")]
    public void PrintsEmbeddedManifest(string fileName, string expectedManifest)
    {
        var output = RunSuccessfully("-manifest", TestEnvironment.TestDataPath(fileName));
        Assert.That(output, Does.Contain(expectedManifest).IgnoreCase);

        using var reader = new StringReader(output);
        reader.ReadLine(); // Skip the filename printed before the manifest.
        Assert.That(() => XElement.Load(reader), Throws.Nothing);
    }

    private static JsonNode RunJson(params string[] arguments) =>
        JsonNode.Parse(RunSuccessfully(["-json", .. arguments]), documentOptions: new() { MaxDepth = 2048 });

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
