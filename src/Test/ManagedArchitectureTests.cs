using NUnit.Framework;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class ManagedArchitectureTests
{
    private readonly BinaryCache cache = new();
    private DirectoryInfo install;
    private string shared;

    [SetUp]
    public void SetUp()
    {
        install = Directory.CreateTempSubdirectory("Dependencies.");
        shared = CreateFramework("Microsoft.NETCore.App", "11.0.1");
    }

    private string CreateFramework(string name, string version)
    {
        var directory = install.CreateSubdirectory(Path.Combine("shared", name, version)).FullName;
        // hostfxr ignores incomplete framework installations without a dependency manifest.
        File.WriteAllText(Path.Combine(directory, name + ".deps.json"), "{}");
        return directory;
    }

    [TearDown]
    public void TearDown() => install.Delete(recursive: true);

    [TestCase(Machine.Amd64, CorFlags.ILOnly, false)]
    [TestCase(Machine.I386, CorFlags.ILOnly | CorFlags.Requires32Bit, false)]
    [TestCase(Machine.Arm64, CorFlags.ILOnly, true)]
    [TestCase(Machine.I386, CorFlags.ILOnly, true)]
    public void PrivateAssembliesRespectFixedArchitecturesWithoutRuntimeConfig(Machine target, CorFlags flags, bool acceptsArm64)
    {
        var host = Path.Combine(install.FullName, "Host.dll");
        ManagedTestImage.Write(host, target, flags, references: ["Arm64", "Neutral"]);
        ManagedTestImage.Write(Path.Combine(install.FullName, "Arm64.dll"), Machine.Arm64);
        ManagedTestImage.Write(Path.Combine(install.FullName, "Neutral.dll"));

        var image = cache.GetBinary(host);
        var search = new ManagedAssemblySearch(cache, image);
        string[] expected = [acceptsArm64 ? "Arm64" : null, "Neutral"];
        Assert.That(image.AssemblyReferences.Select(r => search.Resolve(r)?.AssemblyName), Is.EqualTo(expected));
        var resolver = new ModuleResolver(cache, image);
        Assert.That(image.AssemblyReferences.Select(r => resolver.ResolveAssembly(image, r).Module?.AssemblyName), Is.EqualTo(expected));
    }

    [TestCase(1)]
    [TestCase(2)]
    public void StandaloneLibraryIgnoresApplicationsThatListItInTheirManifests(int applicationCount)
    {
        var library = Path.Combine(install.FullName, "Library.dll");
        var local = Path.Combine(install.FullName, "Controller.dll");
        ManagedTestImage.Write(library, references: ["Controller"]);
        ManagedTestImage.Write(local);
        ManagedTestImage.Write(Path.Combine(install.CreateSubdirectory("win").FullName, "Controller.dll"));
        for (var i = 0; i < applicationCount; i++)
        {
            var host = Path.Combine(install.FullName, $"App{i}");
            File.Copy(TestEnvironment.TestDataPath("changepk.exe"), host + ".exe");
            File.WriteAllText(host + ".runtimeconfig.json", "{}");
            File.WriteAllText(host + ".deps.json", """
                {
                  "runtimeTarget": { "name": "current" },
                  "targets": { "current": { "Package/1.0": {
                    "runtime": { "lib/net11.0/Library.dll": {} },
                    "runtimeTargets": { "win/Controller.dll": { "rid": "win", "assetType": "runtime" } }
                  } } }
                }
                """);
        }

        var image = cache.GetBinary(library);
        var resolver = new ModuleResolver(cache, image);
        Assert.That(ManagedAssemblySearch.FindRuntimeConfig(new FileInfo(library)).Config, Is.Null);
        Assert.That(resolver.Processor, Is.EqualTo(image.Processor));
        Assert.That(resolver.ResolveAssembly(image, image.AssemblyReferences.Single()).Filepath, Is.EqualTo(local));
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public void UsesAppHostArchitectureUnlessTheAssemblyRequires32Bit(bool x86Host, bool requires32Bit)
    {
        var app = install.FullName;
        var path = Path.Combine(app, "Example.dll");
        var launcher = x86Host
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "cmd.exe")
            : TestEnvironment.TestDataPath("changepk.exe");
        File.Copy(launcher, Path.ChangeExtension(path, ".exe"));
        var flags = CorFlags.ILOnly;
        if (requires32Bit)
            flags |= CorFlags.Requires32Bit;
        ManagedTestImage.Write(path, flags: flags);
        File.WriteAllText(Path.ChangeExtension(path, ".runtimeconfig.json"), "{}");
        File.WriteAllText(path + ".manifest", """
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                <file name="version.dll" loadFrom="%SystemRoot%\system32\" />
            </assembly>
            """);

        var resolver = new ModuleResolver(cache, cache.GetBinary(path));
        var x86 = x86Host || requires32Bit;
        var system = Environment.GetFolderPath(x86 ? Environment.SpecialFolder.SystemX86 : Environment.SpecialFolder.System);
        var user32 = resolver.ResolvePInvoke(resolver.Root, "user32.dll");
        Assert.That(user32.Filepath, Is.EqualTo(Path.Combine(system, "user32.dll")).IgnoreCase);
        Assert.That(resolver.ResolveNativeImport(resolver.Root, "mscoree.dll").Filepath, Is.EqualTo(Path.Combine(system, "mscoree.dll")).IgnoreCase);
        var redirected = resolver.ResolvePInvoke(resolver.Root, "version.dll");
        Assert.That(redirected.Strategy, Is.EqualTo(ModuleSearchStrategy.SxS));
        Assert.That(redirected.Filepath, Is.EqualTo(Path.Combine(system, "version.dll")).IgnoreCase);
    }

    [TestCase(CorFlags.ILOnly, Environment.SpecialFolder.System)]
    [TestCase(CorFlags.ILOnly | CorFlags.Requires32Bit, Environment.SpecialFolder.SystemX86)]
    [TestCase(CorFlags.ILOnly | CorFlags.Prefers32Bit, Environment.SpecialFolder.SystemX86)]
    [TestCase(CorFlags.ILOnly | CorFlags.Requires32Bit | CorFlags.Prefers32Bit, Environment.SpecialFolder.SystemX86)]
    public void ResolvesManagedExecutablesWithoutRuntimeConfig(CorFlags flags, Environment.SpecialFolder system)
    {
        var path = Path.Combine(install.FullName, "Example.exe");
        var helper = Path.Combine(install.FullName, "Helper.dll");
        ManagedTestImage.Write(path, flags: flags);
        ManagedTestImage.Write(helper, system == Environment.SpecialFolder.SystemX86 ? Machine.I386 :
            RuntimeInformation.OSArchitecture == Architecture.Arm64 ? Machine.Arm64 : Machine.Amd64);

        var resolver = new ModuleResolver(cache, cache.GetBinary(path));
        var user32 = resolver.ResolvePInvoke(resolver.Root, "user32.dll");
        Assert.That(user32.Filepath, Is.EqualTo(Path.Combine(Environment.GetFolderPath(system), "user32.dll")).IgnoreCase);
        var local = resolver.ResolvePInvoke(resolver.Root, "Helper.dll");
        Assert.That(local.Strategy, Is.EqualTo(ModuleSearchStrategy.ApplicationDirectory));
        Assert.That(local.Filepath, Is.EqualTo(helper));
    }

    [Test]
    public void AnyCpuExecutableAcceptsOnlyArchitectureNeutralI386Netmodules()
    {
        var path = Path.Combine(install.FullName, "Host.exe");
        ManagedTestImage.Write(path);
        ManagedTestImage.Write(Path.Combine(install.FullName, "Part.netmodule"), netmodule: true);
        ManagedTestImage.Write(Path.Combine(install.FullName, "X86.netmodule"),
            flags: CorFlags.ILOnly | CorFlags.Requires32Bit, netmodule: true);

        var resolver = new ModuleResolver(cache, cache.GetBinary(path));
        Assert.That(resolver.ResolvePInvoke(resolver.Root, "Part.netmodule").Strategy,
            Is.EqualTo(ModuleSearchStrategy.ApplicationDirectory));
        Assert.That(resolver.ResolvePInvoke(resolver.Root, "X86.netmodule").Status, Is.EqualTo(ResolutionStatus.Missing));
    }

    [TestCase("GAC_32", "x86")]
    [TestCase("GAC_64", "amd64")]
    [TestCase("gac_arm64", "arm64")]
    [TestCase("GAC_MSIL", null)]
    [TestCase("GAC_64Backup", null)]
    public void OnlyInstalledArchitectureSpecificGacStoresImplyAProcessor(string store, string processor)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var relative = Path.Combine(store, "Library", "1.0.0.0__token", "Library.dll");
        foreach (var root in new[] { @"Microsoft.NET\assembly", "assembly" })
        {
            var path = Path.Combine(windows, root, relative);
            Assert.That(FindPe.GetInstalledFramework(path).Processor, Is.EqualTo(processor), path);
            Assert.That(FindPe.GetInstalledFramework(Path.Combine(install.FullName, root, relative)).Processor, Is.Null);
        }
    }

    [Test]
    public void AnyCpuGacLibraryFindsItsArchitectureSpecificCompanion()
    {
        const string folder = "v4.0_10.0.0.0__31bf3856ad364e35";
        const string library = "Microsoft.Virtualization.Client.RdpClientAxHost";
        const string companion = "Microsoft.Virtualization.Client.RdpClientInterop";
        var store = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET", "assembly", "GAC_64");
        var path = Path.Combine(store, library, folder, library + ".dll");
        var expected = Path.Combine(store, companion, folder, companion + ".dll");
        if (!File.Exists(path) || !File.Exists(expected))
            Assert.Ignore("The x64 Remote Desktop client assemblies are not installed.");

        var image = cache.GetBinary(path);
        Assert.That(FindPe.GetTargetProcessor(image), Is.EqualTo("amd64"));
        var search = new ManagedAssemblySearch(cache, image);
        var reference = image.AssemblyReferences.Single(r => r.Name == companion);
        Assert.That(search.Resolve(reference)?.Filepath, Is.EqualTo(expected).IgnoreCase);
    }

    [Test]
    public void AnyCpuFrameworkLibraryUsesItsInstallationsX86Host()
    {
        var system = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        File.Copy(Path.Combine(system, "cmd.exe"), Path.Combine(install.FullName, "dotnet.exe"));
        File.WriteAllText(Path.Combine(shared, "Microsoft.NETCore.App.runtimeconfig.json"), "{}");
        var library = Path.Combine(shared, "Facade.dll");
        ManagedTestImage.Write(library, imports: ["user32.dll"]);

        var resolver = new ModuleResolver(cache, cache.GetBinary(library));
        Assert.That(resolver.Processor, Is.EqualTo("x86"));
        Assert.That(resolver.ResolvePInvoke(resolver.Root, "user32.dll").Filepath,
            Is.EqualTo(Path.Combine(system, "user32.dll")).IgnoreCase);
    }

    [Test]
    public void OrdinaryFolderNamedSdkDoesNotOverrideApplicationConfiguration()
    {
        var folder = install.CreateSubdirectory(@"sdk\App");
        var app = new FileInfo(Path.Combine(folder.FullName, "App.dll"));
        var config = Path.ChangeExtension(app.FullName, ".runtimeconfig.json");
        File.WriteAllText(config, "{}");

        var (selected, root) = ManagedAssemblySearch.FindRuntimeConfig(app);
        Assert.That(root, Is.Null);
        Assert.That(selected, Is.EqualTo(config));
    }

    private string CreateSdk()
    {
        File.Copy(TestEnvironment.TestDataPath("changepk.exe"), Path.Combine(install.FullName, "dotnet.exe"));
        var sdk = install.CreateSubdirectory(@"sdk\11.0.100").FullName;
        File.WriteAllText(Path.Combine(sdk, "dotnet.runtimeconfig.json"), """
            { "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": "11.0.0" } } }
            """);
        return sdk;
    }

    [TestCase(true)]
    [TestCase(false)]
    public void RuntimeTargetOverridesThePortableStubAndExposesNativeImports(bool inSdk)
    {
        var directory = inSdk ? CreateSdk() : install.FullName;
        var host = Path.Combine(directory, "Tool.dll");
        ManagedTestImage.Write(host, inSdk ? Machine.Amd64 : Machine.I386, references: ["Controller"]);
        ManagedTestImage.Write(Path.Combine(directory, "Controller.dll"));
        var folder = Directory.CreateDirectory(Path.Combine(directory, @"runtimes\win\lib\net11.0"));
        var implementation = Path.Combine(folder.FullName, "Controller.dll");
        ManagedTestImage.Write(implementation, imports: ["advapi32.dll"]);
        File.WriteAllText(Path.Combine(directory, inSdk ? "dotnet.deps.json" : "Tool.deps.json"), """
            {
              "runtimeTarget": { "name": "current" },
              "targets": {
                "current": { "Controller/1.0": {
                  "runtime": { "lib/net11.0/Controller.dll": {} },
                  "runtimeTargets": {
                    "runtimes/win/lib/net11.0/Controller.dll": { "rid": "win", "assetType": "runtime" }
                  }
                } }
              }
            }
            """);

        var analysis = DependencyGraph.Open(host, [], directory);
        var controller = analysis.GetDependencies(analysis.Root.Image).Imports.Single(module => module.IsAssemblyReference).Image;
        Assert.That(controller?.Filepath, Is.EqualTo(implementation));
        Assert.That(analysis.GetDependencies(controller).Imports.Select(module => module.Name), Does.Contain("advapi32.dll"));
    }

    [TestCase(Machine.Amd64, "x64")]
    [TestCase(Machine.Arm64, "arm64")]
    [TestCase(Machine.I386, "win")]
    public void RuntimeTargetsUseTheApplicationsArchitectureAndLocalPath(Machine machine, string expectedFolder)
    {
        var sdk = CreateSdk();
        var host = Path.Combine(sdk, "Tool.dll");
        var flags = machine == Machine.I386 ? CorFlags.ILOnly | CorFlags.Requires32Bit : CorFlags.ILOnly;
        ManagedTestImage.Write(host, machine, flags, references: ["Helper"]);
        foreach (var folder in new[] { "win", "x64", "arm64", "linux", "native" })
        {
            var path = Directory.CreateDirectory(Path.Combine(sdk, folder)).FullName;
            ManagedTestImage.Write(Path.Combine(path, "Helper.dll"));
        }
        File.WriteAllText(Path.Combine(sdk, "dotnet.deps.json"), """
            {
              "runtimeTarget": { "name": "current" },
              "targets": { "current": { "Package/1.0": { "runtimeTargets": {
                "linux/Helper.dll": { "rid": "linux-x64", "assetType": "runtime" },
                "native/Helper.dll": { "rid": "win", "assetType": "native" },
                "win/Helper.dll": { "rid": "win", "assetType": "runtime" },
                "win-x64/Helper.dll": { "rid": "win-x64", "assetType": "runtime", "localPath": "x64/Helper.dll" },
                "win-arm64/Helper.dll": { "rid": "win-arm64", "assetType": "runtime", "localPath": "arm64/Helper.dll" }
              } } } }
            }
            """);

        var image = cache.GetBinary(host);
        var resolved = new ManagedAssemblySearch(cache, image).Resolve(image.AssemblyReferences.Single());
        Assert.That(resolved?.Filepath, Is.EqualTo(Path.Combine(sdk, expectedFolder, "Helper.dll")));
    }

    [Test]
    public void RuntimeTargetsCannotEscapeTheDeploymentDirectory()
    {
        var sdk = CreateSdk();
        var host = Path.Combine(sdk, "Tool.dll");
        ManagedTestImage.Write(host, references: ["Helper"]);
        ManagedTestImage.Write(Path.Combine(Directory.GetParent(sdk).FullName, "Helper.dll"));
        File.WriteAllText(Path.Combine(sdk, "dotnet.deps.json"), """
            {
              "runtimeTarget": { "name": "current" },
              "targets": { "current": { "Package/1.0": { "runtimeTargets": {
                "win/Helper.dll": { "rid": "win", "assetType": "runtime", "localPath": "../Helper.dll" }
              } } } }
            }
            """);
        var image = cache.GetBinary(host);
        Assert.That(new ManagedAssemblySearch(cache, image).Resolve(image.AssemblyReferences.Single()), Is.Null);
    }

    [TestCase("Major", true)]
    [TestCase("Minor", false)]
    [TestCase("Disable", false)]
    public void DesktopAndApplicationMustAgreeOnOneCoreRuntime(string policy, bool compatible)
    {
        var sdk = CreateSdk();
        var host = Path.Combine(sdk, "Tool.dll");
        ManagedTestImage.Write(host, references: ["Core", "OnlyInTen"]);
        var earlier = CreateFramework("Microsoft.NETCore.App", "10.0.0");
        ManagedTestImage.Write(Path.Combine(earlier, "Core.dll"), major: 10);
        ManagedTestImage.Write(Path.Combine(earlier, "OnlyInTen.dll"));
        var expected = Path.Combine(shared, "Core.dll");
        ManagedTestImage.Write(expected, major: 11);
        var desktop = CreateFramework("Microsoft.WindowsDesktop.App", "11.0.1");
        File.WriteAllText(Path.Combine(desktop, "Microsoft.WindowsDesktop.App.runtimeconfig.json"), """
            { "runtimeOptions": {
              "rollForward": "LatestPatch",
              "framework": { "name": "Microsoft.NETCore.App", "version": "11.0.1" }
            } }
            """);
        File.WriteAllText(Path.ChangeExtension(host, ".runtimeconfig.json"), $$"""
            { "runtimeOptions": { "rollForward": "{{policy}}", "frameworks": [
              { "name": "Microsoft.NETCore.App", "version": "10.0.0" },
              { "name": "Microsoft.WindowsDesktop.App", "version": "11.0.1" }
            ] } }
            """);

        var image = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, image);
        Assert.That(resolver.Resolve(image.AssemblyReferences[0])?.Filepath, Is.EqualTo(compatible ? expected : null));
        Assert.That(resolver.Resolve(image.AssemblyReferences[1]), Is.Null);
    }

    [Test]
    public void ApplicationConfigWithCommentsTakesPrecedenceOverSdkDefaults()
    {
        var sdk = CreateSdk();
        var library = Path.Combine(sdk, "Tool.dll");
        ManagedTestImage.Write(library, references: ["Shared"]);
        File.WriteAllText(Path.ChangeExtension(library, ".runtimeconfig.json"), """
            {
              // The tool targets an earlier runtime than its SDK.
              "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" } }
            }
            """);
        var earlier = CreateFramework("Microsoft.NETCore.App", "10.0.2");
        var expected = Path.Combine(earlier, "Shared.dll");
        ManagedTestImage.Write(expected);
        ManagedTestImage.Write(Path.Combine(shared, "Shared.dll"));

        var image = cache.GetBinary(library);
        var search = new ManagedAssemblySearch(cache, image);
        Assert.That(search.Resolve(image.AssemblyReferences.Single())?.Filepath, Is.EqualTo(expected));
    }

    [Test]
    public void LegacyRuntimeConfigUsesOnlyCompleteFrameworksFromTheTargetsInstallation()
    {
        var x86 = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        File.Copy(Path.Combine(x86, "cmd.exe"), Path.Combine(install.FullName, "dotnet.exe"));
        var sdk = install.CreateSubdirectory(@"sdk\6.0.100").FullName;
        var path = Path.Combine(sdk, "Tool.dll");
        ManagedTestImage.Write(path, references: ["Shared"]);
        const string config = """
            { "runtimeOptions": {
              "tfm": "net6.0",
              "framework": { "name": "Microsoft.NETCore.App", "version": "6.0.0" }
            } }
            """;
        var configPath = Path.ChangeExtension(path, ".runtimeconfig.json");
        File.WriteAllText(configPath, config);

        // Even when a newer global patch is installed, an x86 target must not bind to
        // the analyzer's framework. The newer target-local folder lacks a deps manifest.
        var expected = Path.Combine(CreateFramework("Microsoft.NETCore.App", "6.0.0"), "Shared.dll");
        var incomplete = install.CreateSubdirectory(@"shared\Microsoft.NETCore.App\6.0.999").FullName;
        ManagedTestImage.Write(expected);
        ManagedTestImage.Write(Path.Combine(incomplete, "Shared.dll"));

        var image = cache.GetBinary(path);
        var search = new ManagedAssemblySearch(cache, image);
        Assert.That(search.Resolve(image.AssemblyReferences.Single())?.Filepath, Is.EqualTo(expected));
        Assert.That(File.ReadAllText(configPath), Is.EqualTo(config));
    }

    [Test]
    public void ModernDotNetAcceptsEqualOrNewerVersionsForPrivateAndSharedAssemblies()
    {
        var sdk = CreateSdk();
        var host = Path.Combine(sdk, "Tool.dll");
        var library = typeof(CliWrap.Cli).Assembly;
        var identity = library.GetName();
        File.Copy(library.Location, Path.Combine(shared, identity.Name + ".dll"));
        ManagedTestImage.Write(host, major: 2, references: ["Older", "Equal", "Newer"], strongReferences:
        [
            new(identity.FullName) { Version = new Version(identity.Version.Major + 1, 0, 0, 0) },
            identity,
            new(identity.FullName) { Version = new Version(1, 0, 0, 0) }
        ]);
        ManagedTestImage.Write(Path.Combine(sdk, "Older.dll"), major: 1);
        ManagedTestImage.Write(Path.Combine(sdk, "Equal.dll"), major: 2);
        ManagedTestImage.Write(Path.Combine(sdk, "Newer.dll"), major: 3);

        var image = cache.GetBinary(host);
        var search = new ManagedAssemblySearch(cache, image);
        string[] expected = [null, "Equal", "Newer", null, identity.Name, identity.Name];
        Assert.That(image.AssemblyReferences.Select(r => search.Resolve(r)?.AssemblyName), Is.EqualTo(expected));
    }

    [TestCase(Machine.Amd64)]
    [TestCase(Machine.Arm64)]
    public void SharedFrameworkRequiresCompatibleHostAndAssemblies(Machine target)
    {
        var sdk = CreateSdk();
        var library = Path.Combine(sdk, "Tool.dll");
        ManagedTestImage.Write(library, target, references: ["Shared", "X64", "Arm64", "Private"]);
        ManagedTestImage.Write(Path.Combine(shared, "Shared.dll"));
        ManagedTestImage.Write(Path.Combine(shared, "X64.dll"), Machine.Amd64);
        ManagedTestImage.Write(Path.Combine(shared, "Arm64.dll"), Machine.Arm64);
        ManagedTestImage.Write(Path.Combine(sdk, "Private.dll"));

        var image = cache.GetBinary(library);
        var search = new ManagedAssemblySearch(cache, image);
        // The simulated installation has an x64 host. Even an AnyCPU framework
        // assembly belongs to that installation, while private files remain available.
        string[] expected = target == Machine.Amd64 ? ["Shared", "X64", null, "Private"] : [null, null, null, "Private"];
        Assert.That(image.AssemblyReferences.Select(reference => search.Resolve(reference)?.AssemblyName), Is.EqualTo(expected));
    }
}
