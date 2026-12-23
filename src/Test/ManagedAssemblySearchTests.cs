using NUnit.Framework;
using System.IO;
using System.Reflection;
using System.Reflection.PortableExecutable;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class ManagedAssemblySearchTests : ModuleTestFixture
{
    private readonly BinaryCache cache = new();

    [Test]
    public void ManagedResolutionSharesTheCachedImageAndRetriesMissingFiles()
    {
        var host = TempPath("Host.dll");
        var tool = TempPath("Tool.exe");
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
        var host = TempPath("Host.dll");
        ManagedTestImage.Write(host, references: ["System.Runtime", "System.Private.CoreLib", "DependenciesLib"]);
        if (hasConfig)
            File.WriteAllText(Path.ChangeExtension(host, ".runtimeconfig.json"), """
                { "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": "999.0.0" } } }
                """);

        var image = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, image);
        Assert.That(image.AssemblyReferences.Select(r => resolver.Resolve(r)), Is.EqualTo(new PeSnapshot[3]));
    }

    [Test]
    public void ManagedResolutionSkipsInvalidCandidatesAndRejectsPaths()
    {
        var host = TempPath("Host.dll");
        ManagedTestImage.Write(host, references: ["Native", "Part", "Renamed", @"sub\Helper", "Good"]);
        File.Copy(TestEnvironment.TestDataPath("DevicePairingFolder.dll"), TempPath("Native.dll"));
        ManagedTestImage.Write(TempPath("Part.dll"), netmodule: true);
        var other = TempPath("Other.dll");
        ManagedTestImage.Write(other);
        File.Move(other, TempPath("Renamed.dll"));
        var sub = Directory.CreateDirectory(TempPath("sub")).FullName;
        ManagedTestImage.Write(Path.Combine(sub, "Helper.dll"));
        ManagedTestImage.Write(TempPath("Good.dll"));

        var image = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, image);
        Assert.That(image.AssemblyReferences.Select(reference => resolver.Resolve(reference)?.AssemblyName),
            Is.EqualTo(new[] { null, null, null, null, "Good" }));
    }

    [Test]
    public void WindowsRuntimeReferencesPreferWinmdFiles()
    {
        var host = TempPath("Host.dll");
        var winmd = TempPath("Component.winmd");
        ManagedTestImage.Write(host, references: ["Component"], referenceFlags: AssemblyFlags.WindowsRuntime);
        ManagedTestImage.Write(winmd);
        ManagedTestImage.Write(Path.ChangeExtension(winmd, ".dll"));

        var image = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, image);
        Assert.That(resolver.Resolve(image.AssemblyReferences.Single())?.Filepath, Is.EqualTo(winmd));
    }

    [TestCase(Machine.I386, "Framework")]
    [TestCase(Machine.Amd64, "Framework64")]
    public void ResolvesMscorlibForTheTargetArchitecture(Machine architecture, string framework)
    {
        var host = TempPath("Host.dll");
        ManagedTestImage.Write(host, architecture);
        var root = cache.GetBinary(host);
        var runtime = TestEnvironment.FrameworkDirectory(framework);

        var source = Path.Combine(TestEnvironment.FrameworkDirectory("Framework64"), "mscorlib.dll");
        var mscorlib = FindPe.GetClrAssemblyPath(FindPe.GetTargetProcessor(root), source);
        Assert.That(mscorlib, Is.EqualTo(Path.Combine(runtime, "mscorlib.dll")).IgnoreCase);
        var local = TempPath("mscorlib.dll");
        Assert.That(FindPe.GetClrAssemblyPath(FindPe.GetTargetProcessor(root), local), Is.EqualTo(local));
        var coreLib = typeof(object).Assembly.Location;
        Assert.That(FindPe.GetClrAssemblyPath(FindPe.GetTargetProcessor(root), coreLib), Is.EqualTo(coreLib));
    }

    [TestCase(Machine.I386, "Framework")]
    [TestCase(Machine.Amd64, "Framework64")]
    public void ResolvesFrameworkReferencesWithoutUsingTheAnalyzersRuntime(Machine architecture, string framework)
    {
        var host = TempPath("Host.dll");
        ManagedTestImage.Write(host, architecture, major: 4, references: ["mscorlib", "System"]);

        var image = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, image);
        foreach (var reference in image.AssemblyReferences)
        {
            var expected = Path.Combine(TestEnvironment.FrameworkDirectory(framework), reference.Name + ".dll");
            Assert.That(resolver.Resolve(reference)?.Filepath, Is.EqualTo(expected).IgnoreCase);
        }
    }

    [Test]
    public void Clr4PrivateAssembliesMustMatchTheRequestedStrongName()
    {
        var host = TempPath("Host.dll");
        // Use a signed AnyCPU dependency so only the requested identity varies.
        var library = typeof(CliWrap.Cli).Assembly;
        var identity = library.GetName();
        File.Copy(library.Location, TempPath(identity.Name + ".dll"));
        ManagedTestImage.Write(TempPath("Widget.dll"));
        ManagedTestImage.Write(host, major: 4, references: ["mscorlib"], strongReferences:
        [
            identity,
            new("Widget, Version=1.0.0.0, PublicKeyToken=b77a5c561934e089"),
            new(identity.FullName) { Version = new Version(1, 0, 0, 0) }
        ]);

        var image = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, image);
        var references = image.AssemblyReferences.Where(r => r.Name != "mscorlib");
        Assert.That(references.Select(r => resolver.Resolve(r)?.AssemblyFullName),
            Is.EqualTo(new[] { identity.FullName, null, null }));
    }

    [TestCase(2, Machine.Amd64)]
    [TestCase(4, Machine.Amd64)]
    [TestCase(4, Machine.I386)]
    [TestCase(4, Machine.Arm64)]
    public void FrameworkPrivateAssembliesMustSupportTheTargetProcessor(int clr, Machine machine)
    {
        var host = TempPath("Host.dll");
        ManagedTestImage.Write(host, machine, major: clr, references: ["mscorlib", "X86", "X64", "Neutral"]);
        ManagedTestImage.Write(TempPath("X86.dll"), flags: CorFlags.ILOnly | CorFlags.Requires32Bit);
        ManagedTestImage.Write(TempPath("X64.dll"), Machine.Amd64);
        ManagedTestImage.Write(TempPath("Neutral.dll"));

        var image = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, image);
        var references = image.AssemblyReferences.Where(r => r.Name != "mscorlib");
        string[] expected = [machine == Machine.I386 ? "X86" : null, machine == Machine.Amd64 ? "X64" : null, "Neutral"];
        Assert.That(references.Select(r => resolver.Resolve(r)?.AssemblyName), Is.EqualTo(expected));
    }

    [TestCase("GAC", "ADODB", "7.0.3300.0__b03f5f7f11d50a3a")]
    [TestCase("GAC_MSIL", "Microsoft.ManagementConsole", "3.0.0.0__31bf3856ad364e35")]
    [TestCase("GAC_64", "Microsoft.Interop.Security.AzRoles", "2.0.0.0__31bf3856ad364e35")]
    public void Clr4ProbesLegacyGacForExactStrongNames(string store, string name, string folder)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "assembly", store, name, folder, name + ".dll");
        if (!File.Exists(path))
            Assert.Ignore($"{name} is not installed in the legacy GAC.");

        var host = TempPath("Host.dll");
        var identity = AssemblyName.GetAssemblyName(path);
        File.Copy(path, TempPath(name + ".dll"));
        ManagedTestImage.Write(host, Machine.Amd64, major: 4, references: ["mscorlib"],
            strongReferences: [identity, new(identity.FullName) { Version = new Version(999, 0, 0, 0) }]);

        var image = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, image);
        var matches = image.AssemblyReferences.Where(r => r.Name == name).Select(r => resolver.Resolve(r)?.Filepath);
        Assert.That(matches, Is.EqualTo(new[] { path, null }).IgnoreCase);
    }

    [TestCase(@"Microsoft.NET\assembly\GAC_MSIL", 4)]
    [TestCase(@"Microsoft.NET\Framework64\v4.0.30319\WPF", 4)]
    [TestCase(@"Microsoft.NET\Framework\v2.0.50727", 2)]
    [TestCase(@"Microsoft.NET\Framework64\v3.5", 2)]
    [TestCase(@"assembly\GAC", 2)]
    [TestCase(@"assembly\GAC_32", 2)]
    [TestCase(@"assembly\GAC_MSILBackup", null)]
    [TestCase(@"Microsoft.NET\Framework64\v4.0.30319Copy", null)]
    [TestCase(@"Temp\Microsoft.NET\assembly\GAC_64", null)]
    public void OnlyInstalledFrameworkLocationsImplyAClrVersion(string directoryName, int? major)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), directoryName, "Library.dll");
        Assert.That(FindPe.GetInstalledFramework(path).Version?.Major, Is.EqualTo(major));
    }

    [Test]
    public void GacAssemblyWithoutMscorlibResolvesFrameworkReferences()
    {
        const string name = "Microsoft.Isam.Esent.Interop.Wsa";
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET",
            "assembly", "GAC_MSIL", name, "v4.0_10.0.0.0__31bf3856ad364e35", name + ".dll");
        if (!File.Exists(path))
            Assert.Ignore($"{name} is not installed.");

        var image = cache.GetBinary(path);
        Assert.That(image.MscorlibVersion, Is.Null);
        Assert.That(image.AssemblyReferences.Select(r => r.Name), Does.Contain("System.Runtime"));
        var resolver = new ManagedAssemblySearch(cache, image);
        foreach (var reference in image.AssemblyReferences)
            Assert.That(resolver.Resolve(reference)?.AssemblyName, Is.EqualTo(reference.Name));

        // Moving the same file to an unrelated folder provides no evidence of a Framework installation.
        var copy = TempPath(name + ".dll");
        File.Copy(path, copy);
        var local = cache.GetBinary(copy);
        var isolated = new ManagedAssemblySearch(cache, local);
        Assert.That(local.AssemblyReferences.Select(r => isolated.Resolve(r)), Is.All.Null);
    }

    [TestCase(Machine.I386, "GAC_32")]
    [TestCase(Machine.Amd64, "GAC_64")]
    [TestCase(Machine.Arm64, "GAC_ARM64")]
    public void ResolvesClr4GacReferencesForTheTargetArchitecture(Machine architecture, string store)
    {
        // This MSIL assembly in Windows references a processor-specific companion.
        const string name = "Microsoft.Management.Infrastructure";
        const string folder = "v4.0_1.0.0.0__31bf3856ad364e35";
        var gac = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET", "assembly");
        var msil = Path.Combine(gac, "GAC_MSIL", name, folder, name + ".dll");
        if (!File.Exists(msil))
            Assert.Ignore("Microsoft.Management.Infrastructure is not installed.");

        // The application directory must not shadow a strong-named GAC assembly.
        File.Copy(msil, TempPath(name + ".dll"));
        var host = TempPath("Host.dll");
        ManagedTestImage.Write(host, architecture, major: 4, references: ["mscorlib"],
            strongReferences: [AssemblyName.GetAssemblyName(msil)]);
        var image = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, image);

        var infrastructure = resolver.Resolve(image.AssemblyReferences.Single(r => r.Name == name));
        Assert.That(infrastructure?.Filepath, Is.EqualTo(msil).IgnoreCase);

        var expected = Path.Combine(gac, store, name + ".Native", folder, name + ".Native.dll");
        var native = resolver.Resolve(infrastructure.AssemblyReferences.Single(r => r.Name == name + ".Native"));
        // On machines without that architecture, never substitute a different processor's assembly.
        Assert.That(native?.Filepath, Is.EqualTo(File.Exists(expected) ? expected : null).IgnoreCase);
    }

    [Test]
    public void Clr4GacRequiresAnExactStrongName()
    {
        const string name = "Microsoft.Management.Infrastructure";
        var host = TempPath("Host.dll");
        ManagedTestImage.Write(host, references: [name], strongReferences:
        [
            new("mscorlib, Version=4.0.0.0, PublicKeyToken=b77a5c561934e089"),
            new($"{name}, Version=1.0.0.0, PublicKeyToken=b77a5c561934e089"),
            new($"{name}, Version=1.0.0.0, Culture=fr, PublicKeyToken=31bf3856ad364e35"),
            new($"{name}, Version=999.0.0.0, PublicKeyToken=31bf3856ad364e35")
        ]);
        var image = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, image);
        var references = image.AssemblyReferences.Where(r => r.Name == name);
        Assert.That(references.Select(r => resolver.Resolve(r)), Is.EqualTo(new PeSnapshot[4]));
    }

    [Test]
    public void Clr4RuntimeRejectsDifferentTokensCulturesAndNewerVersions()
    {
        var host = TempPath("Host.dll");
        ManagedTestImage.Write(host, Machine.Amd64, major: 4, references: ["mscorlib"], strongReferences:
        [
            new("System, Version=4.0.0.0, PublicKeyToken=31bf3856ad364e35"),
            new("System, Version=4.0.0.0, Culture=fr, PublicKeyToken=b77a5c561934e089"),
            new("System, Version=999.0.0.0, PublicKeyToken=b77a5c561934e089")
        ]);

        var image = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, image);
        var references = image.AssemblyReferences.Where(r => r.Name == "System");
        Assert.That(references.Select(r => resolver.Resolve(r)), Is.EqualTo(new PeSnapshot[3]));
    }

    [Test]
    public void Clr4RuntimeResolvesEarlierFrameworkReferencesBeforeProbingTheGac()
    {
        var host = TempPath("Host.dll");
        ManagedTestImage.Write(host, Machine.Amd64, major: 4, references: ["mscorlib"],
            strongReferences: [new("System, Version=2.0.0.0, PublicKeyToken=b77a5c561934e089")]);
        var image = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, image);
        var system = resolver.Resolve(image.AssemblyReferences.Single(r => r.Name == "System"));
        var expected = Path.Combine(TestEnvironment.FrameworkDirectory("Framework64"), "System.dll");
        Assert.That(system?.Filepath, Is.EqualTo(expected).IgnoreCase);
    }

    [Test]
    public void RuntimeConfigExcludesClr4Gac()
    {
        var host = TempPath("Host.dll");
        ManagedTestImage.Write(host, major: 4, references: ["mscorlib"],
            strongReferences: [new("System, Version=4.0.0.0, PublicKeyToken=b77a5c561934e089")]);
        File.WriteAllText(Path.ChangeExtension(host, ".runtimeconfig.json"), "{}");

        var image = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, image);
        Assert.That(image.AssemblyReferences.Select(r => resolver.Resolve(r)), Is.All.Null);
    }

    [Test]
    public void ChangingMscorlibArchitecturePreservesTheLegacyRuntime()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET");
        var source = Path.Combine(root, "Framework64", "v2.0.50727", "mscorlib.dll");
        var expected = Path.Combine(root, "Framework", "v2.0.50727", "mscorlib.dll");
        Assert.That(FindPe.GetClrAssemblyPath("x86", source), Is.EqualTo(expected).IgnoreCase);
    }

    [Test]
    public void SelectsArm64MscorlibEvenWithoutAnInstalledArm64Runtime()
    {
        var host = TempPath("Host.dll");
        ManagedTestImage.Write(host, Machine.Arm64);

        var root = cache.GetBinary(host);
        var expected = Path.Combine(TestEnvironment.FrameworkDirectory("FrameworkArm64"), "mscorlib.dll");
        var source = Path.Combine(TestEnvironment.FrameworkDirectory("Framework64"), "mscorlib.dll");
        Assert.That(FindPe.GetClrAssemblyPath(FindPe.GetTargetProcessor(root), source), Is.EqualTo(expected).IgnoreCase);
    }
}
