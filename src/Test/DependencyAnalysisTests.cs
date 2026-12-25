using NUnit.Framework;
using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Dependencies.Test;

[TestFixture]
public sealed class DependencyAnalysisTests : ModuleTestFixture
{
    private DependencyGraph CreateCyclicGraph()
    {
        var root = WriteAssembly("Root", "Left", "Right");
        WriteAssembly("Left", "Middle", "Root");
        WriteAssembly("Middle", "Shared");
        WriteAssembly("Right", "Shared");
        WriteAssembly("Shared", "Deep");
        WriteAssembly("Deep", "Left", "Missing");
        return DependencyGraph.Open(root);
    }

    private static Dependency Import(DependencyResult result, string name) =>
        result.Imports.Single(module => module.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    [Test]
    public void ChecksTaskDialogIndirectAgainstTheImportingDllsCommonControlsVersion()
    {
        const string assembly = "amd64_microsoft.windows.common-controls_6595b64144ccf1df_6.0.";
        if (!Directory.EnumerateFiles(SxsSearcher.WinSxsManifestsDir, assembly + "*.manifest").Any())
            Assert.Ignore("The AMD64 Common Controls 6 assembly is unavailable on this system.");

        var host = TempPath("Host.exe");
        ManagedTestImage.Write(host, Machine.Amd64, imports: ["Plugin.dll", "COMCTL32.dll"]);
        // Use the fixture's Common Controls 6 manifest as #2 and repurpose a single-function import.
        var image = File.ReadAllBytes(TestEnvironment.TestDataPath("DevicePairingFolder.dll"));
        using var pe = new PEReader(new MemoryStream(image));
        var bytes = image.AsSpan();
        BinaryPrimitives.WriteInt32LittleEndian(bytes[ManifestTestImage.Offsets(image, pe).Name..], 2);
        "COMCTL32.dll\0"u8.CopyTo(bytes[bytes.IndexOf("api-ms-win-core-profile-l1-1-0.dll"u8)..]);
        "TaskDialogIndirect\0"u8.CopyTo(bytes[bytes.IndexOf("QueryPerformanceCounter"u8)..]);
        File.WriteAllBytes(TempPath("Plugin.dll"), image);

        var app = DependencyGraph.Open(host);
        var direct = app.GetDependencies(app.Root.Image);
        var plugin = app.GetDependencies(Import(direct, "Plugin.dll").Image);
        var controls = plugin.NativeImports["COMCTL32.dll"];
        var requested = plugin.GetNativeImports(controls).Single();
        Assert.That(requested.Import.Name, Is.EqualTo("TaskDialogIndirect"));
        Assert.That(requested.Found, Is.True);
        Assert.That(controls.Resolution.Strategy, Is.EqualTo(ModuleSearchStrategy.SxS));
        Assert.That(controls.Filepath, Does.Contain(assembly).IgnoreCase);
        Assert.That(controls.Flags.HasFlag(ModuleFlag.MissingImports), Is.False);
        Assert.That(Import(direct, "COMCTL32.dll").Filepath,
            Is.EqualTo(Path.Combine(Environment.SystemDirectory, "COMCTL32.dll")).IgnoreCase);
    }

    [Test]
    public void UnreadableClrMetadataReportsIncompleteAnalysisAndPreservesNativeImports()
    {
        var path = TempPath("Broken.dll");
        ManagedTestImage.Write(path, Machine.I386, references: ["Shared"]);
        using (var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite))
        {
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            stream.Position = pe.PEHeaders.MetadataStartOffset;
            stream.WriteByte(0); // Corrupt the CLR metadata signature, leaving the native startup stub intact.
        }

        var library = DependencyGraph.Open(path);
        var result = library.Analyze(library.Root.Image, 1).Single();
        Assert.That(result.Error, Does.Contain("CLR metadata").And.Contain(path));
        Assert.That(Import(result, "mscoree.dll"), Is.SameAs(result.NativeImports["mscoree.dll"]));
    }

