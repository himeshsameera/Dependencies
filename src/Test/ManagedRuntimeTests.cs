using NUnit.Framework;
using System.IO;
using System.Reflection.PortableExecutable;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class ManagedRuntimeTests : ModuleTestFixture
{
    private readonly BinaryCache cache = new(PeReadOptions.ManagedReferences);

    private static string FrameworkRuntimeDirectory(string framework)
    {
        var runtime = TestEnvironment.FrameworkDirectory(framework);
        if (framework == "FrameworkArm64" && !Directory.Exists(runtime))
            Assert.Ignore("The ARM64 .NET Framework runtime is not installed.");
        return runtime;
    }

    private static void AssertRuntimeImport(PeDependencyItem parent, string name, string expected)
    {
        var import = Import(parent, name);
        Assert.That(import.Resolution.Strategy, Is.EqualTo(ModuleSearchStrategy.ClrRuntime));
        Assert.That(import.Filepath, Is.EqualTo(expected).IgnoreCase);
    }

    [Test]
    public void ListsMscorlibQCallOnlyInMetadata()
    {
        var runtime = FrameworkRuntimeDirectory("Framework64");
        var path = Path.Combine(runtime, "mscorlib.dll");
        Assert.That(cache.GetBinary(path).ModuleReferences, Does.Contain("QCall"));

        var root = Analyze(path, 1).Root;
        Assert.That(root.Dependencies.Select(d => d.ModuleName), Does.Not.Contain("QCall"));
        Assert.That(Import(root, "clr.dll").Filepath, Is.EqualTo(Path.Combine(runtime, "clr.dll")).IgnoreCase);
    }

    [Test]
    public void WindowsBaseKeepsPresentationHostInMetadataWithoutReportingAMissingDependency()
    {
        var path = typeof(System.Windows.DependencyObject).Assembly.Location;
        const string host = "PresentationHost_cor3.dll";
        Assert.That(cache.GetBinary(path).ModuleReferences, Does.Contain(host));

        var imports = Analyze(path, 1).Root.Dependencies;
        var missing = imports.Where(d => d.Resolution.Status == ResolutionStatus.Missing);
        Assert.That(missing.Select(d => d.ModuleName), Does.Not.Contain(host).IgnoreCase);
        Assert.That(imports.Select(d => d.ModuleName), Does.Contain("PresentationNative_cor3.dll").IgnoreCase);
    }

    [TestCase(Machine.I386, "Framework")]
    [TestCase(Machine.Amd64, "Framework64")]
    public void UsesClr2ForLegacyFrameworkAssembliesAndNativeHelpers(Machine machine, string framework)
    {
        var path = Path.Combine(TempDirectory, "Legacy.dll");
        ManagedTestImage.Write(path, machine, major: 2, references: ["mscorlib", "System"],
            imports: ["mscorwks.dll", "fusion.dll"]);
        var runtime = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "Microsoft.NET", framework, "v2.0.50727");
        var image = cache.GetBinary(path);
        var search = new ManagedAssemblySearch(cache, image);
        foreach (var name in new[] { "mscorlib", "System" })
        {
            var expected = Path.Combine(runtime, name + ".dll");
            var assembly = search.Resolve(image.AssemblyReferences.Single(r => r.Name == name));
            Assert.That(assembly?.Filepath, Is.EqualTo(File.Exists(expected) ? expected : null).IgnoreCase);
            if (assembly != null)
                Assert.That(assembly.AssemblyVersion, Is.EqualTo(new Version(2, 0, 0, 0)));
        }

        var root = Analyze(path, 1).Root;
        foreach (var name in new[] { "mscorwks.dll", "fusion.dll" })
        {
            var expected = Path.Combine(runtime, name);
            if (File.Exists(expected))
                AssertRuntimeImport(root, name, expected);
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

        AssertRuntimeImport(Analyze(assembly, 1).Root, helper, expected);
    }

    [Test]
    public void ResolvesBothVersionsOfTheSameStrongNamedFrameworkAssembly()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var path = Path.Combine(windows, "Microsoft.NET", "Framework", "v3.5", "Microsoft.Data.Entity.Build.Tasks.dll");
        if (!File.Exists(path))
            Assert.Ignore(".NET Framework 3.5 is not installed.");

        var image = cache.GetBinary(path);
        var search = new ManagedAssemblySearch(cache, image);
        var references = image.AssemblyReferences.Where(r => r.Name == "Microsoft.Build.Framework");
        Assert.That(references.Select(r => search.Resolve(r)?.AssemblyVersion),
            Is.EquivalentTo(new[] { new Version(2, 0, 0, 0), new Version(3, 5, 0, 0) }));
    }

    [Test]
    public void RuntimeConfigTakesPrecedenceOverClr2References()
    {
        var path = Path.Combine(TempDirectory, "Configured.dll");
        ManagedTestImage.Write(path, Machine.Amd64, major: 2, references: ["mscorlib"], imports: ["mscorwks.dll"]);
        File.WriteAllText(Path.ChangeExtension(path, ".runtimeconfig.json"), """
            { "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": "999.0.0" } } }
            """);

        var root = Analyze(path, 1).Root;
        Assert.That(Import(root, "mscorlib").Resolution.Status, Is.EqualTo(ResolutionStatus.Missing));
        Assert.That(Import(root, "mscorwks.dll").Resolution.Strategy, Is.Not.EqualTo(ModuleSearchStrategy.ClrRuntime));
    }

    [TestCase(Machine.Arm64, "FrameworkArm64")]
    [TestCase(Machine.Amd64, "Framework64")]
    [TestCase(Machine.I386, "Framework")]
    public void ResolvesMscorlibImportsFromTargetRuntime(Machine architecture, string framework)
    {
        var expected = Path.Combine(FrameworkRuntimeDirectory(framework), "clr.dll");
        // Resolve imports for the target even when given the opposite-bitness mscorlib.
        var source = Path.Combine(FrameworkRuntimeDirectory("Framework64"), "mscorlib.dll");
        var host = WriteModule("Example.dll", architecture, source);

        var mscorlib = Import(Analyze(host, 2).Root, source);
        Assert.That(Import(mscorlib, "clr.dll").Filepath, Is.EqualTo(expected).IgnoreCase);
        Assert.That(mscorlib.Dependencies.Select(d => d.ModuleName), Does.Not.Contain("QCall"));
    }

    [Test]
    public void CoreClrInternalCallsStayInMetadataOnly()
    {
        var path = WriteModule("System.Private.CoreLib.dll", "QCall", "System.Globalization.Native", "kernel32.dll");

        var image = cache.GetBinary(path);
        Assert.That(image.ModuleReferences, Is.EqualTo(new[] { "QCall", "System.Globalization.Native", "kernel32.dll" }));
        Assert.That(image.ExternalModules, Is.EqualTo(new[] { "kernel32.dll" }));
    }

    [TestCase("QCall")]
    [TestCase("System.Globalization.Native")]
    public void ResolvesRuntimeNamesAsFilesOutsideCoreLibraries(string name)
    {
        var host = WriteModule("Plugin.dll", name);
        var library = WriteModule(name + ".dll");

        var import = Import(Analyze(host, 1).Root, name);
        Assert.That(import.Resolution.Strategy, Is.EqualTo(ModuleSearchStrategy.ApplicationDirectory));
        Assert.That(import.Filepath, Is.EqualTo(library).IgnoreCase);
    }

    [TestCase("FrameworkArm64")]
    [TestCase("Framework64")]
    [TestCase("Framework")]
    public void ResolvesPerfCounterBesideSystemDllWhenOpenedDirectly(string framework)
    {
        var runtime = FrameworkRuntimeDirectory(framework);
        var root = Analyze(Path.Combine(runtime, "System.dll"), 1).Root;
        Assert.That(Import(root, "perfcounter.dll").Filepath, Is.EqualTo(Path.Combine(runtime, "perfcounter.dll")).IgnoreCase);
    }

    [TestCase("GAC_64", "Framework64")]
    [TestCase("GAC_32", "Framework")]
    public void ResolvesGacPresentationCoreHelpersFromWpfDirectory(string gac, string framework)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET");
        var assembly = Path.Combine(root, "assembly", gac, "PresentationCore",
            "v4.0_4.0.0.0__31bf3856ad364e35", "PresentationCore.dll");
        var wpf = Path.Combine(FrameworkRuntimeDirectory(framework), "WPF");

        var presentationCore = Analyze(assembly, 1).Root;
        foreach (var helper in new[] { "PresentationNative_v0400.dll", "wpfgfx_v0400.dll" })
            AssertRuntimeImport(presentationCore, helper, Path.Combine(wpf, helper));
    }

    [TestCase(Machine.Arm64, "FrameworkArm64")]
    [TestCase(Machine.Amd64, "Framework64")]
    [TestCase(Machine.I386, "Framework")]
    public void ResolvesSystemPerfCounterFromTargetRuntime(Machine architecture, string framework)
    {
        var expected = Path.Combine(FrameworkRuntimeDirectory(framework), "PerfCounter.dll");
        var local = WriteModule("PerfCounter.dll", architecture);
        var system = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "Microsoft.NET", "assembly", "GAC_MSIL", "System", "v4.0_4.0.0.0__b77a5c561934e089", "System.dll");
        var host = WriteModule("Host.dll", architecture, "perfcounter.dll", system);

        var root = Analyze(host, 2).Root;
        var import = Import(root, "perfcounter.dll");
        Assert.That(import.Resolution.Strategy, Is.EqualTo(ModuleSearchStrategy.ApplicationDirectory));
        Assert.That(import.Filepath, Is.EqualTo(local).IgnoreCase);
        AssertRuntimeImport(Import(root, system), "perfcounter.dll", expected);
    }
}
