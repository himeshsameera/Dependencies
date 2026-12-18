using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Threading.Tasks;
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
        ManagedTestImage.Write(path, references: ["Library"], imports: ["user32.dll"]);

        var image = cache.GetBinary(path);
        File.Delete(path);
        Assert.That(image.IsClr, Is.True);
        Assert.That(image.ExternalModules, Does.Contain("user32.dll"));
        Assert.That(image.AssemblyReferences.Single(),
            Is.EqualTo(new ManagedAssemblyReference("Library", new Version(1, 0, 0, 0), false)));
    }

    [Test]
    public void ManagedResolutionSharesTheCachedImageAndRetriesMissingFiles()
    {
        string host = Path.Combine(directory, "Host.dll");
        string tool = Path.Combine(directory, "Tool.exe");
        ManagedTestImage.Write(host, references: ["Tool"]);
        var image = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, image);
        var reference = image.AssemblyReferences.Single();
        Assert.That(resolver.Resolve(reference), Is.Null);

        ManagedTestImage.Write(tool, major: 2);
        var resolved = resolver.Resolve(reference);
        Assert.That(resolved?.Filepath, Is.EqualTo(tool));
        File.Delete(tool);
        Assert.That(resolver.Resolve(reference), Is.SameAs(resolved));
        Assert.That(cache.GetBinary(tool), Is.SameAs(resolved));
        Assert.That(resolved.AssemblyFullName, Does.StartWith("Tool, Version=2.0.0.0"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void MissingTargetAssembliesDoNotBindToTheAnalyzer(bool hasConfig)
    {
        string host = Path.Combine(directory, "Host.dll");
        ManagedTestImage.Write(host, references: ["System.Runtime", "System.Private.CoreLib", "DependenciesLib"]);
        if (hasConfig)
            File.WriteAllText(Path.ChangeExtension(host, ".runtimeconfig.json"), """
                { "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": "999.0.0" } } }
                """);

        var image = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, image);
        Assert.That(image.AssemblyReferences.Select(resolver.Resolve), Is.EqualTo(new PeSnapshot[3]));
    }

    [Test]
    public void ManagedResolutionSkipsInvalidCandidatesAndRejectsPaths()
    {
        string host = Path.Combine(directory, "Host.dll");
        ManagedTestImage.Write(host, references: ["Native", "Part", "Renamed", @"sub\Helper", "Good"]);
        File.Copy(TestEnvironment.TestDataPath("DevicePairingFolder.dll"), Path.Combine(directory, "Native.dll"));
        ManagedTestImage.Write(Path.Combine(directory, "Part.dll"), netmodule: true);
        string other = Path.Combine(directory, "Other.dll");
        ManagedTestImage.Write(other);
        File.Move(other, Path.Combine(directory, "Renamed.dll"));
        string sub = Directory.CreateDirectory(Path.Combine(directory, "sub")).FullName;
        ManagedTestImage.Write(Path.Combine(sub, "Helper.dll"));
        ManagedTestImage.Write(Path.Combine(directory, "Good.dll"));

        var image = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, image);
        Assert.That(image.AssemblyReferences.Select(reference => resolver.Resolve(reference)?.AssemblyName),
            Is.EqualTo(new[] { null, null, null, null, "Good" }));
    }

    [Test]
    public void WindowsRuntimeReferencesPreferWinmdFiles()
    {
        string host = Path.Combine(directory, "Host.dll");
        string winmd = Path.Combine(directory, "Component.winmd");
        ManagedTestImage.Write(host, references: ["Component"], referenceFlags: AssemblyFlags.WindowsRuntime);
        ManagedTestImage.Write(winmd);
        ManagedTestImage.Write(Path.ChangeExtension(winmd, ".dll"));

        var image = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, image);
        Assert.That(resolver.Resolve(image.AssemblyReferences.Single())?.Filepath, Is.EqualTo(winmd));
    }

    [Test]
    public void ReadsOnlyLocalMetadataFilesAndKeepsReferencesWhenOnePartIsMissing()
    {
        string host = Path.Combine(directory, "Host.dll");
        string part = Path.Combine(directory, "Part.netmodule");
        string resource = Path.Combine(directory, "Data.bin");
        ManagedTestImage.Write(host, references: ["First"], imports: ["user32.dll"], files:
            [("Missing.netmodule", true), ("Data.bin", false), (@"..\Other.netmodule", true), ("Part.netmodule", true)]);
        ManagedTestImage.Write(resource, imports: ["Ignored.dll"], netmodule: true);
        ManagedTestImage.Write(part, references: ["Second"], imports: ["version.dll"], netmodule: true);

        var image = cache.GetBinary(host);
        File.Delete(host);
        File.Delete(part);
        Assert.That(image.AssemblyFiles.Select(file => Path.GetFileName(file.Filepath)),
            Is.EqualTo(new[] { "Missing.netmodule", "Part.netmodule" }));
        Assert.That(image.AssemblyFiles[0].Module, Is.Null);
        Assert.That(image.AssemblyFiles[1].Module, Is.SameAs(cache.GetBinary(part)));
        Assert.That(image.AssemblyReferences.Select(r => r.Name), Is.EqualTo(new[] { "First", "Second" }));
        Assert.That(image.ExternalModules, Is.EqualTo(new[] { "user32.dll", "version.dll" }));
        Assert.That(cache.GetBinary(part)?.ModuleReferences.Single(), Is.EqualTo("version.dll"));
    }

    [Test]
    public void AssemblyFilesCannotRecursivelyIncludeOtherAssemblies()
    {
        string first = Path.Combine(directory, "First.dll");
        string second = Path.Combine(directory, "Second.dll");
        ManagedTestImage.Write(first, references: ["A"], files: [("Second.dll", true)]);
        ManagedTestImage.Write(second, references: ["B"], files: [("First.dll", true)]);

        Assert.That(cache.GetBinary(first).AssemblyReferences.Single().Name, Is.EqualTo("A"));
        Assert.That(cache.GetBinary(second).AssemblyReferences.Single().Name, Is.EqualTo("B"));
        Assert.That(cache.GetBinary(first).AssemblyFiles.Single().Module, Is.Null);
        Assert.That(cache.GetBinary(second).AssemblyFiles.Single().Module, Is.Null);
    }

    [Test]
    public void InvalidClrMetadataPreservesNativeImports()
    {
        string host = Path.Combine(directory, "Broken.dll");
        ManagedTestImage.Write(host, references: ["Library"]);
        using (var stream = File.Open(host, FileMode.Open, FileAccess.ReadWrite))
        {
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            stream.Position = pe.PEHeaders.MetadataStartOffset;
            stream.WriteByte(0); // Corrupt the metadata signature without touching the PE headers.
        }

        var image = cache.GetBinary(host);
        Assert.That(image.IsClr, Is.True);
        Assert.That(image.Imports.Select(dll => dll.Name), Does.Contain("mscoree.dll").IgnoreCase);
        Assert.That(image.AssemblyName, Is.Null);
        Assert.That(image.AssemblyReferences, Is.Empty);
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

    [TestCase(Machine.I386, "Framework")]
    [TestCase(Machine.Amd64, "Framework64")]
    public void ResolvesFrameworkReferencesWithoutUsingTheAnalyzersRuntime(Machine architecture, string framework)
    {
        string host = Path.Combine(directory, "Host.dll");
        ManagedTestImage.Write(host, architecture, major: 4, references: ["mscorlib", "System"]);

        var image = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, image);
        foreach (var reference in image.AssemblyReferences)
        {
            string expected = Path.Combine(TestEnvironment.FrameworkDirectory(framework), reference.Name + ".dll");
            Assert.That(resolver.Resolve(reference)?.Filepath, Is.EqualTo(expected).IgnoreCase);
        }
    }

    [Test]
    public void RefreshRechecksTheHostOfAnAnyCpuAssembly()
    {
        string path = Path.Combine(directory, "App.dll");
        ManagedTestImage.Write(path);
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
    public void ChangingMscorlibArchitecturePreservesTheLegacyRuntime()
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET");
        string source = Path.Combine(root, "Framework64", "v2.0.50727", "mscorlib.dll");
        string expected = Path.Combine(root, "Framework", "v2.0.50727", "mscorlib.dll");
        Assert.That(FindPe.GetClrAssemblyPath("x86", source), Is.EqualTo(expected).IgnoreCase);
    }

    [Test]
    public void SelectsArm64MscorlibEvenWithoutAnInstalledArm64Runtime()
    {
        string host = Path.Combine(directory, "Host.dll");
        ManagedTestImage.Write(host, Machine.Arm64);

        var root = cache.GetBinary(host);
        string expected = Path.Combine(TestEnvironment.FrameworkDirectory("FrameworkArm64"), "mscorlib.dll");
        string source = Path.Combine(TestEnvironment.FrameworkDirectory("Framework64"), "mscorlib.dll");
        Assert.That(FindPe.GetClrAssemblyPath(FindPe.GetTargetProcessor(root), source), Is.EqualTo(expected).IgnoreCase);
    }
}