    [Test]
    public void SkippingManagedReferencesDoesNotReportAMetadataError()
    {
        var path = WriteAssembly("Root", "Left", "Right");
        var image = PeSnapshot.Read(path, PeReadOptions.Imports);
        Assert.That(image.IsClr, Is.True);
        Assert.That(image.AssemblyReferences, Is.Empty);
        Assert.That(image.HasManagedMetadataError, Is.False);
    }

    [Test]
    public void StandaloneNetmoduleWithoutAnAssemblyNameStillResolvesReferences()
    {
        var shared = WriteModule("Shared.dll");
        var path = TempPath("Part.netmodule");
        ManagedTestImage.Write(path, Machine.Amd64, references: ["Shared"], netmodule: true);
        var part = DependencyGraph.Open(path);
        var result = part.GetDependencies(part.Root.Image);
        Assert.That(result.Image.AssemblyName, Is.Null);
        Assert.That(result.Error, Is.Null);
        Assert.That(Import(result, "Shared.dll").Filepath, Is.EqualTo(shared));
    }

    [TestCase("Dependencies.dll")]
    [TestCase("DependenciesGui.dll")]
    public void ClrPhlibResolvesItsManagedReferencesUsingTheRootApplication(string application)
    {
        var folder = TestContext.CurrentContext.TestDirectory;
        var graph = DependencyGraph.Open(Path.Combine(folder, application));
        var direct = graph.GetDependencies(graph.Root.Image);
        var result = graph.GetDependencies(Import(direct, "ClrPhlib.dll").Image);

        Assert.That(result.Error, Is.Null);
        var assemblies = result.Imports.Where(module => module.Resolution.Strategy == ModuleSearchStrategy.ClrAssembly);
        Assert.That(assemblies.Select(module => module.Image.AssemblyName),
            Is.SupersetOf(result.Image.AssemblyReferences.Select(reference => reference.Name)));

        // The C++/CLI reference to mscorlib must also use the .NET runtime's facade.
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location);
        foreach (var name in new[] { "Microsoft.Win32.Registry.dll", "mscorlib.dll" })
            Assert.That(Import(result, name).Filepath, Is.EqualTo(Path.Combine(runtime, name)).IgnoreCase);
    }

    [Test]
    public void SystemDataProviderForwardersDoNotReportMissingDependencies()
    {
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location);
        var library = DependencyGraph.Open(Path.Combine(runtime, "System.Data.dll"));
        var result = library.GetDependencies(library.Root.Image);

        Assert.That(result.Error, Is.Null);
        foreach (var name in new[] { "System.Data.Odbc", "System.Data.OleDb" })
        {
            Assert.That(result.Image.AssemblyReferences.Single(reference => reference.Name == name).IsForwarderOnly, Is.True);
            var provider = Import(result, name);
            Assert.That(provider.Resolution.Status, Is.EqualTo(ResolutionStatus.UnresolvedTypeForwarder));
            Assert.That(provider.Resolution.Strategy, Is.Null);
        }
        Assert.That(Import(result, "System.Data.Common.dll").Filepath,
            Is.EqualTo(Path.Combine(runtime, "System.Data.Common.dll")).IgnoreCase);
    }

    [Test]
    public void ForwardersPreserveResolvedTargetsAndErrorsForDirectReferences()
    {
        var shared = WriteModule("Shared.dll");
        var path = TempPath("Facade.dll");
        ManagedTestImage.Write(path, Machine.Amd64, references: ["System.Data.Odbc"], addMetadata: metadata =>
        {
            AssemblyReferenceHandle ForwardTo(string name)
            {
                const TypeAttributes forwarder = (TypeAttributes)0x00200000;
                var target = metadata.AddAssemblyReference(metadata.GetOrAddString(name),
                    new Version(1, 0, 0, 0), default, default, 0, default);
                metadata.AddExportedType(forwarder, default, metadata.GetOrAddString(name + "Type"), target, 0);
                return target;
            }

            ForwardTo("Shared");
            metadata.AddTypeReference(ForwardTo("UsedByType"), default, metadata.GetOrAddString("OtherType"));
            metadata.AddManifestResource(ManifestResourceAttributes.Public, metadata.GetOrAddString("Data"),
                ForwardTo("UsedByResource"), 0);
        });

        var library = DependencyGraph.Open(path);
        var result = library.GetDependencies(library.Root.Image);
        Assert.That(result.Error, Is.Null);
        Assert.That(Import(result, "Shared.dll").Filepath, Is.EqualTo(shared));
        foreach (var name in new[] { "System.Data.Odbc", "UsedByType", "UsedByResource" })
            Assert.That(Import(result, name).Resolution.Status, Is.EqualTo(ResolutionStatus.Missing));
    }

    [Test]
    public void SameFilenameAtDifferentAssemblyPathsKeepsBothBranches()
    {
        var host = TempPath("Host.dll");
        var local = TempPath("System.dll");
        var framework = Path.Combine(TestEnvironment.FrameworkDirectory("Framework64"), "System.dll");
        ManagedTestImage.Write(local, Machine.Amd64, major: 1);
        // The weak reference finds the private file. The strong reference binds to the runtime.
        ManagedTestImage.Write(host, Machine.Amd64, major: 4, references: ["mscorlib", "System", "System"],
            strongReferences: [new("System, Version=4.0.0.0, PublicKeyToken=b77a5c561934e089")]);
        var library = DependencyGraph.Open(host);
        var results = library.Analyze(library.Root.Image, 2);
        var paths = results.First().Imports.Where(module => module.Name == "System.dll").Select(module => module.Filepath);
        Assert.That(paths, Is.EquivalentTo(new[] { local, framework }).IgnoreCase);
        Assert.That(results.Select(result => result.Image.Filepath), Is.SupersetOf(new[] { local, framework }).IgnoreCase);
    }

    [Test]
    public void MissingAssemblyDoesNotHideANativeModuleWithTheSameName()
    {
        var host = TempPath("Host.dll");
        var native = TempPath("helper.dll");
        ManagedTestImage.Write(host, Machine.Amd64, references: ["Helper"], imports: ["helper"]);
        File.Copy(TestEnvironment.TestDataPath("DevicePairingFolder.dll"), native);

        var library = DependencyGraph.Open(host);
        var result = library.GetDependencies(library.Root.Image);
        Assert.That(result.Error, Is.Null);
        Assert.That(result.Imports.Single(module => module.IsAssemblyReference).Resolution.Status, Is.EqualTo(ResolutionStatus.Missing));
        Assert.That(result.Imports.Single(module => !module.IsAssemblyReference).Filepath, Is.EqualTo(native).IgnoreCase);
    }

    [TestCase("Shared", "Shared.dll")]
    [TestCase("MissingHelper", "missinghelper")]
    public void AssemblyAndNativeBindingsStayDistinctWhenTheirPathsMatch(string reference, string import)
    {
        var expected = reference == "Shared" ? WriteModule("Shared.dll") : null;
        var host = TempPath("Host.dll");
        ManagedTestImage.Write(host, Machine.Amd64, references: [reference, reference], imports: [import, import.ToUpperInvariant()]);
        var library = DependencyGraph.Open(host);
        var result = library.GetDependencies(library.Root.Image);

        Assert.That(result.Error, Is.Null);
        var assembly = result.Imports.Single(module => module.IsAssemblyReference);
        var native = result.Imports.Single(module => !module.IsAssemblyReference);
        Assert.That(assembly.Filepath, Is.EqualTo(expected));
        Assert.That(native.Filepath, Is.EqualTo(expected));
        Assert.That(assembly.Key, Is.Not.EqualTo(native.Key));
    }

    [Test]
    public void PinvokeAndPeImportOfTheSameDllShareOneNativeEntry()
    {
        var host = TempPath("Host.dll");
        // The I386 startup stub also imports mscoree.dll through the PE import table.
        ManagedTestImage.Write(host, Machine.I386, imports: ["MSCOREE.DLL"]);
        var library = DependencyGraph.Open(host);
        var result = library.GetDependencies(library.Root.Image);
        Assert.That(result.Error, Is.Null);
        Assert.That(Import(result, "mscoree.dll"), Is.SameAs(result.NativeImports["mscoree.dll"]));
    }

    [Test]
    public void NetmodulesListedInBothMetadataTablesRespectTheHostArchitecture()
    {
        WriteModule("Shared.dll");
        var host = TempPath("Host.dll");
        ManagedTestImage.Write(host, Machine.Amd64, imports: ["Part.netmodule", "X86.netmodule"],
            files: [("Part.netmodule", true), ("X86.netmodule", true)]);
        ManagedTestImage.Write(TempPath("Part.netmodule"), netmodule: true,
            references: ["Shared"], imports: ["Compatible.dll"]);
        ManagedTestImage.Write(TempPath("X86.netmodule"),
            flags: CorFlags.ILOnly | CorFlags.Requires32Bit, netmodule: true,
            references: ["mscorlib", "OnlyX86"], imports: ["OnlyX86.dll"]);
        var library = DependencyGraph.Open(host);
        var result = library.GetDependencies(library.Root.Image);
        Assert.That(Import(result, "Part.netmodule").Image, Is.Not.Null);
        Assert.That(Import(result, "X86.netmodule").Resolution.Status, Is.EqualTo(ResolutionStatus.ArchitectureMismatch));
        Assert.That(Import(result, "X86.netmodule").Image, Is.Null);
        Assert.That(result.Image.MscorlibVersion, Is.Null);
        Assert.That(result.Imports.Select(module => module.Name),
            Is.EquivalentTo(new[] { "Part.netmodule", "X86.netmodule", "Shared.dll", "Compatible.dll" }));
    }

    [Test]
    public void AssemblyFilesAppearUnderTheirOwnerIncludingMissingParts()
    {
        var host = TempPath("Host.dll");
        var part = TempPath("Part.netmodule");
        ManagedTestImage.Write(host, Machine.Amd64, files:
            [("Missing.netmodule", true), ("Part.netmodule", true), ("Data.bin", false)]);
        ManagedTestImage.Write(part, Machine.Amd64, netmodule: true);
        var library = DependencyGraph.Open(host);
        var result = library.GetDependencies(library.Root.Image);
        Assert.That(result.Imports.Select(module => module.Name),
            Is.EquivalentTo(new[] { "Part.netmodule", "Missing.netmodule" }));
        Assert.That(Import(result, "Part.netmodule").Filepath, Is.EqualTo(part));
        Assert.That(Import(result, "Missing.netmodule").Resolution.Status, Is.EqualTo(ResolutionStatus.Missing));

        var app = DependencyGraph.Open(WriteAssembly("Consumer", "Host"));
        var direct = app.GetDependencies(app.Root.Image);
        Assert.That(direct.Imports.Single().Name, Is.EqualTo("Host.dll"));
        var nested = app.GetDependencies(direct.Imports.Single().Image);
        Assert.That(Import(nested, "Missing.netmodule").Resolution.Status, Is.EqualTo(ResolutionStatus.Missing));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void NativeHostUsesImportingAssemblyFrameworkOnlyWithoutRuntimeConfig(bool hasConfig)
    {
        var host = TempPath("Host.exe");
        File.Copy(TestEnvironment.TestDataPath("changepk.exe"), host);
        File.WriteAllText(host + ".manifest", """
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                <file name="KERNEL32.dll" loadFrom="plugins\Bridge.dll" />
            </assembly>
            """);
        if (hasConfig)
            File.WriteAllText(Path.ChangeExtension(host, ".runtimeconfig.json"), "{}");

        var plugins = Directory.CreateDirectory(TempPath("plugins"));
        ManagedTestImage.Write(TempPath("Shared.dll"), Machine.Amd64, major: 4);
        ManagedTestImage.Write(Path.Combine(plugins.FullName, "Bridge.dll"), Machine.Amd64, flags: 0,
            major: 4, references: ["mscorlib", "System", "Shared"]);
        var native = DependencyGraph.Open(host);
        var bridge = native.GetDependencies(native.Root.Image).NativeImports["KERNEL32.dll"].Image;
        var result = native.GetDependencies(bridge);
        Assert.That(result.Error, Is.Null);
        Assert.That(Import(result, "Shared.dll").Filepath, Is.EqualTo(TempPath("Shared.dll")));
        foreach (var name in new[] { "mscorlib", "System" })
        {
            if (hasConfig)
                Assert.That(Import(result, name).Image, Is.Null);
            else
                Assert.That(Import(result, name + ".dll").Filepath,
                    Is.EqualTo(Path.Combine(TestEnvironment.FrameworkDirectory("Framework64"), name + ".dll")).IgnoreCase);
        }
    }

    [Test]
    public void WindowsBaseShowsPresentationHostOnlyWhenAvailable()
    {
        const string host = "PresentationHost_cor3.dll";
        var path = typeof(System.Windows.DependencyObject).Assembly.Location;
        var wpf = DependencyGraph.Open(path, [TempDirectory], TempDirectory);
        var result = wpf.GetDependencies(wpf.Root.Image);
        Assert.That(result.Error, Is.Null);
        Assert.That(result.Imports.Select(module => module.Name), Does.Not.Contain(host).IgnoreCase);
        Assert.That(Import(result, "PresentationNative_cor3.dll").Image, Is.Not.Null);

        var supplied = TempPath(host);
        File.Copy(Path.Combine(Path.GetDirectoryName(path), "PresentationNative_cor3.dll"), supplied);
        wpf = DependencyGraph.Open(path, [TempDirectory], TempDirectory);
        Assert.That(Import(wpf.GetDependencies(wpf.Root.Image), host).Filepath, Is.EqualTo(supplied).IgnoreCase);
    }

    [TestCase("Plugin.dll")]
    [TestCase("WindowsBase.dll")]
    public void OtherAssembliesStillReportMissingPresentationHost(string file)
    {
        const string host = "PresentationHost_cor3.dll";
        var path = TempPath(file);
        ManagedTestImage.Write(path, Machine.Amd64, imports: [host]);
        var library = DependencyGraph.Open(path);
        var result = library.GetDependencies(library.Root.Image);
        Assert.That(Import(result, host).Resolution.Status, Is.EqualTo(ResolutionStatus.Missing));
    }

    [Test]
    public void DepthCountsLevelsFromTheStartingModuleAndUsesTheShortestPath()
    {
        var analysis = CreateCyclicGraph();
        var root = analysis.Root.Image;
        var direct = analysis.Analyze(root, 1).Single();
        Assert.That(direct.Imports.Select(module => module.Name), Is.EquivalentTo(new[] { "Left.dll", "Right.dll" }));

        var limited = analysis.Analyze(root, 3);
        Assert.That(limited.Select(result => result.Image.AssemblyName),
            Is.EqualTo(new[] { "Root", "Left", "Right", "Middle", "Shared" }));
        Assert.That(limited.Last().Imports.Select(module => module.Name), Does.Contain("Deep.dll"));

        var left = Import(direct, "Left.dll").Image;
        var branch = analysis.Analyze(left, 2, [root]);
        Assert.That(branch.Select(result => result.Image.AssemblyName), Is.EqualTo(new[] { "Left", "Middle" }));
    }

    [Test]
    public void UnlimitedTraversalVisitsSharedAndCyclicImportsOnceAndKeepsMissingModules()
    {
        var analysis = CreateCyclicGraph();
        var root = analysis.Root.Image;
        var results = analysis.Analyze(root, DependencyGraph.UnlimitedDepth);
        Assert.That(results.Select(result => result.Image.AssemblyName),
            Is.EquivalentTo(new[] { "Root", "Left", "Right", "Middle", "Shared", "Deep" }));
        var deep = results.Single(result => result.Image.AssemblyName == "Deep");
        Assert.That(Import(deep, "Missing").Resolution.Status, Is.EqualTo(ResolutionStatus.Missing));
    }

    [Test]
    public void NamedExportsCanBeImportedByOrdinal()
    {
        var path = TestEnvironment.TestDataPath("DevicePairingFolder.dll");
        var exports = PeSnapshot.Read(path, PeReadOptions.Exports).Exports;
        Assert.That(exports.Any(e => DependencyResult.MatchesImport(e, "", 1, true)), Is.True);
        Assert.That(exports.Any(e => DependencyResult.MatchesImport(e, "", 3, true)), Is.False);
        Assert.That(exports.Any(e => DependencyResult.MatchesImport(e, "DllCanUnloadNow", 0, false)), Is.True);
        Assert.That(exports.Any(e => DependencyResult.MatchesImport(e, "dllcanunloadnow", 0, false)), Is.False);
    }

    [Test]
    public void NativeSymbolMatchesAreCachedWithTheImporter()
    {
        var path = TestEnvironment.TestDataPath("DevicePairingFolder.dll");
        var native = DependencyGraph.Open(path);
        var result = native.Analyze(native.Root.Image, 1).Single();
        Assert.That(result.Error, Is.Null);
        Assert.That(native.GetDependencies(native.Root.Image), Is.SameAs(result));
        Assert.That(result.Imports, Is.Not.Empty);

        var rows = result.GetNativeImports().ToArray();
        Assert.That(rows.Select(row => row.Import), Is.EqualTo(result.Image.Imports.SelectMany(dll => dll.ImportList)));
        foreach (var (import, module, found) in rows)
        {
            Assert.That(module, Is.SameAs(result.NativeImports[import.ModuleName]));
            var expected = module.Image?.Exports.Any(export =>
                DependencyResult.MatchesImport(export, import.Name, import.Ordinal, import.ImportByOrdinal)) == true;
            Assert.That(found, Is.EqualTo(expected), $"{module.Name}: {import.Name}");
        }
    }

    [Test]
    public void NativeImportFilteringKeepsNonconsecutiveDescriptorsOnTheSameEdge()
    {
        var path = TempPath("Host.exe");
        ImportTestImage.WriteWithRepeatedImport(path);
        var graph = DependencyGraph.Open(path);
        var result = graph.GetDependencies(graph.Root.Image);
        var descriptors = result.Image.Imports;
        var module = result.NativeImports["ADVAPI32.dll"];

        Assert.That(result.GetNativeImports().Select(row => row.Import),
            Is.EqualTo(descriptors.SelectMany(dll => dll.ImportList)));
        var rows = result.GetNativeImports(module).ToArray();
        Assert.That(rows.Select(row => row.Import), Is.EqualTo(descriptors[0].ImportList.Concat(descriptors[2].ImportList)));
        Assert.That(rows.Single(row => row.Import.Name == "EventRegister").Found, Is.True);
        Assert.That(rows.Single(row => row.Import.Name == "_initterm").Found, Is.False);
        Assert.That(module.Flags.HasFlag(ModuleFlag.MissingImports), Is.True);

        var other = new Dependency(module.Name, module.Resolution, isAssemblyReference: true);
        Assert.That(result.GetNativeImports(other), Is.Empty);
    }
}
