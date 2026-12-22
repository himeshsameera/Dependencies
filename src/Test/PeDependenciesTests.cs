using NUnit.Framework;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class PeDependenciesTests : ModuleTestFixture
{
    [Test]
    public void ResolvesModulesAtDepthTwo()
    {
        var modules = Analyze(TestEnvironment.TestDataPath("changepk.exe"), depth: 2).Modules;
        var ntdll = Path.Combine(Environment.SystemDirectory, "ntdll.dll");
        var contract = modules.Single(item => item.ModuleName == "api-ms-win-core-rtlsupport-l1-1-0.dll");
        Assert.That(contract.Resolution.Strategy, Is.EqualTo(ModuleSearchStrategy.ApiSetSchema));
        Assert.That(contract.Filepath, Is.EqualTo(ntdll).IgnoreCase);
        var native = modules.Single(item => item.ModuleName.Equals("ntdll.dll", StringComparison.OrdinalIgnoreCase));
        Assert.That(native.Filepath, Is.EqualTo(ntdll).IgnoreCase);
        Assert.That(modules.Select(item => item.Resolution.Status), Does.Not.Contain(ResolutionStatus.Missing));
        Assert.That(modules.Where(item => string.IsNullOrWhiteSpace(item.Filepath)), Is.Empty);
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

        var image = PeSnapshot.Read(host, PeReadOptions.ManagedReferences);
        Assert.That(image.ModuleReferences, Is.EqualTo(new[] { "Direct.dll", "Compatible.dll", "Other.dll" }));
        Assert.That(image.AssemblyReferences.Single().Name, Is.EqualTo("OtherAssembly"));

        var graph = Analyze(host);
        Assert.That(graph.Root.Dependencies.Select(d => d.ModuleName),
            Is.EquivalentTo(new[] { "Direct.dll", "Compatible.dll" }));
        Assert.That(graph.Modules.Select(d => d.ModuleName), Does.Not.Contain("Other.dll"));
    }

    [Test]
    public void FollowsStandaloneNetmoduleAndKeepsItsImports()
    {
        var part = Path.Combine(TempDirectory, "Part.netmodule");
        ManagedTestImage.Write(part, imports: ["user32.dll"], netmodule: true);
        var host = WriteModule("Host.dll", Machine.I386, "Part.netmodule");

        var image = PeSnapshot.Read(part, PeReadOptions.ManagedReferences);
        Assert.That(image.ModuleReferences, Does.Contain("user32.dll"));
        var module = Import(Analyze(host, depth: 2).Root, "Part.netmodule");
        Assert.That(module.Dependencies.Select(d => d.ModuleName), Does.Contain("user32.dll").IgnoreCase);
        Assert.That(Import(module, "mscoree.dll").Resolution.Strategy, Is.EqualTo(ModuleSearchStrategy.System32Folder));
    }

    [Test]
    public void AnyCpuImportsUseHostArchitectureAndDeclaringAssemblyDirectory()
    {
        var pluginDirectory = Directory.CreateDirectory(Path.Combine(TempDirectory, "plugin")).FullName;
        var plugin = Path.Combine(pluginDirectory, "Plugin.dll");
        var native = Path.Combine(pluginDirectory, "PluginNative.dll");
        var application = Path.Combine(TempDirectory, "winmm.dll");
        File.Copy(TestEnvironment.TestDataPath("DevicePairingFolder.dll"), native);
        File.Copy(native, Path.Combine(TempDirectory, "PluginNative.dll"));
        File.Copy(native, application);

        ManagedTestImage.Write(plugin, imports: ["user32.dll", "PluginNative.dll", "winmm.dll"]);
        var host = WriteModule("Host.exe", plugin);

        var child = Import(Analyze(host, depth: 2).Root, plugin);
        var user32 = Path.Combine(Environment.SystemDirectory, "user32.dll");
        Assert.That(Import(child, "user32.dll").Filepath, Is.EqualTo(user32).IgnoreCase);
        Assert.That(Import(child, "PluginNative.dll").Filepath, Is.EqualTo(native));
        var winmm = Import(child, "winmm.dll");
        Assert.That(winmm.Resolution.Strategy, Is.EqualTo(ModuleSearchStrategy.ApplicationDirectory));
        Assert.That(winmm.Filepath, Is.EqualTo(application));
    }

    [Test]
    public void TracksDelayImportsPerImporter()
    {
        var host = WriteModule("Host.dll", "Missing.dll", "Plugin.dll");
        ImportTestImage.WriteWithDelayImport(Path.Combine(TempDirectory, "Plugin.dll"));

        var root = Analyze(host, depth: 2).Root;
        var plugin = Import(root, "Plugin.dll");
        Assert.That(Import(root, "Missing.dll").DelayImport, Is.False);
        Assert.That(Import(plugin, "ADVAPI32.dll").DelayImport, Is.False);
        var delayed = Import(plugin, "Missing.dll");
        Assert.That(delayed.DelayImport, Is.True);
        Assert.That(delayed.Resolution.Status, Is.EqualTo(ResolutionStatus.Missing));
        Assert.That(delayed.Filepath, Is.Null);
    }

    [Test]
    public void KeepsDistinctFailuresForTheSameApiSetAcrossImporters()
    {
        const string contract = "api-ms-win-core-io-l1-1-0.dll";
        var root = WriteModule("kernel32.dll", contract, "Child.dll");
        WriteModule("Child.dll", contract);
        WriteModule("Wrong.dll", Machine.Arm64);
        // The API set selects kernelbase for kernel32 and kernel32 for the child.
        File.WriteAllText(root + ".manifest", """
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                <file name="kernelbase.dll" loadFrom="Wrong.dll" />
                <file name="kernel32.dll" loadFrom="Missing.dll" />
            </assembly>
            """);

        var graph = Analyze(root);
        var child = Import(graph.Root, "Child.dll");
        Assert.That(Import(graph.Root, contract).Resolution.Status, Is.EqualTo(ResolutionStatus.ArchitectureMismatch));
        Assert.That(Import(child, contract).Resolution.Status, Is.EqualTo(ResolutionStatus.Missing));
        var failures = graph.Modules.Where(item => item.ModuleName == contract);
        Assert.That(failures.Select(item => item.Resolution.Status),
            Is.EquivalentTo(new[] { ResolutionStatus.ArchitectureMismatch, ResolutionStatus.Missing }));
    }

    [Test]
    public void FollowsManagedAssembliesAndTheirNativeImportsWithoutExpandingCycles()
    {
        var root = Path.Combine(TempDirectory, "Root.dll");
        var library = Path.Combine(TempDirectory, "Library.dll");
        ManagedTestImage.Write(root, Machine.Amd64, references: ["Library", "Library"]);
        ManagedTestImage.Write(library, Machine.Amd64, references: ["Leaf", "Root", "Missing"]);
        var leaf = WriteModule("Leaf.dll", "Native.dll");
        WriteModule("Native.dll");

        var direct = Analyze(root).Root.Dependencies.Single();
        Assert.That(direct.Filepath, Is.EqualTo(library));
        var cycle = Import(direct, "Root.dll");
        Assert.That(cycle.Filepath, Is.EqualTo(root));
        Assert.That(cycle.Resolution.Strategy, Is.EqualTo(ModuleSearchStrategy.ClrAssembly));
        Assert.That(cycle.Dependencies, Is.Empty);
        var missing = Import(direct, "Missing");
        Assert.That(missing.Resolution.Status, Is.EqualTo(ResolutionStatus.Missing));
        Assert.That(missing.Filepath, Is.Null);
        var native = Import(direct, "Leaf.dll").Dependencies.Single();
        Assert.That(native.Resolution.Strategy, Is.EqualTo(ModuleSearchStrategy.ApplicationDirectory));
        Assert.That(native.ModuleName, Is.EqualTo("Native.dll"));

        var modules = Analyze(root, depth: 2).Modules;
        Assert.That(modules.Single(item => item.Filepath == leaf).Resolution.Strategy, Is.EqualTo(ModuleSearchStrategy.ClrAssembly));
        Assert.That(modules.Single(item => item.ModuleName == "Missing").Resolution.Status, Is.EqualTo(ResolutionStatus.Missing));
        Assert.That(modules.Select(item => item.ModuleName), Does.Not.Contain("Native.dll"));
    }

    [Test]
    public void KeepsForwarderOnlyAndRequiredMissingAssemblyReferencesDistinct()
    {
        var facade = Path.Combine(TempDirectory, "Facade.dll");
        ManagedTestImage.Write(facade, Machine.Amd64, references: ["Provider", "Consumer"], addMetadata: metadata =>
        {
            const TypeAttributes forwarder = (TypeAttributes)0x00200000;
            metadata.AddExportedType(forwarder, default, metadata.GetOrAddString("ForwardedType"),
                MetadataTokens.AssemblyReferenceHandle(1), 0);
        });
        ManagedTestImage.Write(Path.Combine(TempDirectory, "Consumer.dll"), Machine.Amd64, references: ["Provider"]);

        var providers = Analyze(facade).Modules.Where(item => item.ModuleName == "Provider");
        Assert.That(providers.Select(item => item.Resolution.Status),
            Is.EquivalentTo(new[] { ResolutionStatus.UnresolvedTypeForwarder, ResolutionStatus.Missing }));
    }

    [TestCase("Long.dll", "Short.dll")]
    [TestCase("Short.dll", "Long.dll")]
    public void ExpandsSharedModuleOnShortestPathRegardlessOfImportOrder(string first, string second)
    {
        var root = WriteModule("Root.dll", first, second);
        WriteModule("Long.dll", "Middle.dll");
        WriteModule("Middle.dll", "SHARED.DLL");
        WriteModule("Short.dll", "Shared.dll");
        WriteModule("Shared.dll", "MissingLeaf.dll");

        var graph = Analyze(root, depth: 3);
        var middle = Import(graph.Root, "Long.dll").Dependencies.Single();
        var shortBranch = Import(graph.Root, "Short.dll");
        Assert.That(Import(middle, "Shared.dll").Dependencies, Is.Empty);
        Assert.That(Import(shortBranch, "Shared.dll").Dependencies.Single().ModuleName, Is.EqualTo("MissingLeaf.dll"));
        var leaf = graph.Modules.Single(item => item.ModuleName == "MissingLeaf.dll");
        Assert.That(leaf.Resolution.Status, Is.EqualTo(ResolutionStatus.Missing));
    }

    [Test]
    public void RelativeSelfImportIsALeaf()
    {
        var path = WriteModule("Example.dll", @".\Example.dll");

        var self = Analyze(path, depth: 3).Root.Dependencies.Single();
        Assert.That(self.Filepath, Is.EqualTo(path).IgnoreCase);
        Assert.That(self.Dependencies, Is.Empty);
    }

    [Test]
    public void SharedReferencesAndCyclesStayWithinChainDepth()
    {
        var root = WriteModule("Root.dll", "Middle.dll", "Shared.dll");
        WriteModule("Middle.dll", "SHARED.DLL");
        WriteModule("Shared.dll", "ROOT.DLL", "MissingLeaf.dll");

        var graph = Analyze(root, depth: 2);
        var secondLevel = graph.Root.Dependencies.SelectMany(item => item.Dependencies);
        Assert.That(secondLevel.SelectMany(item => item.Dependencies), Is.Empty);
        var shared = Import(graph.Root, "Shared.dll");
        Assert.That(shared.Dependencies.Select(item => item.ModuleName),
            Is.EquivalentTo(new[] { "Root.dll", "MissingLeaf.dll" }).IgnoreCase);
        Assert.That(Import(shared, "Root.dll").Resolution.Strategy, Is.EqualTo(ModuleSearchStrategy.ApplicationDirectory));
        Assert.That(Import(shared, "MissingLeaf.dll").Resolution.Status, Is.EqualTo(ResolutionStatus.Missing));

        Assert.That(graph.Modules.Select(item => item.ModuleName),
            Is.EquivalentTo(new[] { "Root.dll", "Middle.dll", "Shared.dll", "MissingLeaf.dll" }));
        Assert.That(graph.Modules.Single(item => item.Filepath == root).Resolution.Strategy, Is.EqualTo(ModuleSearchStrategy.ROOT));
    }

    [Test]
    public void IdenticalManagedAndNativeFailuresAreListedOnceInTheConsoleTree()
    {
        var path = Path.Combine(TempDirectory, "Example.dll");
        ManagedTestImage.Write(path, Machine.Amd64, references: ["MissingHelper"], imports: ["missinghelper"]);
        var result = Analyze(path, depth: 1);
        Assert.That(result.Root.Dependencies.Single().ModuleName, Is.EqualTo("MissingHelper"));
        Assert.That(result.Modules.Count(), Is.EqualTo(2));
    }

    [Test]
    public void MergesCaseVariantsOfResolvedAndMissingModules()
    {
        var path = WriteModule("Example.dll", Machine.I386, "KERNEL32.dll", "kernel32.DLL", "MissingExample.dll", "missingexample.DLL");

        var graph = Analyze(path, depth: 1);
        foreach (var items in new[] { graph.Modules, graph.Root.Dependencies })
        {
            var names = items.Select(item => item.ModuleName);
            Assert.That(names, Does.Contain("KERNEL32.dll"));
            Assert.That(names, Does.Contain("MissingExample.dll"));
            Assert.That(names, Is.Unique.IgnoreCase);
        }
    }
}
