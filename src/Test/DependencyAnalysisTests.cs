using NUnit.Framework;
using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Dependencies.Test;

[TestFixture]
public sealed class DependencyAnalysisTests
{
    private string directory;
    private DependencyAnalysis analysis;

    [SetUp]
    public void SetUp()
    {
        directory = Directory.CreateTempSubdirectory("Dependencies.").FullName;
        // AMD64 images avoid the implicit mscoree.dll import of an I386 startup stub.
        void Write(string name, params string[] references) =>
            ManagedTestImage.Write(Path.Combine(directory, name + ".dll"), Machine.Amd64, references: references);

        Write("Root", "Left", "Right");
        Write("Left", "Middle", "Root");
        Write("Middle", "Shared");
        Write("Right", "Shared");
        Write("Shared", "Deep");
        Write("Deep", "Left", "Missing");
        analysis = DependencyAnalysis.Open(Path.Combine(directory, "Root.dll"), [], directory);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(directory, recursive: true);

    private static ModuleData Import(DependencyResult result, string name) =>
        result.Imports.Single(module => module.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    [Test]
    public void ChecksTaskDialogIndirectAgainstTheImportingDllsCommonControlsVersion()
    {
        const string assembly = "amd64_microsoft.windows.common-controls_6595b64144ccf1df_6.0.";
        if (!Directory.EnumerateFiles(SxsSearcher.WinSxsManifestDir, assembly + "*.manifest").Any())
            Assert.Ignore("The AMD64 Common Controls 6 assembly is unavailable on this system.");

        var host = Path.Combine(directory, "Host.exe");
        ManagedTestImage.Write(host, Machine.Amd64, imports: ["Plugin.dll", "COMCTL32.dll"]);
        // Use the fixture's Common Controls 6 manifest as #2 and repurpose a single-function import.
        var image = File.ReadAllBytes(TestEnvironment.TestDataPath("DevicePairingFolder.dll"));
        using var pe = new PEReader(new MemoryStream(image));
        var bytes = image.AsSpan();
        BinaryPrimitives.WriteInt32LittleEndian(bytes[ManifestTestImage.Offsets(image, pe).Name..], 2);
        "COMCTL32.dll\0"u8.CopyTo(bytes[bytes.IndexOf("api-ms-win-core-profile-l1-1-0.dll"u8)..]);
        "TaskDialogIndirect\0"u8.CopyTo(bytes[bytes.IndexOf("QueryPerformanceCounter"u8)..]);
        File.WriteAllBytes(Path.Combine(directory, "Plugin.dll"), image);

        var app = DependencyAnalysis.Open(host, [], directory);
        var direct = app.GetDependencies(app.Root.Image);
        var plugin = app.GetDependencies(Import(direct, "Plugin.dll").Image);
        var controls = plugin.NativeImports["COMCTL32.dll"];
        var requested = plugin.Image.Imports.Single(dll => dll.Name == "COMCTL32.dll").ImportList.Single();
        Assert.That(requested.Name, Is.EqualTo("TaskDialogIndirect"));
        Assert.That(plugin.IsFound(requested), Is.True);
        Assert.That(controls.Location, Is.EqualTo(ModuleSearchStrategy.SxS));
        Assert.That(controls.Filepath, Does.Contain(assembly).IgnoreCase);
        Assert.That(controls.Flags.HasFlag(ModuleFlag.MissingImports), Is.False);
        Assert.That(Import(direct, "COMCTL32.dll").Filepath,
            Is.EqualTo(Path.Combine(Environment.SystemDirectory, "COMCTL32.dll")).IgnoreCase);
    }

    [Test]
    public void UnreadableClrMetadataReportsIncompleteAnalysisAndPreservesNativeImports()
    {
        var path = Path.Combine(directory, "Broken.dll");
        ManagedTestImage.Write(path, Machine.I386, references: ["Shared"]);
        using (var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite))
        {
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            stream.Position = pe.PEHeaders.MetadataStartOffset;
            stream.WriteByte(0); // Corrupt the CLR metadata signature, leaving the native startup stub intact.
        }

        var library = DependencyAnalysis.Open(path, [], directory);
        var result = library.Analyze(library.Root.Image, 1, [], default).Single();
        Assert.That(result.Error, Does.Contain("CLR metadata").And.Contain(path));
        Assert.That(Import(result, "mscoree.dll"), Is.SameAs(result.NativeImports["mscoree.dll"]));
    }

    [Test]
    public void SkippingManagedReferencesDoesNotReportAMetadataError()
    {
        var image = PeSnapshot.Read(analysis.Root.Filepath, PeReadOptions.Imports);
        Assert.That(image.IsClr, Is.True);
        Assert.That(image.AssemblyReferences, Is.Empty);
        Assert.That(image.HasManagedMetadataError, Is.False);
    }

    [Test]
    public void StandaloneNetmoduleWithoutAnAssemblyNameStillResolvesReferences()
    {
        var path = Path.Combine(directory, "Part.netmodule");
        ManagedTestImage.Write(path, Machine.Amd64, references: ["Shared"], netmodule: true);
        var part = DependencyAnalysis.Open(path, [], directory);
        var result = part.GetDependencies(part.Root.Image);
        Assert.That(result.Image.AssemblyName, Is.Null);
        Assert.That(result.Error, Is.Null);
        Assert.That(Import(result, "Shared.dll").Filepath, Is.EqualTo(Path.Combine(directory, "Shared.dll")));
    }

    [Test]
    public void ClrPhlibResolvesItsManagedReferencesWhenSharedByTheGuiAndCli()
    {
        var folder = TestContext.CurrentContext.TestDirectory;
        var library = DependencyAnalysis.Open(Path.Combine(folder, "ClrPhlib.dll"), [], folder);
        var result = library.GetDependencies(library.Root.Image);

        Assert.That(result.Error, Is.Null);
        var assemblies = result.Imports.Where(module => module.Location == ModuleSearchStrategy.ClrAssembly);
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
        var library = DependencyAnalysis.Open(Path.Combine(runtime, "System.Data.dll"), [], runtime);
        var result = library.GetDependencies(library.Root.Image);

        Assert.That(result.Error, Is.Null);
        foreach (var name in new[] { "System.Data.Odbc", "System.Data.OleDb" })
        {
            Assert.That(result.Image.AssemblyReferences.Single(reference => reference.Name == name).IsForwarderOnly, Is.True);
            var provider = Import(result, name);
            Assert.That(provider.Location, Is.EqualTo(ModuleSearchStrategy.UnresolvedTypeForwarder));
            Assert.That(provider.Flags.HasFlag(ModuleFlag.NotFound), Is.False);
        }
        Assert.That(Import(result, "System.Data.Common.dll").Filepath,
            Is.EqualTo(Path.Combine(runtime, "System.Data.Common.dll")).IgnoreCase);
    }

    [Test]
    public void ForwardersPreserveResolvedTargetsAndErrorsForDirectReferences()
    {
        var path = Path.Combine(directory, "Facade.dll");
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

        var library = DependencyAnalysis.Open(path, [], directory);
        var result = library.GetDependencies(library.Root.Image);
        Assert.That(result.Error, Is.Null);
        Assert.That(Import(result, "Shared.dll").Filepath, Is.EqualTo(Path.Combine(directory, "Shared.dll")));
        foreach (var name in new[] { "System.Data.Odbc", "UsedByType", "UsedByResource" })
            Assert.That(Import(result, name).Location, Is.EqualTo(ModuleSearchStrategy.NOT_FOUND));
    }

    [Test]
    public void SameFilenameAtDifferentAssemblyPathsKeepsBothBranches()
    {
        var host = Path.Combine(directory, "Host.dll");
        var local = Path.Combine(directory, "System.dll");
        var framework = Path.Combine(TestEnvironment.FrameworkDirectory("Framework64"), "System.dll");
        ManagedTestImage.Write(local, Machine.Amd64, major: 1);
        // The weak reference finds the private file. The strong reference binds to the runtime.
        ManagedTestImage.Write(host, Machine.Amd64, major: 4, references: ["mscorlib", "System", "System"],
            strongReferences: [new("System, Version=4.0.0.0, PublicKeyToken=b77a5c561934e089")]);
        var library = DependencyAnalysis.Open(host, [], directory);
        var results = library.Analyze(library.Root.Image, 2, [], default).ToList();
        var paths = results.First().Imports.Where(module => module.Name == "System.dll").Select(module => module.Filepath);
        Assert.That(paths, Is.EquivalentTo(new[] { local, framework }).IgnoreCase);
        Assert.That(results.Select(result => result.Image.Filepath), Is.SupersetOf(new[] { local, framework }).IgnoreCase);
    }

    [Test]
    public void MissingAssemblyDoesNotHideANativeModuleWithTheSameName()
    {
        var host = Path.Combine(directory, "Host.dll");
        var native = Path.Combine(directory, "helper.dll");
        ManagedTestImage.Write(host, Machine.Amd64, references: ["Helper"], imports: ["helper"]);
        File.Copy(TestEnvironment.TestDataPath("DevicePairingFolder.dll"), native);

        var library = DependencyAnalysis.Open(host, [], directory);
        var result = library.GetDependencies(library.Root.Image);
        Assert.That(result.Error, Is.Null);
        Assert.That(result.Imports.Single(module => module.IsAssemblyReference).Location, Is.EqualTo(ModuleSearchStrategy.NOT_FOUND));
        Assert.That(result.Imports.Single(module => !module.IsAssemblyReference).Filepath, Is.EqualTo(native).IgnoreCase);
    }

    [TestCase("Shared", "Shared.dll")]
    [TestCase("MissingHelper", "missinghelper")]
    public void AssemblyAndNativeBindingsStayDistinctWhenTheirPathsMatch(string reference, string import)
    {
        var host = Path.Combine(directory, "Host.dll");
        ManagedTestImage.Write(host, Machine.Amd64, references: [reference, reference], imports: [import, import.ToUpperInvariant()]);
        var library = DependencyAnalysis.Open(host, [], directory);
        var result = library.GetDependencies(library.Root.Image);

        Assert.That(result.Error, Is.Null);
        var assembly = result.Imports.Single(module => module.IsAssemblyReference);
        var native = result.Imports.Single(module => !module.IsAssemblyReference);
        Assert.That(assembly.Filepath, Is.EqualTo(native.Filepath));
        Assert.That(assembly.ListKey, Is.Not.EqualTo(native.ListKey));
    }

    [Test]
    public void PinvokeAndPeImportOfTheSameDllShareOneNativeEntry()
    {
        var host = Path.Combine(directory, "Host.dll");
        // The I386 startup stub also imports mscoree.dll through the PE import table.
        ManagedTestImage.Write(host, Machine.I386, imports: ["MSCOREE.DLL"]);
        var library = DependencyAnalysis.Open(host, [], directory);
        var result = library.GetDependencies(library.Root.Image);
        Assert.That(result.Error, Is.Null);
        Assert.That(Import(result, "mscoree.dll"), Is.SameAs(result.NativeImports["mscoree.dll"]));
    }

    [Test]
    public void NetmodulesListedInBothMetadataTablesRespectTheHostArchitecture()
    {
        var host = Path.Combine(directory, "Host.dll");
        ManagedTestImage.Write(host, Machine.Amd64, imports: ["Part.netmodule", "X86.netmodule"],
            files: [("Part.netmodule", true), ("X86.netmodule", true)]);
        ManagedTestImage.Write(Path.Combine(directory, "Part.netmodule"), netmodule: true,
            references: ["Shared"], imports: ["Compatible.dll"]);
        ManagedTestImage.Write(Path.Combine(directory, "X86.netmodule"),
            flags: CorFlags.ILOnly | CorFlags.Requires32Bit, netmodule: true,
            references: ["mscorlib", "OnlyX86"], imports: ["OnlyX86.dll"]);
        var library = DependencyAnalysis.Open(host, [], directory);
        var result = library.GetDependencies(library.Root.Image);
        Assert.That(Import(result, "Part.netmodule").Image, Is.Not.Null);
        Assert.That(Import(result, "X86.netmodule").Location, Is.EqualTo(ModuleSearchStrategy.ArchitectureMismatch));
        Assert.That(Import(result, "X86.netmodule").Image, Is.Null);
        Assert.That(result.Image.MscorlibVersion, Is.Null);
        Assert.That(result.Imports.Select(module => module.Name),
            Is.EquivalentTo(new[] { "Part.netmodule", "X86.netmodule", "Shared.dll", "Compatible.dll" }));
    }

    [Test]
    public void AssemblyFilesAppearUnderTheirOwnerIncludingMissingParts()
    {
        var host = Path.Combine(directory, "Host.dll");
        var part = Path.Combine(directory, "Part.netmodule");
        ManagedTestImage.Write(host, Machine.Amd64, files:
            [("Missing.netmodule", true), ("Part.netmodule", true), ("Data.bin", false)]);
        ManagedTestImage.Write(part, Machine.Amd64, netmodule: true);
        var library = DependencyAnalysis.Open(host, [], directory);
        var result = library.GetDependencies(library.Root.Image);
        Assert.That(result.Imports.Select(module => module.Name),
            Is.EquivalentTo(new[] { "Part.netmodule", "Missing.netmodule" }));
        Assert.That(Import(result, "Part.netmodule").Filepath, Is.EqualTo(part));
        Assert.That(Import(result, "Missing.netmodule").Flags.HasFlag(ModuleFlag.NotFound), Is.True);

        var consumer = Path.Combine(directory, "Consumer.dll");
        ManagedTestImage.Write(consumer, Machine.Amd64, references: ["Host"]);
        var app = DependencyAnalysis.Open(consumer, [], directory);
        var direct = app.GetDependencies(app.Root.Image);
        Assert.That(direct.Imports.Single().Name, Is.EqualTo("Host.dll"));
        var nested = app.GetDependencies(direct.Imports.Single().Image);
        Assert.That(Import(nested, "Missing.netmodule").Flags.HasFlag(ModuleFlag.NotFound), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void NativeHostUsesImportingAssemblyFrameworkOnlyWithoutRuntimeConfig(bool hasConfig)
    {
        var host = Path.Combine(directory, "Host.exe");
        File.Copy(TestEnvironment.TestDataPath("changepk.exe"), host);
        File.WriteAllText(host + ".manifest", """
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                <file name="KERNEL32.dll" loadFrom="plugins\Bridge.dll" />
            </assembly>
            """);
        if (hasConfig)
            File.WriteAllText(Path.ChangeExtension(host, ".runtimeconfig.json"), "{}");

        var plugins = Directory.CreateDirectory(Path.Combine(directory, "plugins"));
        ManagedTestImage.Write(Path.Combine(directory, "Shared.dll"), Machine.Amd64, major: 4);
        ManagedTestImage.Write(Path.Combine(plugins.FullName, "Bridge.dll"), Machine.Amd64, flags: 0,
            major: 4, references: ["mscorlib", "System", "Shared"]);
        var native = DependencyAnalysis.Open(host, [], directory);
        var bridge = native.GetDependencies(native.Root.Image).NativeImports["KERNEL32.dll"].Image;
        var result = native.GetDependencies(bridge);
        Assert.That(result.Error, Is.Null);
        Assert.That(Import(result, "Shared.dll").Filepath, Is.EqualTo(Path.Combine(directory, "Shared.dll")));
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
        var wpf = DependencyAnalysis.Open(path, [directory], directory);
        var result = wpf.GetDependencies(wpf.Root.Image);
        Assert.That(result.Error, Is.Null);
        Assert.That(result.Imports.Select(module => module.Name), Does.Not.Contain(host).IgnoreCase);
        Assert.That(Import(result, "PresentationNative_cor3.dll").Image, Is.Not.Null);

        var supplied = Path.Combine(directory, host);
        File.Copy(Path.Combine(Path.GetDirectoryName(path), "PresentationNative_cor3.dll"), supplied);
        wpf = DependencyAnalysis.Open(path, [directory], directory);
        Assert.That(Import(wpf.GetDependencies(wpf.Root.Image), host).Filepath, Is.EqualTo(supplied).IgnoreCase);
    }

    [TestCase("Plugin.dll")]
    [TestCase("WindowsBase.dll")]
    public void OtherAssembliesStillReportMissingPresentationHost(string file)
    {
        const string host = "PresentationHost_cor3.dll";
        var path = Path.Combine(directory, file);
        ManagedTestImage.Write(path, Machine.Amd64, imports: [host]);
        var library = DependencyAnalysis.Open(path, [], directory);
        var result = library.GetDependencies(library.Root.Image);
        Assert.That(Import(result, host).Flags.HasFlag(ModuleFlag.NotFound), Is.True);
    }

    [Test]
    public void DepthCountsLevelsFromTheStartingModuleAndUsesTheShortestPath()
    {
        var root = analysis.Root.Image;
        var direct = analysis.Analyze(root, 1, [], default).Single();
        Assert.That(direct.Imports.Select(module => module.Name), Is.EquivalentTo(new[] { "Left.dll", "Right.dll" }));

        var limited = analysis.Analyze(root, 3, [], default).ToList();
        Assert.That(limited.Select(result => result.Image.AssemblyName),
            Is.EqualTo(new[] { "Root", "Left", "Right", "Middle", "Shared" }));
        Assert.That(limited.Last().Imports.Select(module => module.Name), Does.Contain("Deep.dll"));

        var left = Import(direct, "Left.dll").Image;
        var branch = analysis.Analyze(left, 2, [root], default).ToList();
        Assert.That(branch.Select(result => result.Image.AssemblyName), Is.EqualTo(new[] { "Left", "Middle" }));
    }

    [Test]
    public void UnlimitedTraversalVisitsSharedAndCyclicImportsOnceAndKeepsMissingModules()
    {
        var root = analysis.Root.Image;
        var results = analysis.Analyze(root, DependencyTraversal.UnlimitedDepth, [], default).ToList();
        Assert.That(results.Select(result => result.Image.AssemblyName),
            Is.EquivalentTo(new[] { "Root", "Left", "Right", "Middle", "Shared", "Deep" }));
        var deep = results.Single(result => result.Image.AssemblyName == "Deep");
        Assert.That(Import(deep, "Missing").Flags.HasFlag(ModuleFlag.NotFound), Is.True);
    }

    [Test]
    public void NativeSymbolMatchesAreCachedWithTheImporter()
    {
        var path = TestEnvironment.TestDataPath("DevicePairingFolder.dll");
        var native = DependencyAnalysis.Open(path, [], Path.GetDirectoryName(path));
        var result = native.Analyze(native.Root.Image, 1, [], default).Single();
        Assert.That(result.Error, Is.Null);
        Assert.That(native.GetDependencies(native.Root.Image), Is.SameAs(result));
        Assert.That(result.Imports, Is.Not.Empty);

        foreach (var descriptor in result.Image.Imports)
        {
            var module = result.NativeImports[descriptor.Name];
            var matches = BinaryCache.LookupImports(descriptor, module.Exports);
            Assert.That(descriptor.ImportList.Select(result.IsFound),
                Is.EqualTo(matches.Select(item => item.Found)), descriptor.Name);
        }
    }

    [Test]
    public async Task ManualExpansionCanRunWhileARecursiveScanDisplaysItsFirstResult()
    {
        var root = analysis.Root.Image;
        var visits = new List<string>();
        DependencyResult Record(DependencyResult result)
        {
            visits.Add(result.Image.AssemblyName);
            return result;
        }

        var scan = analysis.Analyze(root, 2, [], default).Select(Record);
        await DependencyWindow.RunAnalysisAsync(scan, async result =>
        {
            if (result.Image != root)
                return;

            // Expand Right before the breadth-first scan reaches Left.
            var right = Import(result, "Right.dll").Image;
            var expansion = analysis.Analyze(right, 1, [root], default).Select(Record);
            await DependencyWindow.RunAnalysisAsync(expansion, _ => Task.CompletedTask, default);
        }, default).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(visits, Is.EqualTo(new[] { "Root", "Right", "Left", "Right" }));
    }

    [Test]
    public void CancellationStopsBeforeTheNextModule()
    {
        using var cancellation = new CancellationTokenSource();
        using var traversal = analysis.Analyze(analysis.Root.Image, DependencyTraversal.UnlimitedDepth, [], cancellation.Token).GetEnumerator();
        Assert.That(traversal.MoveNext(), Is.True);
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => traversal.MoveNext());
    }
}
