using System;
using System.IO;
using System.Runtime.InteropServices;
using Mono.Cecil;
using NUnit.Framework;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class BinaryCacheTests
{
    private string cacheDirectory;
    private BinaryCacheImpl cache;

    [SetUp]
    public void SetUp()
    {
        cacheDirectory = Path.Combine(Path.GetTempPath(), "Dependencies.Tests", Guid.NewGuid().ToString("N"));
        cache = new BinaryCacheImpl(cacheDirectory, 0);
    }

    [TearDown]
    public void TearDown()
    {
        cache.Unload();
        Directory.Delete(cacheDirectory, recursive: true);
    }

    [TestCase("apisetschema.v2.dll")]
    [TestCase("apisetschema.v4.dll")]
    [TestCase("apisetschema.v6.dll")]
    [TestCase("changepk.exe")]
    [TestCase("SystemSettings.exe")]
    [TestCase("DevicePairingFolder.dll")]
    public void LoadsAndReusesBinaryWithoutLockingOriginal(string fileName)
    {
        string originalPath = Path.Combine(cacheDirectory, fileName);
        File.Copy(TestEnvironment.TestDataPath(fileName), originalPath);

        var binary = cache.GetBinary(originalPath);

        Assert.That(binary, Is.Not.Null);
        Assert.That(binary.LoadSuccessful, Is.True);
        Assert.That(binary.Filepath, Is.EqualTo(originalPath));
        Assert.That(cache.GetBinary(originalPath), Is.SameAs(binary));

        // A mapped original would prevent exclusive access
        using var _ = File.Open(originalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Test]
    public void MissingBinaryReturnsNull()
    {
        Assert.That(cache.GetBinary(Path.Combine(cacheDirectory, "missing.dll")), Is.Null);
    }

    [Test]
    public void IdenticalFilesKeepIndependentSourcePaths()
    {
        string original = TestEnvironment.TestDataPath("DevicePairingFolder.dll");
        string copy = Path.Combine(cacheDirectory, "copy.dll");
        File.Copy(original, copy);

        var first = cache.GetBinary(original);
        var second = cache.GetBinary(copy);

        Assert.That(second, Is.Not.SameAs(first));
        Assert.That(first.Filepath, Is.EqualTo(original));
        Assert.That(second.Filepath, Is.EqualTo(copy));
        Assert.That(cache.GetBinary(Path.Combine(cacheDirectory, ".", "COPY.dll")), Is.SameAs(second));
        Assert.That(second.Filepath, Is.EqualTo(copy));
    }

    [Test]
    public void FilesWithTheSamePrefixKeepSeparateDiskCopies()
    {
        string first = TestEnvironment.TestDataPath("DevicePairingFolder.dll");
        string second = Path.Combine(cacheDirectory, "second.dll");
        File.Copy(first, second);
        File.AppendAllText(second, "additional data after the PE image");

        var original = cache.GetBinary(first);
        var extended = cache.GetBinary(second);

        Assert.That(original.Properties.FileSize, Is.EqualTo(new FileInfo(first).Length));
        Assert.That(extended.Properties.FileSize, Is.EqualTo(new FileInfo(second).Length));
    }

    [Test]
    public void DetectsSameLengthChangesBeyondTheFirstKilobyte()
    {
        string path = Path.Combine(cacheDirectory, "updated.dll");
        File.Copy(TestEnvironment.TestDataPath("DevicePairingFolder.dll"), path);
        File.AppendAllText(path, "a");
        var lastWrite = File.GetLastWriteTimeUtc(path);
        var original = cache.GetBinary(path);

        using (var stream = File.OpenWrite(path))
        {
            stream.Seek(-1, SeekOrigin.End);
            stream.WriteByte((byte)'b');
        }
        File.SetLastWriteTimeUtc(path, lastWrite);

        var updated = cache.GetBinary(path);
        Assert.That(updated, Is.Not.Null.And.Not.SameAs(original));
        Assert.That(cache.GetBinary(path), Is.SameAs(updated));
    }

    [Test]
    public void NamedExportsCanBeImportedByOrdinal()
    {
        string file = TestEnvironment.TestDataPath("DevicePairingFolder.dll");
        Assert.That(BinaryCache.LookupImport(file, "", 1, true), Is.True);
        Assert.That(BinaryCache.LookupImport(file, "", 3, true), Is.False);
        Assert.That(BinaryCache.LookupImport(file, "DllCanUnloadNow", 0, false), Is.True);
        Assert.That(BinaryCache.LookupImport(file, "dllcanunloadnow", 0, false), Is.False);
    }

    [Test]
    public void ResolvesBareNameWithoutAnExplicitRoot()
    {
        var (strategy, module) = BinaryCache.ResolveModule("kernel32.dll");
        using (module)
        {
            Assert.That(strategy, Is.EqualTo(ModuleSearchStrategy.WellKnownDlls));
            Assert.That(module.LoadSuccessful, Is.True);
            Assert.That(module.IsWow64Dll(), Is.EqualTo(!Environment.Is64BitProcess));
        }
    }

    [TestCase("Newtonsoft.Json.dll", "Framework")]
    [TestCase(@"TestData\DevicePairingFolder.dll", "Framework64")]
    public void ResolvesMscorlibForTheTargetArchitecture(string rootFile, string framework)
    {
        var root = cache.GetBinary(Path.Combine(TestContext.CurrentContext.TestDirectory, rootFile));
        string runtime = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "Microsoft.NET", framework, RuntimeEnvironment.GetSystemVersion());

        string mscorlib = FindPe.GetClrAssemblyPath(root, typeof(object).Assembly.Location);
        Assert.That(mscorlib, Is.EqualTo(Path.Combine(runtime, "mscorlib.dll")).IgnoreCase);
        string local = Path.Combine(cacheDirectory, "mscorlib.dll");
        Assert.That(FindPe.GetClrAssemblyPath(root, local), Is.EqualTo(local));
    }

    [Test]
    public void RefreshRechecksTheHostOfACachedAnyCpuAssembly()
    {
        string path = Path.Combine(cacheDirectory, "App.dll");
        using var module = ModuleDefinition.CreateModule("App.dll", ModuleKind.Dll);
        module.Write(path);
        File.WriteAllText(Path.ChangeExtension(path, ".runtimeconfig.json"), "{}");
        string host = Path.ChangeExtension(path, ".exe");
        File.Copy(TestEnvironment.TestDataPath("changepk.exe"), host);
        var first = cache.GetBinary(path);
        Assert.That(FindPe.GetTargetProcessor(first), Is.EqualTo("amd64"));

        string x86Host = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "cmd.exe");
        File.Copy(x86Host, host, overwrite: true);
        var refreshed = cache.GetBinary(path);
        Assert.That(refreshed, Is.SameAs(first));
        FindPe.InvalidateTargetProcessor(refreshed);
        Assert.That(FindPe.GetTargetProcessor(refreshed), Is.EqualTo("x86"));
    }

    [Test]
    public void SelectsArm64MscorlibEvenWithoutAnInstalledArm64Runtime()
    {
        string host = Path.Combine(cacheDirectory, "Host.dll");
        using var module = ModuleDefinition.CreateModule("Host.dll", ModuleKind.Dll);
        module.Architecture = TargetArchitecture.ARM64;
        module.Write(host);

        var root = cache.GetBinary(host);
        string expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "Microsoft.NET", "FrameworkArm64", RuntimeEnvironment.GetSystemVersion(), "mscorlib.dll");
        Assert.That(FindPe.GetClrAssemblyPath(root, typeof(object).Assembly.Location), Is.EqualTo(expected).IgnoreCase);
    }
}
