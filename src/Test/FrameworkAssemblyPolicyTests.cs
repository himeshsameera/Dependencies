using NUnit.Framework;
using System.IO;
using System.Reflection;
using System.Reflection.PortableExecutable;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class FrameworkAssemblyPolicyTests
{
    private DirectoryInfo directory;
    private string host;

    [SetUp]
    public void SetUp()
    {
        directory = Directory.CreateTempSubdirectory("Dependencies.");
        host = Path.Combine(directory.FullName, "Host.exe");
    }

    [TearDown]
    public void TearDown() => directory.Delete(recursive: true);

    private PeSnapshot Resolve(AssemblyName requested)
    {
        ManagedTestImage.Write(host, Machine.Amd64, major: 4, references: ["mscorlib"], strongReferences: [requested]);
        var cache = new BinaryCache();
        var root = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, root);
        return resolver.Resolve(root.AssemblyReferences.Single(r => r.Name == requested.Name));
    }

    [TestCase("System.Net.Http", "4.2.0.0")]
    [TestCase("System.IO.Compression", "4.2.0.0")]
    [TestCase("System.Runtime", "4.1.2.0")]
    [TestCase("System.Security.Cryptography.Algorithms", "4.3.0.0")]
    public void ResolvesNewerContractsToInstalledFrameworkImplementations(string name, string version)
    {
        var path = Path.Combine(TestEnvironment.FrameworkDirectory("Framework64"), name + ".dll");
        var request = AssemblyName.GetAssemblyName(path);
        request.Version = Version.Parse(version);

        var result = Resolve(request);
        Assert.That(result?.Filepath, Is.EqualTo(path).IgnoreCase);
        Assert.That(result.AssemblyVersion, Is.EqualTo(new Version(4, 0, 0, 0)));
    }

    [TestCase("System.Net.Http, Version=4.3.0.0, PublicKeyToken=b03f5f7f11d50a3a")]
    [TestCase("System.IO.Compression, Version=4.2.0.0, PublicKeyToken=b03f5f7f11d50a3a")]
    [TestCase("System.IO.Compression, Version=4.2.0.0, Culture=fr, PublicKeyToken=b77a5c561934e089")]
    [TestCase("System, Version=4.1.0.0, PublicKeyToken=b77a5c561934e089")]
    public void RejectsUnsupportedContracts(string identity) =>
        Assert.That(Resolve(new AssemblyName(identity)), Is.Null);

    [Test]
    public void RuntimeToolsDoNotOverrideAnExactPrivateAssembly()
    {
        const string filename = "Microsoft.Data.Entity.Build.Tasks.dll";
        var root = Directory.GetParent(TestEnvironment.FrameworkDirectory("Framework64")).FullName;
        var source = Path.Combine(root, "v3.5", filename);
        var local = Path.Combine(directory.FullName, filename);
        if (File.Exists(source))
            File.Copy(source, local);

        // The Framework 4 directory contains a 4.0 build tool with the same name and key.
        var request = new AssemblyName("Microsoft.Data.Entity.Build.Tasks, Version=3.5.0.0, PublicKeyToken=b03f5f7f11d50a3a");
        Assert.That(Resolve(request)?.Filepath, Is.EqualTo(File.Exists(local) ? local : null).IgnoreCase);
    }
}
