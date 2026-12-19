using NUnit.Framework;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class CommandLineTests
{
    // TestEnvironment gives each parallel test its own fixture instance.
    private DirectoryInfo temporaryDirectory;
    private string TempDirectory => (temporaryDirectory ??= Directory.CreateTempSubdirectory("Dependencies.")).FullName;

    [TearDown]
    public void CleanUp() => temporaryDirectory?.Delete(recursive: true);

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
    public void ReportsCorruptCompressedManifestAndStillResolvesImports()
    {
        var host = Path.Combine(TempDirectory, "Host.dll");
        WriteModule(host, "Helper.dll");
        WriteModule(Path.Combine(TempDirectory, "Helper.dll"));
        File.WriteAllBytes(host + ".manifest", "DCM\u0001"u8);

        Assert.That(RunSuccessfully("-sxsentries", host), Does.Contain("[x] Error while parsing sxs dependencies"));
        Assert.That(RunSuccessfully("-modules", host), Does.Contain("[ApplicationDirectory] Helper.dll"));
    }

    [Test]
    public void PrintsSideBySideEntries()
    {
        var executable = TestEnvironment.TestDataPath("SystemSettings.exe");
        var output = RunSuccessfully("-sxsentries", executable);

        // The AMD64 Common Controls assembly requested by SystemSettings.exe may be absent on ARM64.
        const string assemblyPrefix = "amd64_microsoft.windows.common-controls_6595b64144ccf1df_6.0.";
        var expectedEntry = Directory.GetFiles(SxsSearcher.WinSxsManifestDir, assemblyPrefix + "*.manifest").Length > 0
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
        var output = RunSuccessfully("-apisetsdll", TestEnvironment.TestDataPath(fileName));

        // The v2/v4 readers omit the "api-" prefix used by the v6 reader.
        Assert.That(output, Does.Contain("ms-win-core-handle-l1-1-0 -> [ kernelbase.dll ]"));
    }

    [Test]
    public void PrintsApiSetContractsAndHostsAsJson()
    {
        var schema = RunJson("-apisetsdll", TestEnvironment.TestDataPath("apisetschema.v6.dll"))["Schema"];
        var contract = schema.AsArray().Single(entry => (string)entry["Key"] == "api-ms-win-core-file-l1-1-1");
        Assert.That((string)contract["Value"].AsArray().Single(), Is.EqualTo("kernelbase.dll"));
    }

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

        var (exitCode, output, error) = TestEnvironment.RunCli("-json", "-imports", path);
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

    [TestCase("schedsvc.dll.manifest.dcm", "schedsvc.dll.manifest")]
    [TestCase("schedsvc.dll.manifest", "schedsvc.dll.manifest")]
    [TestCase("with-declaration.manifest", "with-declaration.manifest")]
    public void PrintsManifestXmlVerbatim(string inputFile, string expectedXmlFile)
    {
        var output = RunSuccessfully("-wcpex", TestEnvironment.TestDataPath(inputFile));
        var expected = File.ReadAllText(TestEnvironment.TestDataPath(expectedXmlFile));

        Assert.That(output, Is.EqualTo(expected + Environment.NewLine));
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
    public void AssemblyReferenceJsonReportsTheRequestedVersion()
    {
        var directory = TempDirectory;
        var path = Path.Combine(directory, "Host.dll");
        ManagedTestImage.Write(path, Machine.Amd64, major: 1, references: ["Library"]);
        ManagedTestImage.Write(Path.Combine(directory, "Library.dll"), Machine.Amd64, major: 2);

        var json = RunJson("-assemblyrefs", path);
        var expected = JsonNode.Parse("""
            { "AssemblyReferences": [ { "Name": "Library", "Version": "1.0.0.0", "IsWindowsRuntime": false } ] }
            """);
        Assert.That(JsonNode.DeepEquals(json, expected), Is.True, json.ToString());
        Assert.That(RunSuccessfully("-assemblyrefs", path), Does.Contain("Library, Version=2.0.0.0"));
    }

    [Test]
    public void PrintsModuleReferencesAsJsonStrings()
    {
        var path = typeof(LibSxS.Delta.DeltaAPI).Assembly.Location;
        var modules = RunJson("-modulerefs", path)["ModuleReferences"].AsArray();
        Assert.That(modules.Select(name => (string)name), Does.Contain("msdelta.dll"));
    }

    [Test]
    public void ListsMscorlibQCallOnlyInMetadata()
    {
        var mscorlib = Path.Combine(FrameworkRuntimeDirectory("Framework64"), "mscorlib.dll");
        var clr = Path.Combine(Path.GetDirectoryName(mscorlib), "clr.dll");

        Assert.That(RunSuccessfully("-modulerefs", mscorlib), Does.Contain("-QCall"));
        var output = RunSuccessfully("-modules", "-depth", "1", mscorlib);
        Assert.That(output, Does.Contain($"clr.dll : {clr}").IgnoreCase);
        Assert.That(output, Does.Not.Contain("QCall"));
    }

    [Test]
    public void WindowsBaseKeepsPresentationHostInMetadataWithoutReportingAMissingDependency()
    {
        var path = typeof(System.Windows.DependencyObject).Assembly.Location;
        const string host = "PresentationHost_cor3.dll";
        Assert.That(RunSuccessfully("-modulerefs", path), Does.Contain("-" + host));

        var modules = RunSuccessfully("-modules", "-depth", "1", path);
        Assert.That(modules, Does.Not.Contain("[NOT_FOUND] " + host).IgnoreCase);
        Assert.That(modules, Does.Contain("PresentationNative_cor3.dll").IgnoreCase);
    }

    private static string FrameworkRuntimeDirectory(string framework)
    {
        var runtime = TestEnvironment.FrameworkDirectory(framework);
        if (framework == "FrameworkArm64" && !Directory.Exists(runtime))
            Assert.Ignore("The ARM64 .NET Framework runtime is not installed.");
        return runtime;
    }

    [TestCase(Machine.I386, "Framework")]
    [TestCase(Machine.Amd64, "Framework64")]
    public void UsesClr2ForLegacyFrameworkAssembliesAndNativeHelpers(Machine machine, string framework)
    {
        var directory = TempDirectory;
        var path = Path.Combine(directory, "Legacy.dll");
        ManagedTestImage.Write(path, machine, major: 2, references: ["mscorlib", "System"],
            imports: ["mscorwks.dll", "fusion.dll"]);
        var runtime = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "Microsoft.NET", framework, "v2.0.50727");
        var references = RunSuccessfully("-assemblyrefs", path);
        foreach (var name in new[] { "mscorlib", "System" })
        {
            if (File.Exists(Path.Combine(runtime, name + ".dll")))
                Assert.That(references, Does.Contain($"-{name} : {name}, Version=2.0.0.0"));
            else
                Assert.That(references, Does.Contain($"-{name}{Environment.NewLine}"));
        }

        var modules = RunSuccessfully("-modules", "-depth", "1", path);
        foreach (var name in new[] { "mscorwks.dll", "fusion.dll" })
        {
            if (File.Exists(Path.Combine(runtime, name)))
                Assert.That(modules, Does.Contain($@"[ClrRuntime] {name} : {runtime}\{name}").IgnoreCase);
        }
    }

    [TestCase("GAC_32", "mscorlib", "mscorwks.dll", "Framework")]
    [TestCase("GAC_64", "mscorlib", "mscorwks.dll", "Framework64")]
    [TestCase("GAC_MSIL", "System", "perfcounter.dll", "Framework")]
    public void ResolvesLegacyGacHelpersFromClr2(string store, string name, string helper, string framework)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var assembly = Path.Combine(windows, "assembly", store, name, "2.0.0.0__b77a5c561934e089", name + ".dll");
        var expected = Path.Combine(windows, "Microsoft.NET", framework, "v2.0.50727", helper);
        if (!File.Exists(assembly) || !File.Exists(expected))
            Assert.Ignore($"The CLR 2 assembly or helper for {store} is not installed.");

        var output = RunSuccessfully("-modules", "-depth", "1", assembly);
        Assert.That(output, Does.Contain($"[ClrRuntime] {helper} : {expected}").IgnoreCase);
    }

    [Test]
    public void ResolvesBothVersionsOfTheSameStrongNamedFrameworkAssembly()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var path = Path.Combine(windows, "Microsoft.NET", "Framework", "v3.5", "Microsoft.Data.Entity.Build.Tasks.dll");
        if (!File.Exists(path))
            Assert.Ignore(".NET Framework 3.5 is not installed.");

        var output = RunSuccessfully("-assemblyrefs", path);
        foreach (var version in new[] { "2.0.0.0", "3.5.0.0" })
            Assert.That(output, Does.Contain($"-Microsoft.Build.Framework : Microsoft.Build.Framework, Version={version},"));
    }

    [Test]
    public void RuntimeConfigTakesPrecedenceOverClr2References()
    {
        var directory = TempDirectory;
        var path = Path.Combine(directory, "Configured.dll");
        ManagedTestImage.Write(path, Machine.Amd64, major: 2, references: ["mscorlib"], imports: ["mscorwks.dll"]);
        File.WriteAllText(Path.ChangeExtension(path, ".runtimeconfig.json"), """
            { "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": "999.0.0" } } }
            """);
        Assert.That(RunSuccessfully("-assemblyrefs", path), Does.Not.Contain("-mscorlib :"));
        Assert.That(RunSuccessfully("-modules", "-depth", "1", path), Does.Not.Contain("[ClrRuntime] mscorwks.dll"));
    }

    [TestCase(Machine.Arm64, "FrameworkArm64")]
    [TestCase(Machine.Amd64, "Framework64")]
    [TestCase(Machine.I386, "Framework")]
    public void ResolvesMscorlibImportsFromTargetRuntime(Machine architecture, string framework)
    {
        var expected = Path.Combine(FrameworkRuntimeDirectory(framework), "clr.dll");
        var host = Path.Combine(TempDirectory, "Example.dll");
        // Resolve imports for the target even when given the opposite-bitness mscorlib.
        WriteModule(host, architecture, Path.Combine(FrameworkRuntimeDirectory("Framework64"), "mscorlib.dll"));

        var output = RunSuccessfully("-modules", "-depth", "2", host);
        Assert.That(output, Does.Contain($"clr.dll : {expected}").IgnoreCase);
        Assert.That(output, Does.Not.Contain("QCall"));
    }

    [Test]
    public void CoreClrInternalCallsStayInMetadataOnly()
    {
        var directory = TempDirectory;
        var path = Path.Combine(directory, "System.Private.CoreLib.dll");
        WriteModule(path, "QCall", "System.Globalization.Native", "kernel32.dll");

        var metadata = RunSuccessfully("-modulerefs", path);
        Assert.That(metadata, Does.Contain("QCall").And.Contain("System.Globalization.Native"));

        var modules = RunSuccessfully("-modules", "-depth", "1", path);
        Assert.That(modules, Does.Not.Contain("QCall").And.Not.Contain("System.Globalization.Native"));
        Assert.That(modules, Does.Contain("kernel32.dll").IgnoreCase);
    }

    [TestCase("QCall")]
    [TestCase("System.Globalization.Native")]
    public void ResolvesRuntimeNamesAsFilesOutsideCoreLibraries(string name)
    {
        var directory = TempDirectory;
        var host = Path.Combine(directory, "Plugin.dll");
        var library = Path.Combine(directory, name + ".dll");
        WriteModule(host, name);
        WriteModule(library);

        var output = RunSuccessfully("-modules", "-depth", "1", host);
        Assert.That(output, Does.Contain($"[ApplicationDirectory] {name} : {library}").IgnoreCase);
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

    private sealed record ChainItem(string ModuleName, string Filepath, ModuleSearchStrategy SearchStrategy, ChainItem[] Dependencies);
    private sealed record DependencyChain(ChainItem Root, int MaxRecursion, Dictionary<string, ChainItem> GetModules);
    private static readonly JsonSerializerOptions ChainOptions = new() { MaxDepth = 2048 };

    private static DependencyChain ReadChain(params string[] arguments) =>
        JsonSerializer.Deserialize<DependencyChain>(RunSuccessfully(["-json", "-chain", .. arguments]), ChainOptions);

    [Test]
    public void ScopesIsolationAwareManifestRedirectsToTheImportingDll()
    {
        var directory = TempDirectory;
        var host = Path.Combine(directory, "Host.exe");
        WriteModule(host, "Plugin.dll", "Sibling.dll");
        File.WriteAllText(host + ".manifest", """
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                <file name="msvcrt.dll" loadFrom="Default.dll" />
                <file name="SHLWAPI.dll" loadFrom="Shared.dll" />
            </assembly>
            """);
        const string redirect = """
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                <file name="msvcrt.dll" loadFrom="Private.dll" />
            </assembly>
            """;
        ManifestTestImage.WriteDll(Path.Combine(directory, "Plugin.dll"), 2, redirect);
        ManifestTestImage.WriteDll(Path.Combine(directory, "Sibling.dll"), 123, redirect);
        File.WriteAllText(Path.Combine(directory, "Sibling.dll.manifest"), redirect);
        foreach (var target in new[] { "Default.dll", "Shared.dll", "Private.dll" })
            WriteModule(Path.Combine(directory, target));

        var children = ReadChain("-depth", "2", host).Root.Dependencies;
        Check("Plugin.dll", "msvcrt.dll", "Private.dll");
        Check("Plugin.dll", "SHLWAPI.dll", "Shared.dll");
        Check("Sibling.dll", "msvcrt.dll", "Default.dll");

        void Check(string parent, string import, string target)
        {
            var child = children.Single(item => item.ModuleName == parent);
            var dependency = child.Dependencies.Single(item => item.ModuleName == import);
            Assert.That(dependency.SearchStrategy, Is.EqualTo(ModuleSearchStrategy.SxS));
            Assert.That(dependency.Filepath, Is.EqualTo(Path.Combine(directory, target)));
        }
    }

    [Test]
    public void ResolvesTheSameApiSetForTheRootAndItsNativeDependency()
    {
        const string contract = "api-ms-win-core-processthreads-l1-1-0.dll";
        var path = TestEnvironment.TestDataPath("changepk.exe");
        var direct = ReadChain("-depth", "2", path).Root.Dependencies;
        var kernel32 = direct.Single(item => item.ModuleName == "KERNEL32.dll");

        static string Host(ChainItem[] imports) => Path.GetFileName(imports.Single(item => item.ModuleName == contract).Filepath);

        Assert.That(Host(direct), Is.EqualTo("kernel32.dll").IgnoreCase);
        Assert.That(Host(kernel32.Dependencies), Is.EqualTo("kernelbase.dll").IgnoreCase);
    }

    [Test]
    public void KeepsDistinctFailuresForTheSameApiSetAcrossImporters()
    {
        const string contract = "api-ms-win-core-io-l1-1-0.dll";
        var root = Path.Combine(TempDirectory, "kernel32.dll");
        WriteModule(root, contract, "Child.dll");
        WriteModule(Path.Combine(TempDirectory, "Child.dll"), contract);
        WriteModule(Path.Combine(TempDirectory, "Wrong.dll"), Machine.Arm64);
        // The API set selects kernelbase for kernel32 and kernel32 for the child.
        File.WriteAllText(root + ".manifest", """
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                <file name="kernelbase.dll" loadFrom="Wrong.dll" />
                <file name="kernel32.dll" loadFrom="Missing.dll" />
            </assembly>
            """);

        var chain = ReadChain(root);
        var direct = chain.Root.Dependencies.Single(item => item.ModuleName == contract);
        var child = chain.Root.Dependencies.Single(item => item.ModuleName == "Child.dll");
        var indirect = child.Dependencies.Single(item => item.ModuleName == contract);
        Assert.That(direct.SearchStrategy, Is.EqualTo(ModuleSearchStrategy.ArchitectureMismatch));
        Assert.That(indirect.SearchStrategy, Is.EqualTo(ModuleSearchStrategy.NOT_FOUND));
        Assert.That(chain.GetModules.Values.Where(item => item.ModuleName == contract).Select(item => item.SearchStrategy),
            Is.EquivalentTo(new[] { ModuleSearchStrategy.ArchitectureMismatch, ModuleSearchStrategy.NOT_FOUND }));

        var modules = RunSuccessfully("-modules", root);
        Assert.That(modules, Does.Contain($"[ArchitectureMismatch] {contract}").And.Contain($"[NOT_FOUND] {contract}"));
    }

    [Test]
    public void PrintsOnlyDirectImportsAtDepthOne()
    {
        var output = RunSuccessfully("-chain", "-depth", "1", TestEnvironment.TestDataPath("changepk.exe"));

        Assert.That(output, Does.Contain("changepk.exe (ROOT)"));
        Assert.That(output, Does.Contain("KERNEL32.dll ("));
        Assert.That(output, Does.Not.Contain("|  |  "), "Second-level dependency rows");
    }

    [Test]
    public void PrintsTransitiveImportsAtDepthTwo()
    {
        var chain = ReadChain("-d", "2", TestEnvironment.TestDataPath("changepk.exe"));
        Assert.That(chain.MaxRecursion, Is.EqualTo(2));
        Assert.That(chain.Root.Dependencies.SelectMany(d => d.Dependencies), Is.Not.Empty);
    }

    private static void WriteModule(string path, params string[] imports) =>
        WriteModule(path, Machine.Amd64, imports);

    private static void WriteModule(string path, Machine architecture, params string[] imports) =>
        ManagedTestImage.Write(path, architecture, imports: imports);

    [Test]
    public void PrintsChainsBeyondTheDefaultJsonDepth()
    {
        const int depth = 150;
        for (int i = 0; i < depth; i++)
            WriteModule(Path.Combine(TempDirectory, $"Node{i}.dll"), $"Node{i + 1}.dll");
        WriteModule(Path.Combine(TempDirectory, $"Node{depth}.dll"));

        var item = ReadChain(Path.Combine(TempDirectory, "Node0.dll")).Root;
        for (int i = 0; i < depth; i++)
            item = item.Dependencies.Single();
        Assert.That(item.ModuleName, Is.EqualTo($"Node{depth}.dll"));
    }

    [Test]
    public void IncompatibleNetmoduleImportsStayInMetadataOnly()
    {
        var host = Path.Combine(TempDirectory, "Host.dll");
        ManagedTestImage.Write(host, Machine.Amd64, imports: ["Direct.dll"],
            files: [("Compatible.netmodule", true), ("Other.netmodule", true)]);
        ManagedTestImage.Write(Path.Combine(TempDirectory, "Compatible.netmodule"), netmodule: true, imports: ["Compatible.dll"]);
        ManagedTestImage.Write(Path.Combine(TempDirectory, "Other.netmodule"), Machine.Arm64,
            netmodule: true, imports: ["Other.dll"], references: ["OtherAssembly"]);

        var metadata = RunJson("-modulerefs", host)["ModuleReferences"].AsArray();
        Assert.That(metadata.Select(name => (string)name), Is.EqualTo(new[] { "Direct.dll", "Compatible.dll", "Other.dll" }));
        Assert.That((string)RunJson("-assemblyrefs", host)["AssemblyReferences"][0]["Name"], Is.EqualTo("OtherAssembly"));
        var tree = ReadChain("-depth", "1", host);
        Assert.That(tree.Root.Dependencies.Select(d => d.ModuleName),
            Is.EquivalentTo(new[] { "Direct.dll", "Compatible.dll" }));
        Assert.That(RunSuccessfully("-modules", host), Does.Not.Contain("Other.dll"));
    }

    [Test]
    public void FollowsStandaloneNetmoduleAndKeepsItsImports()
    {
        var directory = TempDirectory;
        var part = Path.Combine(directory, "Part.netmodule");
        ManagedTestImage.Write(part, imports: ["user32.dll"], netmodule: true);
        var host = Path.Combine(directory, "Host.dll");
        WriteModule(host, Machine.I386, "Part.netmodule");

        Assert.That(RunSuccessfully("-modulerefs", part), Does.Contain("user32.dll"));
        var tree = ReadChain("-depth", "2", host);
        var imports = tree.Root.Dependencies.Single(d => d.ModuleName == "Part.netmodule").Dependencies;
        Assert.That(imports.Select(d => d.ModuleName), Does.Contain("user32.dll").IgnoreCase);
        var mscoree = imports.Single(d => d.ModuleName == "mscoree.dll");
        Assert.That(mscoree.SearchStrategy, Is.EqualTo(ModuleSearchStrategy.System32Folder));
    }

    [Test]
    public void AnyCpuExecutableAcceptsOnlyArchitectureNeutralI386Netmodules()
    {
        var directory = TempDirectory;
        var path = Path.Combine(directory, "Host.exe");
        ManagedTestImage.Write(Path.Combine(directory, "Part.netmodule"), netmodule: true);
        ManagedTestImage.Write(Path.Combine(directory, "X86.netmodule"),
            flags: CorFlags.ILOnly | CorFlags.Requires32Bit, netmodule: true);
        ManagedTestImage.Write(path, imports: ["Part.netmodule", "X86.netmodule"]);

        var output = RunSuccessfully("-modules", "-depth", "1", path);
        Assert.That(output, Does.Contain("[ApplicationDirectory] Part.netmodule"));
        Assert.That(output, Does.Contain("[NOT_FOUND] X86.netmodule"));
    }

    [Test]
    public void ManagedImportsPreferLiteralNamesAndOnlyAppendDllWhenEligible()
    {
        var directory = TempDirectory;
        var host = Path.Combine(directory, "Host.dll");
        var absolute = Path.Combine(directory, "Absolute.Native");
        var extensionless = Path.Combine(directory, "Absolute");
        WriteModule(host, "Helper.Native", "Exact.Native", "Missing.DLL", "Missing.EXE", absolute, extensionless);
        WriteModule(extensionless + ".dll");
        foreach (var file in new[] { "Helper.Native.dll", "Exact.Native", "Exact.Native.dll",
            "Missing.DLL.dll", "Missing.EXE.dll", "Absolute.Native.dll" })
            WriteModule(Path.Combine(directory, file));

        var tree = ReadChain("-depth", "1", host);
        var paths = tree.Root.Dependencies.ToDictionary(d => d.ModuleName, d => d.Filepath);
        Assert.That(paths["Helper.Native"], Is.EqualTo(Path.Combine(directory, "Helper.Native.dll")));
        Assert.That(paths["Exact.Native"], Is.EqualTo(Path.Combine(directory, "Exact.Native")));
        Assert.That(paths["Missing.DLL"], Is.Null);
        Assert.That(paths["Missing.EXE"], Is.Null);
        Assert.That(paths[absolute], Is.Null);
        Assert.That(paths[extensionless], Is.EqualTo(extensionless + ".dll"));
    }

    [TestCase(Machine.I386, Environment.SpecialFolder.SystemX86)]
    [TestCase(Machine.Amd64, Environment.SpecialFolder.System)]
    public void ResolvesAbsoluteSystem32ImportsUsingTargetSystemDirectory(Machine architecture, Environment.SpecialFolder system)
    {
        var host = Path.Combine(TempDirectory, "Host.dll");
        var requested = Path.Combine(Environment.SystemDirectory, "version.dll");
        var expected = Path.Combine(Environment.GetFolderPath(system), "version.dll");
        var localFolder = Directory.CreateDirectory(Path.Combine(TempDirectory, "System32"));
        var local = Path.Combine(localFolder.FullName, "version.dll");
        WriteModule(local, architecture);
        var flags = architecture == Machine.I386 ? CorFlags.ILOnly | CorFlags.Requires32Bit : CorFlags.ILOnly;
        ManagedTestImage.Write(host, architecture, flags, imports: [requested, local]);

        var imports = ReadChain("-depth", "1", host).Root.Dependencies;
        var systemImport = imports.Single(item => item.ModuleName == requested);
        Assert.That(systemImport.SearchStrategy, Is.EqualTo(ModuleSearchStrategy.Fullpath));
        Assert.That(systemImport.Filepath, Is.EqualTo(expected).IgnoreCase);
        Assert.That(imports.Single(item => item.ModuleName == local).Filepath, Is.EqualTo(local));

        // Native descriptors and managed ModuleRefs must see the same system directory.
        var cache = new BinaryCache();
        var resolver = new ModuleResolver(cache, cache.GetBinary(host));
        Assert.That(resolver.ResolveImport(requested).Filepath, Is.EqualTo(expected).IgnoreCase);
        Assert.That(resolver.ResolveImport(@"\\?\" + requested).Filepath, Is.EqualTo(@"\\?\" + expected).IgnoreCase);
    }

    [Test]
    public void Wow64ExemptsOnlyMatchingSystem32Subdirectories()
    {
        var host = Path.Combine(TempDirectory, "Host.dll");
        ManagedTestImage.Write(host, flags: CorFlags.ILOnly | CorFlags.Requires32Bit);
        File.WriteAllText(host + ".manifest", """
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                <file name="A.dll" loadFrom="%SystemRoot%\System32\Drivers\Etc\A.dll" />
                <file name="B.dll" loadFrom="%SystemRoot%\System32\spool\drivers\B.dll" />
                <file name="C.dll" loadFrom="%SystemRoot%\System32\spooler\C.dll" />
                <file name="D.dll" loadFrom="%SystemRoot%\System32Backup\D.dll" />
            </assembly>
            """);

        var entries = RunSuccessfully("-sxsentries", host);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var x86 = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        Assert.That(entries, Does.Contain($@"A.dll : {Environment.SystemDirectory}\Drivers\Etc\A.dll").IgnoreCase);
        Assert.That(entries, Does.Contain($@"B.dll : {Environment.SystemDirectory}\spool\drivers\B.dll").IgnoreCase);
        Assert.That(entries, Does.Contain($@"C.dll : {x86}\spooler\C.dll").IgnoreCase);
        Assert.That(entries, Does.Contain($@"D.dll : {windows}\System32Backup\D.dll").IgnoreCase);
    }

    [TestCase(Machine.I386, Environment.SpecialFolder.SystemX86)]
    [TestCase(Machine.Amd64, Environment.SpecialFolder.System)]
    public void ResolvesManifestLoadFromUsingTargetSystemDirectory(Machine architecture, Environment.SpecialFolder system)
    {
        var directory = TempDirectory;
        var host = Path.Combine(directory, "Host.dll");
        WriteModule(host, architecture, "version.dll", "user32.dll", "Other.dll", "Alias.dll");
        WriteModule(Path.Combine(directory, "Actual.dll"), architecture);
        File.WriteAllText(host + ".manifest", """
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" xmlns:asmv3="urn:schemas-microsoft-com:asm.v3" manifestVersion="1.0">
                <file name="version.dll" loadFrom="%SystemRoot%\system32\" />
                <file name="user32.dll" loadFrom="%SystemRoot%\system32" />
                <asmv3:file name="Other.dll" loadFrom="%SystemRoot%\System32\kernel32.dll" />
                <file name="Alias.dll" loadFrom="Actual.dll" />
            </assembly>
            """);

        var output = RunSuccessfully("-modules", "-depth", "1", host);
        var folder = Environment.GetFolderPath(system);
        Assert.That(output, Does.Contain($@"[SxS] version.dll : {folder}\version.dll").IgnoreCase);
        Assert.That(output, Does.Contain("[NOT_FOUND] user32.dll").IgnoreCase);
        Assert.That(output, Does.Contain($@"[SxS] Other.dll : {folder}\kernel32.dll").IgnoreCase);
        Assert.That(output, Does.Contain($@"[SxS] Alias.dll : {directory}\Actual.dll").IgnoreCase);
    }

    [Test]
    public void Arm64RejectsX64KnownDllsIncludingApiSetHosts()
    {
        if (RuntimeInformation.OSArchitecture != Architecture.X64)
            Assert.Ignore("This test needs x64 system DLLs.");

        var directory = TempDirectory;
        const string contract = "api-ms-win-core-rtlsupport-l1-1-0.dll";
        var path = Path.Combine(directory, "Arm64.dll");
        WriteModule(path, Machine.Arm64, "kernel32.dll", contract, "Helper.dll");
        WriteModule(Path.Combine(directory, "Helper.dll"), Machine.Arm64);
        // A mismatched KnownDLL still takes precedence over an application-local file.
        WriteModule(Path.Combine(directory, "kernel32.dll"), Machine.Arm64);

        var modules = RunSuccessfully("-modules", "-depth", "1", path);
        Assert.That(modules, Does.Contain("[ArchitectureMismatch] kernel32.dll"));
        Assert.That(modules, Does.Contain($"[ArchitectureMismatch] {contract}"));
        Assert.That(modules, Does.Contain($@"[ApplicationDirectory] Helper.dll : {directory}\Helper.dll"));
        var chain = ReadChain(path);
        foreach (var name in new[] { "kernel32.dll", contract })
        {
            var import = chain.Root.Dependencies.Single(d => d.ModuleName == name);
            Assert.That(import.Filepath, Is.Null);
            Assert.That(import.Dependencies, Is.Empty);
        }
    }

    [Test]
    public void ReportsInvalidLoadFromAndKeepsOtherRedirects()
    {
        var directory = TempDirectory;
        var host = Path.Combine(directory, "Host.dll");
        WriteModule(host, "Before.dll", "A.dll", "After.dll", "Local.dll");
        WriteModule(Path.Combine(directory, "Actual.dll"));
        WriteModule(Path.Combine(directory, "A.dll")); // A bad redirect must still block normal DLL search.
        WriteModule(Path.Combine(directory, "Local.dll"));

        // The directory fits the Windows path limit until the DLL name is appended.
        var longDirectory = @"C:\" + string.Concat(Enumerable.Repeat(@"a\", 16381));
        File.WriteAllText(host + ".manifest", $"""
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                <file name="Before.dll" loadFrom="Actual.dll" />
                <file name="A.dll" loadFrom="bad|dir\A.dll" />
                <file name="B.dll" loadFrom="bad:dir\B.dll" />
                <file name="Long.dll" loadFrom="{longDirectory}" />
                <file name="After.dll" loadFrom="Actual.dll" />
            </assembly>
            """);

        var output = RunSuccessfully("-modules", "-depth", "1", host);
        Assert.That(output, Does.Contain($@"[SxS] Before.dll : {directory}\Actual.dll"));
        Assert.That(output, Does.Contain("[NOT_FOUND] A.dll"));
        Assert.That(output, Does.Contain($@"[SxS] After.dll : {directory}\Actual.dll"));
        Assert.That(output, Does.Contain($@"[ApplicationDirectory] Local.dll : {directory}\Local.dll"));

        var entries = RunSuccessfully("-sxsentries", host);
        Assert.That(entries, Does.Contain("[x] A.dll : file ???"));
        Assert.That(entries, Does.Contain("[x] B.dll : file ???"));
        Assert.That(entries, Does.Contain("[x] Long.dll : file ???"));
    }

    [Test]
    public void ReportsMissingApiSetHostAndContinuesWithOtherImports()
    {
        var directory = TempDirectory;
        const string contract = "api-ms-win-core-rtlsupport-l1-1-0.dll";
        var path = Path.Combine(directory, "Plugin.dll");
        WriteModule(path, contract, "user32.dll");
        // Redirect the contract's host to a missing file independently of the installed Windows components.
        File.WriteAllText(path + ".manifest", """
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                <file name="ntdll.dll" />
            </assembly>
            """);

        var output = RunSuccessfully("-modules", "-depth", "1", path);

        Assert.That(output, Does.Contain($"[NOT_FOUND] {contract}"));
        Assert.That(output, Does.Contain($"user32.dll : {Path.Combine(Environment.SystemDirectory, "user32.dll")}").IgnoreCase);
    }

    [Test]
    public void ExpandsSharedModuleOnShortestPathRegardlessOfImportOrder()
    {
        var directory = TempDirectory;
        var root = Path.Combine(directory, "Root.dll");
        WriteModule(Path.Combine(directory, "Long.dll"), "Middle.dll");
        WriteModule(Path.Combine(directory, "Middle.dll"), "SHARED.DLL");
        WriteModule(Path.Combine(directory, "Short.dll"), "Shared.dll");
        WriteModule(Path.Combine(directory, "Shared.dll"), "MissingLeaf.dll");

        WriteModule(root, "Long.dll", "Short.dll");
        Assert.That(RunSuccessfully("-modules", "-depth", "3", root), Does.Contain("[NOT_FOUND] MissingLeaf.dll"));
        var direct = ReadChain("-depth", "3", root).Root.Dependencies;
        Assert.That(direct[0].Dependencies[0].Dependencies[0].Dependencies, Is.Empty);
        Assert.That(direct[1].Dependencies[0].Dependencies[0].ModuleName, Is.EqualTo("MissingLeaf.dll"));

        WriteModule(root, "Short.dll", "Long.dll");
        Assert.That(RunSuccessfully("-modules", "-depth", "3", root), Does.Contain("[NOT_FOUND] MissingLeaf.dll"));
    }

    [Test]
    public void RelativeSelfImportIsALeaf()
    {
        var path = Path.Combine(TempDirectory, "Example.dll");
        WriteModule(path, @".\" + Path.GetFileName(path));
        var self = ReadChain("-depth", "3", path).Root.Dependencies.Single();
        Assert.That(self.Filepath, Is.EqualTo(path).IgnoreCase);
        Assert.That(self.Dependencies, Is.Empty);
    }

    [Test]
    public void SharedReferencesAndCyclesStayWithinChainDepth()
    {
        var directory = TempDirectory;
        var root = Path.Combine(directory, "Root.dll");
        WriteModule(root, "Middle.dll", "Shared.dll");
        WriteModule(Path.Combine(directory, "Middle.dll"), "SHARED.DLL");
        WriteModule(Path.Combine(directory, "Shared.dll"), "ROOT.DLL", "MissingLeaf.dll");

        var output = RunSuccessfully("-chain", "-depth", "2", root);
        Assert.That(output, Does.Contain("MissingLeaf.dll (NOT_FOUND)"));
        Assert.That(output, Does.Not.Contain("|  |  |  "));

        var direct = ReadChain("-depth", "2", root).Root.Dependencies;
        Assert.That(direct.SelectMany(d => d.Dependencies).SelectMany(d => d.Dependencies), Is.Empty);
        Assert.That(direct[1].Dependencies.Select(d => d.ModuleName),
            Is.EquivalentTo(new[] { "Root.dll", "MissingLeaf.dll" }).IgnoreCase);
        Assert.That(direct[1].Dependencies.Single(d => d.ModuleName == "Root.dll").SearchStrategy,
            Is.EqualTo(ModuleSearchStrategy.ApplicationDirectory));
    }

    [TestCase(false, false, "Example")]
    [TestCase(true, false, "Example")]
    [TestCase(false, true, "Example")]
    [TestCase(false, false, "Host")]
    [TestCase(true, false, "Host")]
    public void UsesAppHostArchitectureUnlessTheAssemblyRequires32Bit(bool x86Host, bool requires32Bit, string host)
    {
        var app = TempDirectory;
        var path = Path.Combine(app, "Example.dll");
        var launcher = x86Host
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "cmd.exe")
            : TestEnvironment.TestDataPath("changepk.exe");
        File.Copy(launcher, Path.Combine(app, host + ".exe"));
        var flags = CorFlags.ILOnly;
        if (requires32Bit)
            flags |= CorFlags.Requires32Bit;
        ManagedTestImage.Write(path, flags: flags, imports: ["user32.dll", "version.dll"]);
        if (host != "Example")
        {
            File.WriteAllText(Path.Combine(app, host + ".deps.json"), """
                {
                  "runtimeTarget": { "name": ".NETCoreApp,Version=v10.0" },
                  "targets": {
                    ".NETCoreApp,Version=v10.0": { "Package/1.0": { "runtime": { "Example.dll": {} } } }
                  }
                }
                """);
        }
        File.WriteAllText(Path.Combine(app, host + ".runtimeconfig.json"), "{}");
        File.WriteAllText(path + ".manifest", """
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                <file name="version.dll" loadFrom="%SystemRoot%\system32\" />
            </assembly>
            """);
        var x86 = x86Host || requires32Bit;
        var system = Environment.GetFolderPath(x86 ? Environment.SpecialFolder.SystemX86 : Environment.SpecialFolder.System);
        var modules = RunSuccessfully("-modules", "-depth", "1", path);
        Assert.That(modules, Does.Contain($@"user32.dll : {system}\user32.dll").IgnoreCase);
        Assert.That(modules, Does.Contain($@"mscoree.dll : {system}\mscoree.dll").IgnoreCase);
        Assert.That(modules, Does.Contain($@"[SxS] version.dll : {system}\version.dll").IgnoreCase);
    }

    [TestCase(CorFlags.ILOnly, Environment.SpecialFolder.System)]
    [TestCase(CorFlags.ILOnly | CorFlags.Requires32Bit, Environment.SpecialFolder.SystemX86)]
    [TestCase(CorFlags.ILOnly | CorFlags.Prefers32Bit, Environment.SpecialFolder.SystemX86)]
    [TestCase(CorFlags.ILOnly | CorFlags.Requires32Bit | CorFlags.Prefers32Bit, Environment.SpecialFolder.SystemX86)]
    public void ResolvesManagedExecutablesWithoutRuntimeConfig(CorFlags flags, Environment.SpecialFolder system)
    {
        var directory = TempDirectory;
        var path = Path.Combine(directory, "Example.exe");
        ManagedTestImage.Write(path, flags: flags, imports: ["user32.dll", "Helper.dll"]);
        var helper = Path.Combine(directory, "Helper.dll");
        WriteModule(helper, system == Environment.SpecialFolder.SystemX86 ? Machine.I386 :
            RuntimeInformation.OSArchitecture == Architecture.Arm64 ? Machine.Arm64 : Machine.Amd64);

        var output = RunSuccessfully("-modules", "-depth", "1", path);
        Assert.That(output, Does.Contain($@"user32.dll : {Environment.GetFolderPath(system)}\user32.dll").IgnoreCase);
        Assert.That(output, Does.Contain($"[ApplicationDirectory] Helper.dll : {helper}").IgnoreCase);
    }

    [Test]
    public void AnyCpuImportsUseHostArchitectureAndDeclaringAssemblyDirectory()
    {
        var directory = TempDirectory;
        var pluginDirectory = Path.Combine(directory, "plugin");
        Directory.CreateDirectory(pluginDirectory);
        var hostPath = Path.Combine(directory, "Host.exe");
        var pluginPath = Path.Combine(pluginDirectory, "Plugin.dll");
        var nativePath = Path.Combine(pluginDirectory, "PluginNative.dll");
        var applicationPath = Path.Combine(directory, "winmm.dll");
        File.Copy(TestEnvironment.TestDataPath("DevicePairingFolder.dll"), nativePath);
        File.Copy(nativePath, Path.Combine(directory, "PluginNative.dll"));
        File.Copy(nativePath, applicationPath);

        ManagedTestImage.Write(pluginPath, imports: ["user32.dll", "PluginNative.dll", "winmm.dll"]);

        // Use an absolute reference so the CLI visits the AnyCPU plugin in its own directory.
        WriteModule(hostPath, pluginPath);

        var output = RunSuccessfully("-modules", "-depth", "2", hostPath);
        var user32 = Path.Combine(Environment.SystemDirectory, "user32.dll");
        Assert.That(output, Does.Contain($"user32.dll : {user32}").IgnoreCase);
        Assert.That(output, Does.Contain($"PluginNative.dll : {nativePath}").IgnoreCase);
        Assert.That(output, Does.Contain($"[ApplicationDirectory] winmm.dll : {applicationPath}").IgnoreCase);
    }

    [TestCase("FrameworkArm64")]
    [TestCase("Framework64")]
    [TestCase("Framework")]
    public void ResolvesPerfCounterBesideSystemDllWhenOpenedDirectly(string framework)
    {
        var runtime = FrameworkRuntimeDirectory(framework);
        var output = RunSuccessfully("-modules", "-depth", "1", Path.Combine(runtime, "System.dll"));
        Assert.That(output, Does.Contain($@"perfcounter.dll : {runtime}\perfcounter.dll").IgnoreCase);
    }

    [TestCase("GAC_64", "Framework64")]
    [TestCase("GAC_32", "Framework")]
    public void ResolvesGacPresentationCoreHelpersFromWpfDirectory(string gac, string framework)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET");
        var assembly = Path.Combine(root, "assembly", gac, "PresentationCore",
            "v4.0_4.0.0.0__31bf3856ad364e35", "PresentationCore.dll");
        var wpf = Path.Combine(FrameworkRuntimeDirectory(framework), "WPF");

        var output = RunSuccessfully("-modules", "-depth", "1", assembly);
        foreach (var helper in new[] { "PresentationNative_v0400.dll", "wpfgfx_v0400.dll" })
            Assert.That(output, Does.Contain($@"[ClrRuntime] {helper} : {wpf}\{helper}").IgnoreCase);
    }

    [TestCase(Machine.Arm64, "FrameworkArm64")]
    [TestCase(Machine.Amd64, "Framework64")]
    [TestCase(Machine.I386, "Framework")]
    public void ResolvesSystemPerfCounterFromTargetRuntime(Machine architecture, string framework)
    {
        var expected = Path.Combine(FrameworkRuntimeDirectory(framework), "PerfCounter.dll");
        var directory = TempDirectory;
        var host = Path.Combine(directory, "Host.dll");
        var local = Path.Combine(directory, "PerfCounter.dll");
        WriteModule(local, architecture);
        var system = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "Microsoft.NET", "assembly", "GAC_MSIL", "System", "v4.0_4.0.0.0__b77a5c561934e089", "System.dll");
        WriteModule(host, architecture, "perfcounter.dll", system);

        var output = RunSuccessfully("-modules", "-depth", "2", host);
        Assert.That(output, Does.Contain($"[ApplicationDirectory] perfcounter.dll : {local}").IgnoreCase);
        Assert.That(output, Does.Contain($"[ClrRuntime] perfcounter.dll : {expected}").IgnoreCase);
    }

    [Test]
    public void MergesCaseVariantsOfResolvedAndMissingModules()
    {
        var path = Path.Combine(TempDirectory, "Example.dll");
        ManagedTestImage.Write(path, imports: ["KERNEL32.dll", "kernel32.DLL", "MissingExample.dll", "missingexample.DLL"]);

        var chain = ReadChain("-depth", "1", path);
        IEnumerable<ChainItem>[] collections = [chain.GetModules.Values, chain.Root.Dependencies];
        foreach (var collection in collections)
        {
            var names = collection.Select(d => d.ModuleName);
            Assert.That(names, Does.Contain("KERNEL32.dll"));
            Assert.That(names, Does.Contain("MissingExample.dll"));
            Assert.That(names, Is.Unique.IgnoreCase);
        }
    }

    [Test]
    public void LegacyCacheSwitchDoesNotChangeModuleListing()
    {
        var executable = TestEnvironment.TestDataPath("changepk.exe");
        var kernel32 = Path.Combine(Environment.SystemDirectory, "kernel32.dll");
        var output = RunSuccessfully("-cache", "-modules", "-depth", "1", executable);

        Assert.That(output, Is.EqualTo(RunSuccessfully("-modules", "-depth", "1", executable)));
        Assert.That(output, Does.Contain($"[ROOT] changepk.exe : {executable}"));
        Assert.That(output, Does.Contain($"KERNEL32.dll : {kernel32}").IgnoreCase);
    }

    [Test]
    public void ListsNativeSystemModuleWithoutOpeningItsWow64Counterpart()
    {
        // On 64-bit Windows this file is in System32 and has no SysWOW64 counterpart.
        var path = Path.Combine(Environment.SystemDirectory, "apisetschema.dll");
        var output = RunSuccessfully("-modules", "-depth", "1", path);

        Assert.That(output, Does.Contain($"[ROOT] apisetschema.dll : {path}").IgnoreCase);
    }

    [Test]
    public void ResolvesModulesAtDepthTwo()
    {
        var output = RunSuccessfully("-modules", "-depth", "2", TestEnvironment.TestDataPath("changepk.exe"));

        var ntdll = Path.Combine(Environment.SystemDirectory, "ntdll.dll");
        Assert.That(output, Does.Contain($"[ApiSetSchema] api-ms-win-core-rtlsupport-l1-1-0.dll : {ntdll}").IgnoreCase);
        Assert.That(output, Does.Contain($"ntdll.dll : {ntdll}").IgnoreCase);
        Assert.That(output, Does.Not.Contain("[NOT_FOUND]"));
        Assert.That(output, Does.Not.Match(@"(?m) :[ \t]*\r?$"), "Module with an empty path");
    }

    [Test]
    public void ReportsUnsupportedJsonModuleListing()
    {
        var (_, output, error) = TestEnvironment.RunCli("-json", "-modules", TestEnvironment.TestDataPath("apisetschema.v6.dll"));

        Assert.That(error, Does.Contain("Json output is not currently supported").IgnoreCase);
        Assert.That(output, Is.Empty);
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

    private static JsonNode RunJson(params string[] arguments) =>
        JsonNode.Parse(RunSuccessfully(["-json", .. arguments]));

    private static string RunSuccessfully(params string[] arguments)
    {
        var (exitCode, output, error) = TestEnvironment.RunCli(arguments);
        Assert.That(exitCode, Is.Zero, error);
        Assert.That(error, Is.Empty);
        return output;
    }
}
