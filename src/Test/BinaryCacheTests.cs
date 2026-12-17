using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Mono.Cecil;
using NUnit.Framework;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class BinaryCacheTests
{
    private readonly BinaryCache cache = new();
    private string directory;

    [SetUp]
    public void SetUp()
    {
        directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "Dependencies.Tests", Guid.NewGuid().ToString("N"))).FullName;
    }

    [TearDown]
    public void TearDown()
    {
        Directory.Delete(directory, recursive: true);
    }

    private string CopyFile(string fileName)
    {
        string path = Path.Combine(directory, fileName);
        File.Copy(TestEnvironment.TestDataPath(fileName), path);
        return path;
    }

    [TestCase("apisetschema.v2.dll")]
    [TestCase("apisetschema.v4.dll")]
    [TestCase("apisetschema.v6.dll")]
    [TestCase("changepk.exe")]
    [TestCase("SystemSettings.exe")]
    [TestCase("DevicePairingFolder.dll")]
    public void LoadsAndReusesBinaryWithoutLockingOriginal(string fileName)
    {
        string path = CopyFile(fileName);
        var binary = cache.GetBinary(path);
        Assert.That(binary.Filepath, Is.EqualTo(path));
        Assert.That(cache.GetBinary(path), Is.SameAs(binary));

        using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        exclusive.SetLength(0);
        Assert.That(cache.GetBinary(path), Is.SameAs(binary));
    }

    [Test]
    public void SnapshotSurvivesReplacementAndDeletionUntilRefresh()
    {
        string path = CopyFile("DevicePairingFolder.dll");
        var first = cache.GetBinary(path);

        File.Copy(TestEnvironment.TestDataPath("changepk.exe"), path, overwrite: true);
        var refreshed = new BinaryCache().GetBinary(path);
        Assert.That(refreshed.Manifest, Does.Contain("requireAdministrator"));
        Assert.That(refreshed.Properties.FileSize, Is.Not.EqualTo(first.Properties.FileSize));

        File.Delete(path);
        Assert.That(cache.GetBinary(path), Is.SameAs(first));
        Assert.That(first.Imports.SelectMany(dll => dll.ImportList), Is.Not.Empty);
        Assert.That(first.Exports.Select(export => export.Name), Does.Contain("DllCanUnloadNow"));
        Assert.That(first.Manifest, Does.Contain("DevicePairingFolder"));
        Assert.That(new BinaryCache().GetBinary(path), Is.Null);
    }

    [Test]
    public void ManagedReferencesSurviveDeletingTheAssembly()
    {
        string path = Path.Combine(directory, "Plugin.dll");
        using (var module = ModuleDefinition.CreateModule("Plugin.dll", ModuleKind.Dll))
        {
            module.ModuleReferences.Add(new ModuleReference("user32.dll"));
            module.AssemblyReferences.Add(new AssemblyNameReference("Library", new Version(1, 0)));
            module.Write(path);
        }

        var image = cache.GetBinary(path);
        File.Delete(path);
        Assert.That(image.IsClr, Is.True);
        Assert.That(image.ExternalModules.Select(reference => reference.Name), Does.Contain("user32.dll"));
        Assert.That(image.AssemblyReferences.Select(reference => reference.Name), Does.Contain("Library"));
    }

    [Test]
    public void ConcurrentReadersShareOneSnapshotPerPath()
    {
        string path = CopyFile("DevicePairingFolder.dll");
        var snapshots = new PeSnapshot[32];
        Parallel.For(0, snapshots.Length, i => snapshots[i] = cache.GetBinary(path));
        Assert.That(snapshots[0], Is.Not.Null);
        Assert.That(snapshots, Has.All.SameAs(snapshots[0]));
    }

    [Test]
    public void IdenticalFilesKeepIndependentSourcePaths()
    {
        string original = TestEnvironment.TestDataPath("DevicePairingFolder.dll");
        string copy = CopyFile("DevicePairingFolder.dll");
        var first = cache.GetBinary(original);
        var second = cache.GetBinary(copy);

        Assert.That(second, Is.Not.SameAs(first));
        Assert.That(first.Filepath, Is.EqualTo(original));
        Assert.That(second.Filepath, Is.EqualTo(copy));
        Assert.That(cache.GetBinary(Path.Combine(directory, ".", "DEVICEPAIRINGFOLDER.DLL")), Is.SameAs(second));
    }

    [Test]
    public void MissingLockedAndInvalidBinariesReturnNull()
    {
        string path = Path.Combine(directory, "missing.dll");
        Assert.That(cache.GetBinary(path), Is.Null);
        File.WriteAllText(path, "Invalid PE");
        Assert.That(cache.GetBinary(path), Is.Null);
        File.Delete(path);

        string locked = CopyFile("DevicePairingFolder.dll");
        using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.That(cache.GetBinary(locked), Is.Null);

        Assert.That(cache.GetBinary(locked), Is.Not.Null);
    }

    [Test]
    public void SharingMetadataPreservesEachResolutionPath()
    {
        string file = CopyFile("DevicePairingFolder.dll");
        var root = cache.GetBinary(file);
        var resolver = new ModuleResolver(cache, root);
        var result = resolver.ResolveImport("DEVICEPAIRINGFOLDER.DLL");
        Assert.That(result.Module, Is.SameAs(root));
        Assert.That(result.Strategy, Is.EqualTo(ModuleSearchStrategy.ApplicationDirectory));
        Assert.That(Path.GetFileName(result.Filepath), Is.EqualTo("DEVICEPAIRINGFOLDER.DLL"));
        Assert.That(root.Filepath, Is.EqualTo(file));
    }

    [Test]
    public void NamedExportsCanBeImportedByOrdinal()
    {
        var exports = cache.GetBinary(TestEnvironment.TestDataPath("DevicePairingFolder.dll")).Exports;
        Assert.That(exports.Any(e => BinaryCache.MatchesImport(e, "", 1, true)), Is.True);
        Assert.That(exports.Any(e => BinaryCache.MatchesImport(e, "", 3, true)), Is.False);
        Assert.That(exports.Any(e => BinaryCache.MatchesImport(e, "DllCanUnloadNow", 0, false)), Is.True);
        Assert.That(exports.Any(e => BinaryCache.MatchesImport(e, "dllcanunloadnow", 0, false)), Is.False);
    }

    [Test]
    public void ResolvesBareNameWithoutAnExplicitRoot()
    {
        var result = cache.ResolveModule("kernel32.dll");
        Assert.That(result.Strategy, Is.EqualTo(ModuleSearchStrategy.WellKnownDlls));
        Assert.That(result.Module.Filepath, Is.EqualTo(Path.Combine(Environment.SystemDirectory, "kernel32.dll")).IgnoreCase);
        Assert.That(result.Module.Processor, Is.Not.EqualTo("x86"));
    }

    [Test]
    public void ResolvesNativeX86ImportsAfterRootIsUnmapped()
    {
        string system = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        var root = cache.GetBinary(Path.Combine(system, "cmd.exe"));
        Assert.That(root.Processor, Is.EqualTo("x86"));
        Assert.That(root.Imports, Is.Not.Empty);
        var resolver = new ModuleResolver(cache, root);
        var resolved = resolver.ResolveImport("kernel32.dll", isRequired: true);
        Assert.That(resolved.Module.Filepath, Is.EqualTo(Path.Combine(system, "kernel32.dll")).IgnoreCase);
        Assert.That(resolved.Module.Processor, Is.EqualTo("x86"));
        Assert.That(resolved.Module.Exports, Is.Not.Empty);
    }

    [TestCase("Newtonsoft.Json.dll", "Framework")]
    [TestCase(@"TestData\DevicePairingFolder.dll", "Framework64")]
    public void ResolvesMscorlibForTheTargetArchitecture(string rootFile, string framework)
    {
        var root = cache.GetBinary(Path.Combine(TestContext.CurrentContext.TestDirectory, rootFile));
        string runtime = TestEnvironment.FrameworkDirectory(framework);

        string source = Path.Combine(TestEnvironment.FrameworkDirectory("Framework64"), "mscorlib.dll");
        string mscorlib = FindPe.GetClrAssemblyPath(FindPe.GetTargetProcessor(root), source);
        Assert.That(mscorlib, Is.EqualTo(Path.Combine(runtime, "mscorlib.dll")).IgnoreCase);
        string local = Path.Combine(directory, "mscorlib.dll");
        Assert.That(FindPe.GetClrAssemblyPath(FindPe.GetTargetProcessor(root), local), Is.EqualTo(local));
        string coreLib = typeof(object).Assembly.Location;
        Assert.That(FindPe.GetClrAssemblyPath(FindPe.GetTargetProcessor(root), coreLib), Is.EqualTo(coreLib));
    }

    [TestCase(TargetArchitecture.I386, "Framework")]
    [TestCase(TargetArchitecture.AMD64, "Framework64")]
    public void ResolvesFrameworkReferencesWithoutUsingTheAnalyzersRuntime(TargetArchitecture architecture, string framework)
    {
        string host = Path.Combine(directory, "Host.dll");
        using var module = ModuleDefinition.CreateModule("Host.dll", ModuleKind.Dll);
        module.Architecture = architecture;
        module.AssemblyReferences.Add(new AssemblyNameReference("mscorlib", new Version(4, 0, 0, 0)));
        module.AssemblyReferences.Add(new AssemblyNameReference("System", new Version(4, 0, 0, 0)));
        module.Write(host);

        var image = cache.GetBinary(host);
        using var resolver = new ManagedAssemblySearch(image).CreateResolver();
        foreach (var reference in image.AssemblyReferences)
        {
            string expected = Path.Combine(TestEnvironment.FrameworkDirectory(framework), reference.Name + ".dll");
            Assert.That(resolver.Resolve(reference).MainModule.FileName, Is.EqualTo(expected).IgnoreCase);
        }
    }

    [Test]
    public void RefreshRechecksTheHostOfAnAnyCpuAssembly()
    {
        string path = Path.Combine(directory, "App.dll");
        using var module = ModuleDefinition.CreateModule("App.dll", ModuleKind.Dll);
        module.Write(path);
        File.WriteAllText(Path.ChangeExtension(path, ".runtimeconfig.json"), "{}");
        string host = Path.ChangeExtension(path, ".exe");
        File.Copy(TestEnvironment.TestDataPath("changepk.exe"), host);
        var first = new ModuleResolver(cache, cache.GetBinary(path));
        Assert.That(first.Processor, Is.EqualTo("amd64"));

        string x86Host = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "cmd.exe");
        File.Copy(x86Host, host, overwrite: true);
        var refreshed = new BinaryCache();
        Assert.That(new ModuleResolver(refreshed, refreshed.GetBinary(path)).Processor, Is.EqualTo("x86"));
        Assert.That(first.Processor, Is.EqualTo("amd64"));
    }

    [Test]
    public void SelectsArm64MscorlibEvenWithoutAnInstalledArm64Runtime()
    {
        string host = Path.Combine(directory, "Host.dll");
        using var module = ModuleDefinition.CreateModule("Host.dll", ModuleKind.Dll);
        module.Architecture = TargetArchitecture.ARM64;
        module.Write(host);

        var root = cache.GetBinary(host);
        string expected = Path.Combine(TestEnvironment.FrameworkDirectory("FrameworkArm64"), "mscorlib.dll");
        string source = Path.Combine(TestEnvironment.FrameworkDirectory("Framework64"), "mscorlib.dll");
        Assert.That(FindPe.GetClrAssemblyPath(FindPe.GetTargetProcessor(root), source), Is.EqualTo(expected).IgnoreCase);
    }
}
