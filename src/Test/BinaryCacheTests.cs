using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Dependencies.ClrPh;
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
        cache.Dispose();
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

        using var binary = cache.GetBinary(originalPath);

        Assert.That(binary.Module, Is.Not.Null);
        Assert.That(binary.Module.LoadSuccessful, Is.True);
        Assert.That(binary.Module.Filepath, Is.EqualTo(originalPath));
        using var again = cache.GetBinary(originalPath);
        Assert.That(again.Module, Is.SameAs(binary.Module));

        // A mapped original would prevent exclusive access
        using var _ = File.Open(originalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Test]
    public void MissingBinaryReturnsNull()
    {
        using var missing = cache.GetBinary(Path.Combine(cacheDirectory, "missing.dll"));
        Assert.That(missing.Module, Is.Null);
        Assert.That(missing.Strategy, Is.EqualTo(ModuleSearchStrategy.NOT_FOUND));
    }

    [Test]
    public void IdenticalFilesKeepIndependentSourcePaths()
    {
        string original = TestEnvironment.TestDataPath("DevicePairingFolder.dll");
        string copy = Path.Combine(cacheDirectory, "copy.dll");
        File.Copy(original, copy);

        using var first = cache.GetBinary(original);
        using var second = cache.GetBinary(copy);

        Assert.That(second.Module, Is.Not.SameAs(first.Module));
        Assert.That(first.Module.Filepath, Is.EqualTo(original));
        Assert.That(second.Module.Filepath, Is.EqualTo(copy));
        using var alias = cache.GetBinary(Path.Combine(cacheDirectory, ".", "COPY.dll"));
        Assert.That(alias.Module, Is.SameAs(second.Module));
        Assert.That(second.Module.Filepath, Is.EqualTo(copy));
    }

    [Test]
    public void FilesWithTheSamePrefixKeepSeparateDiskCopies()
    {
        string first = TestEnvironment.TestDataPath("DevicePairingFolder.dll");
        string second = Path.Combine(cacheDirectory, "second.dll");
        File.Copy(first, second);
        File.AppendAllText(second, "additional data after the PE image");

        using var original = cache.GetBinary(first);
        using var extended = cache.GetBinary(second);

        Assert.That(original.Module.Properties.FileSize, Is.EqualTo(new FileInfo(first).Length));
        Assert.That(extended.Module.Properties.FileSize, Is.EqualTo(new FileInfo(second).Length));
    }

    [Test]
    public void DetectsSameLengthChangesBeyondTheFirstKilobyte()
    {
        string path = Path.Combine(cacheDirectory, "updated.dll");
        File.Copy(TestEnvironment.TestDataPath("DevicePairingFolder.dll"), path);
        File.AppendAllText(path, "a");
        var lastWrite = File.GetLastWriteTimeUtc(path);
        using var original = cache.GetBinary(path);

        using (var stream = File.OpenWrite(path))
        {
            stream.Seek(-1, SeekOrigin.End);
            stream.WriteByte((byte)'b');
        }
        File.SetLastWriteTimeUtc(path, lastWrite);

        using var updated = cache.GetBinary(path);
        Assert.That(updated.Module, Is.Not.Null.And.Not.SameAs(original.Module));
        using var again = cache.GetBinary(path);
        Assert.That(again.Module, Is.SameAs(updated.Module));
    }

    [Test]
    public void NamedExportsCanBeImportedByOrdinal()
    {
        string file = TestEnvironment.TestDataPath("DevicePairingFolder.dll");
        using var lease = cache.GetBinary(file);
        var exports = lease.Module.GetExports();
        Assert.That(exports.Exists(e => BinaryCache.MatchesImport(e, "", 1, true)), Is.True);
        Assert.That(exports.Exists(e => BinaryCache.MatchesImport(e, "", 3, true)), Is.False);
        Assert.That(exports.Exists(e => BinaryCache.MatchesImport(e, "DllCanUnloadNow", 0, false)), Is.True);
        Assert.That(exports.Exists(e => BinaryCache.MatchesImport(e, "dllcanunloadnow", 0, false)), Is.False);
    }

    [Test]
    public void ResolvesBareNameWithoutAnExplicitRoot()
    {
        using var result = cache.ResolveModule("kernel32.dll");
        Assert.That(result.Strategy, Is.EqualTo(ModuleSearchStrategy.WellKnownDlls));
        Assert.That(result.Module.LoadSuccessful, Is.True);
        Assert.That(result.Module.Filepath, Is.EqualTo(Path.Combine(Environment.SystemDirectory, "kernel32.dll")).IgnoreCase);
        Assert.That(result.Module.IsWow64Dll(), Is.False);
    }

    [Test]
    public void LockedBinaryReturnsNull()
    {
        string path = Path.Combine(cacheDirectory, "locked.dll");
        File.Copy(TestEnvironment.TestDataPath("DevicePairingFolder.dll"), path);
        using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
        using var result = cache.GetBinary(path);
        Assert.That(result.Module, Is.Null);
    }

    [Test]
    public void UncachedMappingIsReleasedEvenOnException()
    {
        string path = Path.Combine(cacheDirectory, "uncached.dll");
        File.Copy(TestEnvironment.TestDataPath("DevicePairingFolder.dll"), path);
        using var uncached = BinaryCache.Create(false);
        PE image = null;
        Assert.Throws<InvalidOperationException>(() =>
        {
            using var lease = uncached.GetBinary(path);
            image = lease.Module;
            Assert.That(image.LoadSuccessful, Is.True);
            throw new InvalidOperationException();
        });
        Assert.That(image.LoadSuccessful, Is.False);
        using var writable = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Test]
    public void CachedMappingSurvivesOtherLeasesAndCacheShutdownUntilLastReaderFinishes()
    {
        string path = TestEnvironment.TestDataPath("DevicePairingFolder.dll");
        using var first = cache.GetBinary(path);
        var image = first.Module;
        first.Dispose();
        first.Dispose();

        using var second = cache.GetBinary(path);
        Assert.That(second.Module, Is.SameAs(image));
        cache.Dispose();
        Assert.That(image.GetImports(), Is.Not.Empty);
        second.Dispose();
        Assert.That(image.LoadSuccessful, Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ResolvesNativeX86ImportsAfterRootLeaseEnds(bool useCache)
    {
        string system = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        string path = Path.Combine(system, "cmd.exe");
        using var uncached = BinaryCache.Create(false);
        BinaryCache reader = useCache ? cache : uncached;
        ModuleResolver resolver;
        using (var root = reader.GetBinary(path))
        {
            Assert.That(root.Module.IsWow64Dll(), Is.True);
            Assert.That(root.Module.GetImports(), Is.Not.Empty);
            resolver = new ModuleResolver(reader, root.Module);
        }

        using var resolved = resolver.ResolveImport("kernel32.dll", isRequired: true);
        Assert.That(resolved.Module.Filepath, Is.EqualTo(Path.Combine(system, "kernel32.dll")).IgnoreCase);
        Assert.That(resolved.Module.GetProcessor(), Is.EqualTo("x86"));
        Assert.That(resolved.Module.GetExports(), Is.Not.Empty);
        if (useCache)
        {
            using var sha256 = SHA256.Create();
            using var stream = File.OpenRead(path);
            string hash = BitConverter.ToString(sha256.ComputeHash(stream)).Replace("-", "");
            var cached = Path.Combine(cacheDirectory, "BinaryCache", Phlib.GetClrPhArch().ToString(), "sha256-" + hash);
            Assert.That(File.Exists(cached), Is.True);
        }
    }

    [TestCase("Newtonsoft.Json.dll", "Framework")]
    [TestCase(@"TestData\DevicePairingFolder.dll", "Framework64")]
    public void ResolvesMscorlibForTheTargetArchitecture(string rootFile, string framework)
    {
        using var root = cache.GetBinary(Path.Combine(TestContext.CurrentContext.TestDirectory, rootFile));
        string runtime = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "Microsoft.NET", framework, RuntimeEnvironment.GetSystemVersion());

        string mscorlib = FindPe.GetClrAssemblyPath(FindPe.GetTargetProcessor(root.Module), typeof(object).Assembly.Location);
        Assert.That(mscorlib, Is.EqualTo(Path.Combine(runtime, "mscorlib.dll")).IgnoreCase);
        string local = Path.Combine(cacheDirectory, "mscorlib.dll");
        Assert.That(FindPe.GetClrAssemblyPath(FindPe.GetTargetProcessor(root.Module), local), Is.EqualTo(local));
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
        using var first = cache.GetBinary(path);
        Assert.That(new ModuleResolver(cache, first.Module).Processor, Is.EqualTo("amd64"));

        string x86Host = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "cmd.exe");
        File.Copy(x86Host, host, overwrite: true);
        using var refreshed = cache.GetBinary(path);
        Assert.That(refreshed.Module, Is.SameAs(first.Module));
        Assert.That(new ModuleResolver(cache, refreshed.Module).Processor, Is.EqualTo("x86"));
    }

    [Test]
    public void SelectsArm64MscorlibEvenWithoutAnInstalledArm64Runtime()
    {
        string host = Path.Combine(cacheDirectory, "Host.dll");
        using var module = ModuleDefinition.CreateModule("Host.dll", ModuleKind.Dll);
        module.Architecture = TargetArchitecture.ARM64;
        module.Write(host);

        using var root = cache.GetBinary(host);
        string expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "Microsoft.NET", "FrameworkArm64", RuntimeEnvironment.GetSystemVersion(), "mscorlib.dll");
        Assert.That(FindPe.GetClrAssemblyPath(FindPe.GetTargetProcessor(root.Module), typeof(object).Assembly.Location), Is.EqualTo(expected).IgnoreCase);
    }
}
