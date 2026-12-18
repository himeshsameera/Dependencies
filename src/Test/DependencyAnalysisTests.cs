using NUnit.Framework;
using System.IO;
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

    [Test]
    public void ClrPhlibResolvesItsManagedReferencesWhenSharedByTheGuiAndCli()
    {
        var folder = TestContext.CurrentContext.TestDirectory;
        var library = DependencyAnalysis.Open(Path.Combine(folder, "ClrPhlib.dll"), [], folder);
        var result = library.GetDependencies(library.Root.Image);

        Assert.That(result.Error, Is.Null);
        var assemblies = result.Imports.Values.Where(module => module.Location == ModuleSearchStrategy.ClrAssembly);
        Assert.That(assemblies.Select(module => module.Image.AssemblyName),
            Is.SupersetOf(result.Image.AssemblyReferences.Select(reference => reference.Name)));

        // The C++/CLI reference to mscorlib must also use the .NET runtime's facade.
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location);
        foreach (var name in new[] { "Microsoft.Win32.Registry.dll", "mscorlib.dll" })
            Assert.That(result.Imports[name].Filepath, Is.EqualTo(Path.Combine(runtime, name)).IgnoreCase);
    }

    [Test]
    public void WindowsBaseShowsPresentationHostOnlyWhenAvailable()
    {
        const string host = "PresentationHost_cor3.dll";
        var path = typeof(System.Windows.DependencyObject).Assembly.Location;
        var wpf = DependencyAnalysis.Open(path, [directory], directory);
        var result = wpf.GetDependencies(wpf.Root.Image);
        Assert.That(result.Error, Is.Null);
        Assert.That(result.Imports.ContainsKey(host), Is.False);
        Assert.That(result.Imports["PresentationNative_cor3.dll"].Image, Is.Not.Null);

        var supplied = Path.Combine(directory, host);
        File.Copy(Path.Combine(Path.GetDirectoryName(path), "PresentationNative_cor3.dll"), supplied);
        wpf = DependencyAnalysis.Open(path, [directory], directory);
        Assert.That(wpf.GetDependencies(wpf.Root.Image).Imports[host].Filepath, Is.EqualTo(supplied).IgnoreCase);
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
        Assert.That(result.Imports[host].Flags.HasFlag(ModuleFlag.NotFound), Is.True);
    }

    [Test]
    public void DepthCountsLevelsFromTheStartingModuleAndUsesTheShortestPath()
    {
        var root = analysis.Root.Image;
        var direct = analysis.Analyze(root, 1, [], default).Single();
        Assert.That(direct.Imports.Keys, Is.EquivalentTo(new[] { "Left.dll", "Right.dll" }));

        var limited = analysis.Analyze(root, 3, [], default).ToList();
        Assert.That(limited.Select(result => result.Image.AssemblyName),
            Is.EqualTo(new[] { "Root", "Left", "Right", "Middle", "Shared" }));
        Assert.That(limited.Last().Imports.ContainsKey("Deep.dll"), Is.True);

        var left = direct.Imports["Left.dll"].Image;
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
        Assert.That(deep.Imports["Missing"].Flags.HasFlag(ModuleFlag.NotFound), Is.True);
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
            if (!result.Imports.TryGetValue(descriptor.Name, out var module))
                continue;

            var matches = BinaryCache.LookupImports(descriptor, module.Exports);
            Assert.That(descriptor.ImportList.Select(result.IsFound),
                Is.EqualTo(matches.Select(item => item.Found)), descriptor.Name);
        }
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
