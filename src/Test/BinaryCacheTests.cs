using NUnit.Framework;
using System.IO;
using System.Reflection;
using System.Reflection.PortableExecutable;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class BinaryCacheTests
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
        var path = Path.Combine(directory, fileName);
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
        var path = CopyFile(fileName);
        var binary = cache.GetBinary(path);
        Assert.That(binary.Filepath, Is.EqualTo(path));
        Assert.That(cache.GetBinary(path), Is.SameAs(binary));

        using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        exclusive.SetLength(0);
        Assert.That(cache.GetBinary(path), Is.SameAs(binary));
    }

    [Test]
    public void DependencyWalkKeepsOnlyIsolationAwareManifestsOnDependencies()
    {
        var root = CopyFile("changepk.exe");
        var child = CopyFile("DevicePairingFolder.dll");
        var isolated = CopyFile("SystemSettings.exe");
        var walk = new BinaryCache(PeReadOptions.Dependencies, manifestRoot: root);
        Assert.That(walk.GetBinary(root).Manifest, Does.Contain("requireAdministrator"));
        // The DLL's manifest is #123, while SystemSettings embeds #2.
        Assert.That(walk.GetBinary(child).Manifest, Is.Empty);
        Assert.That(walk.GetBinary(child).IsolationAwareManifest, Is.Empty);
        Assert.That(walk.GetBinary(child).Imports, Is.Not.Empty);
        Assert.That(walk.GetBinary(isolated).IsolationAwareManifest, Does.Contain("Microsoft.Windows.Common-Controls"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void NativeRedirectSurvivesUnmappingAndBlocksFallbackWhenMissing(bool delayed)
    {
        var root = CopyFile("changepk.exe");
        var plugin = Path.Combine(directory, "Plugin.dll");
        ManifestTestImage.WriteDll(plugin, 2, """
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                <file name="kernel32.dll" loadFrom="Absent.dll" />
            </assembly>
            """);
        var resolver = new ModuleResolver(cache, cache.GetBinary(root));
        var importer = cache.GetBinary(plugin);
        Assert.That(importer, Is.Not.Null);
        File.Delete(plugin);

        var result = resolver.ResolveNativeImport(importer, "KERNEL32.dll", delayed);
        Assert.That(result.Status, Is.EqualTo(ResolutionStatus.Missing));
        Assert.That(result.Strategy, Is.Null);
        Assert.That(resolver.ResolveNativeImport(resolver.Root, "kernel32.dll").Strategy,
            Is.EqualTo(ModuleSearchStrategy.WellKnownDlls));
        Assert.That(resolver.ResolvePInvoke(importer, "kernel32.dll").Strategy,
            Is.EqualTo(ModuleSearchStrategy.WellKnownDlls));
    }

    [Test]
    public void SnapshotSurvivesReplacementAndDeletionUntilRefresh()
    {
        var path = CopyFile("DevicePairingFolder.dll");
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
        var path = Path.Combine(directory, "Plugin.dll");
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
        var host = Path.Combine(directory, "Host.dll");
        var tool = Path.Combine(directory, "Tool.exe");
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
        var host = Path.Combine(directory, "Host.dll");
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
        var host = Path.Combine(directory, "Host.dll");
        ManagedTestImage.Write(host, references: ["Native", "Part", "Renamed", @"sub\Helper", "Good"]);
        File.Copy(TestEnvironment.TestDataPath("DevicePairingFolder.dll"), Path.Combine(directory, "Native.dll"));
        ManagedTestImage.Write(Path.Combine(directory, "Part.dll"), netmodule: true);
        var other = Path.Combine(directory, "Other.dll");
        ManagedTestImage.Write(other);
        File.Move(other, Path.Combine(directory, "Renamed.dll"));
        var sub = Directory.CreateDirectory(Path.Combine(directory, "sub")).FullName;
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
        var host = Path.Combine(directory, "Host.dll");
        var winmd = Path.Combine(directory, "Component.winmd");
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
        var host = Path.Combine(directory, "Host.dll");
        var part = Path.Combine(directory, "Part.netmodule");
        var resource = Path.Combine(directory, "Data.bin");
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
        var first = Path.Combine(directory, "First.dll");
        var second = Path.Combine(directory, "Second.dll");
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
        var host = Path.Combine(directory, "Broken.dll");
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
    public void IdenticalFilesKeepIndependentSourcePaths()
    {
        var original = TestEnvironment.TestDataPath("DevicePairingFolder.dll");
        var copy = CopyFile("DevicePairingFolder.dll");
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
        var path = Path.Combine(directory, "missing.dll");
        Assert.That(cache.GetBinary(path), Is.Null);
        File.WriteAllText(path, "Invalid PE");
        Assert.That(cache.GetBinary(path), Is.Null);
        File.Delete(path);

        var locked = CopyFile("DevicePairingFolder.dll");
        using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.That(cache.GetBinary(locked), Is.Null);

        Assert.That(cache.GetBinary(locked), Is.Not.Null);
    }

    [Test]
    public void ModuleKeysCompareNamesAndNormalizedPathsIgnoringCase()
    {
        var path = Path.Combine(directory, "Host.dll");
        var key = new ModuleCacheKey("Contract.dll", path);
        var equivalent = new ModuleCacheKey("CONTRACT.DLL", Path.Combine(directory, ".", "HOST.DLL"));
        HashSet<ModuleCacheKey> keys = [key, new("Missing.dll", null)];

        Assert.That(key == equivalent, Is.True);
        Assert.That(keys.Contains(equivalent), Is.True);
        Assert.That(keys.Contains(new("MISSING.DLL", null)), Is.True);
        Assert.That(key != new ModuleCacheKey("Other.dll", path), Is.True);
        Assert.That(key != new ModuleCacheKey(key.Name, Path.Combine(directory, "Other.dll")), Is.True);
        Assert.That(key.ToString(), Is.EqualTo($"(Contract.dll, {path})"));
    }

    [Test]
    public void SharingMetadataPreservesEachResolutionPath()
    {
        var file = CopyFile("DevicePairingFolder.dll");
        var root = cache.GetBinary(file);
        var resolver = new ModuleResolver(cache, root);
        var result = resolver.ResolveNativeImport(root, "DEVICEPAIRINGFOLDER.DLL");
        Assert.That(result.Module, Is.SameAs(root));
        Assert.That(result.Strategy, Is.EqualTo(ModuleSearchStrategy.ApplicationDirectory));
        Assert.That(Path.GetFileName(result.Filepath), Is.EqualTo("DEVICEPAIRINGFOLDER.DLL"));
        Assert.That(root.Filepath, Is.EqualTo(file));
    }

    [TestCase(Machine.I386, Machine.Amd64, false)]
    [TestCase(Machine.I386, Machine.Amd64, true)]
    [TestCase(Machine.Amd64, Machine.Arm64, false)]
    [TestCase(Machine.Arm64, Machine.Amd64, false)]
    public void IncompatibleRedirectsAndAbsolutePathsReportArchitectureMismatch(Machine target, Machine other, bool isManaged)
    {
        var host = Path.Combine(directory, "Host.dll");
        var incompatible = Path.Combine(directory, "Wrong.dll");
        ManagedTestImage.Write(host, target, flags: 0);
        ManagedTestImage.Write(incompatible, other);
        // The redirect must take precedence over a compatible application-local DLL.
        ManagedTestImage.Write(Path.Combine(directory, "Helper.dll"), target);
        File.WriteAllText(host + ".manifest", """
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                <file name="Helper.dll" loadFrom="Wrong.dll" />
            </assembly>
            """);

        var resolver = new ModuleResolver(cache, cache.GetBinary(host));
        foreach (var name in new[] { "Helper.dll", incompatible })
        {
            var result = isManaged ? resolver.ResolvePInvoke(resolver.Root, name) : resolver.ResolveNativeImport(resolver.Root, name);
            Assert.That(result.Status, Is.EqualTo(ResolutionStatus.ArchitectureMismatch), name);
            Assert.That(result.Strategy, Is.Null);
            Assert.That(result.Module, Is.Null);
            Assert.That(result.Filepath, Is.Null);
        }
    }

    [Test]
    public void ManagedAbsolutePathsDistinguishAnyCpuFromX86Only()
    {
        var host = Path.Combine(directory, "Host.dll");
        var path = Path.Combine(directory, "Helper");
        ManagedTestImage.Write(host, Machine.Amd64);
        ManagedTestImage.Write(path, Machine.I386, CorFlags.ILOnly | CorFlags.Requires32Bit);
        ManagedTestImage.Write(path + ".dll");

        var resolver = new ModuleResolver(cache, cache.GetBinary(host));
        // An existing incompatible target must not be hidden by retrying with a .dll suffix.
        var literal = resolver.ResolvePInvoke(resolver.Root, path);
        Assert.That(literal.Status, Is.EqualTo(ResolutionStatus.ArchitectureMismatch));
        var anyCpu = resolver.ResolvePInvoke(resolver.Root, path + ".dll");
        Assert.That(anyCpu.Strategy, Is.EqualTo(ModuleSearchStrategy.Fullpath));
        Assert.That(anyCpu.Module, Is.SameAs(cache.GetBinary(path + ".dll")));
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
    public void ResolvesExtensionlessNativeImportUsingTheTargetSystemDirectory()
    {
        var root = cache.GetBinary(Path.Combine(Environment.SystemDirectory, "cmd.exe"));
        var result = new ModuleResolver(cache, root).ResolveNativeImport(root, "kernel32");
        Assert.That(result.Status, Is.EqualTo(ResolutionStatus.Resolved));
        Assert.That(result.Strategy, Is.EqualTo(ModuleSearchStrategy.WellKnownDlls));
        Assert.That(result.Module.Filepath, Is.EqualTo(Path.Combine(Environment.SystemDirectory, "kernel32.dll")).IgnoreCase);
        Assert.That(result.Module.Processor, Is.Not.EqualTo("x86"));
    }

    [Test]
    public void OnlyTheOptionalWindowsBasePinvokeCanOmitPresentationHost()
    {
        const string host = "Presentationhost_cor3.dll";
        var image = cache.GetBinary(typeof(System.Windows.DependencyObject).Assembly.Location);
        var resolver = new ModuleResolver(cache, image);

        var pinvoke = resolver.ResolvePInvoke(image, host);
        Assert.That(pinvoke.Status, Is.EqualTo(ResolutionStatus.OptionalClrImport));
        Assert.That(pinvoke.IsMissingOptionalImport, Is.True);
        Assert.That(resolver.ResolveNativeImport(image, host).Status, Is.EqualTo(ResolutionStatus.Missing));
    }

    [Test]
    public void LoadsNativeSystemModuleWithoutOpeningItsWow64Counterpart()
    {
        // On 64-bit Windows this file is in System32 and has no SysWOW64 counterpart.
        var path = Path.Combine(Environment.SystemDirectory, "apisetschema.dll");
        Assert.That(cache.GetBinary(path)?.Filepath, Is.EqualTo(path).IgnoreCase);
    }

    [Test]
    public void ResolvesNativeX86ImportsAfterRootIsUnmapped()
    {
        var system = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        var root = cache.GetBinary(Path.Combine(system, "cmd.exe"));
        Assert.That(root.Processor, Is.EqualTo("x86"));
        Assert.That(root.Imports, Is.Not.Empty);
        var resolver = new ModuleResolver(cache, root);
        var resolved = resolver.ResolveNativeImport(root, "kernel32.dll");
        Assert.That(resolved.Module.Filepath, Is.EqualTo(Path.Combine(system, "kernel32.dll")).IgnoreCase);
        Assert.That(resolved.Module.Processor, Is.EqualTo("x86"));
        Assert.That(resolved.Module.Exports, Is.Not.Empty);
    }

    [TestCase(Machine.I386, "Framework")]
    [TestCase(Machine.Amd64, "Framework64")]
    public void ResolvesMscorlibForTheTargetArchitecture(Machine architecture, string framework)
    {
        var host = Path.Combine(directory, "Host.dll");
        ManagedTestImage.Write(host, architecture);
        var root = cache.GetBinary(host);
        var runtime = TestEnvironment.FrameworkDirectory(framework);

        var source = Path.Combine(TestEnvironment.FrameworkDirectory("Framework64"), "mscorlib.dll");
        var mscorlib = FindPe.GetClrAssemblyPath(FindPe.GetTargetProcessor(root), source);
        Assert.That(mscorlib, Is.EqualTo(Path.Combine(runtime, "mscorlib.dll")).IgnoreCase);
        var local = Path.Combine(directory, "mscorlib.dll");
        Assert.That(FindPe.GetClrAssemblyPath(FindPe.GetTargetProcessor(root), local), Is.EqualTo(local));
        var coreLib = typeof(object).Assembly.Location;
        Assert.That(FindPe.GetClrAssemblyPath(FindPe.GetTargetProcessor(root), coreLib), Is.EqualTo(coreLib));
    }

    [TestCase(Machine.I386, "Framework")]
    [TestCase(Machine.Amd64, "Framework64")]
    public void ResolvesFrameworkReferencesWithoutUsingTheAnalyzersRuntime(Machine architecture, string framework)
    {
        var host = Path.Combine(directory, "Host.dll");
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
        var host = Path.Combine(directory, "Host.dll");
        // Use a signed AnyCPU dependency so only the requested identity varies.
        var library = typeof(CliWrap.Cli).Assembly;
        var identity = library.GetName();
        File.Copy(library.Location, Path.Combine(directory, identity.Name + ".dll"));
        ManagedTestImage.Write(Path.Combine(directory, "Widget.dll"));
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
        var host = Path.Combine(directory, "Host.dll");
        ManagedTestImage.Write(host, machine, major: clr, references: ["mscorlib", "X86", "X64", "Neutral"]);
        ManagedTestImage.Write(Path.Combine(directory, "X86.dll"), flags: CorFlags.ILOnly | CorFlags.Requires32Bit);
        ManagedTestImage.Write(Path.Combine(directory, "X64.dll"), Machine.Amd64);
        ManagedTestImage.Write(Path.Combine(directory, "Neutral.dll"));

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

        var host = Path.Combine(directory, "Host.dll");
        var identity = AssemblyName.GetAssemblyName(path);
        File.Copy(path, Path.Combine(directory, name + ".dll"));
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
        var copy = Path.Combine(directory, name + ".dll");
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
        File.Copy(msil, Path.Combine(directory, name + ".dll"));
        var host = Path.Combine(directory, "Host.dll");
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
        var host = Path.Combine(directory, "Host.dll");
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
        var host = Path.Combine(directory, "Host.dll");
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
        var host = Path.Combine(directory, "Host.dll");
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
        var host = Path.Combine(directory, "Host.dll");
        ManagedTestImage.Write(host, major: 4, references: ["mscorlib"],
            strongReferences: [new("System, Version=4.0.0.0, PublicKeyToken=b77a5c561934e089")]);
        File.WriteAllText(Path.ChangeExtension(host, ".runtimeconfig.json"), "{}");

        var image = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, image);
        Assert.That(image.AssemblyReferences.Select(r => resolver.Resolve(r)), Is.All.Null);
    }

    [Test]
    public void RefreshRechecksTheHostOfAnAnyCpuAssembly()
    {
        var path = Path.Combine(directory, "App.dll");
        ManagedTestImage.Write(path);
        File.WriteAllText(Path.ChangeExtension(path, ".runtimeconfig.json"), "{}");
        var host = Path.ChangeExtension(path, ".exe");
        File.Copy(TestEnvironment.TestDataPath("changepk.exe"), host);
        var first = new ModuleResolver(cache, cache.GetBinary(path));
        Assert.That(first.Processor, Is.EqualTo("amd64"));

        var x86Host = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "cmd.exe");
        File.Copy(x86Host, host, overwrite: true);
        var refreshed = new BinaryCache();
        Assert.That(new ModuleResolver(refreshed, refreshed.GetBinary(path)).Processor, Is.EqualTo("x86"));
        Assert.That(first.Processor, Is.EqualTo("amd64"));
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
        var host = Path.Combine(directory, "Host.dll");
        ManagedTestImage.Write(host, Machine.Arm64);

        var root = cache.GetBinary(host);
        var expected = Path.Combine(TestEnvironment.FrameworkDirectory("FrameworkArm64"), "mscorlib.dll");
        var source = Path.Combine(TestEnvironment.FrameworkDirectory("Framework64"), "mscorlib.dll");
        Assert.That(FindPe.GetClrAssemblyPath(FindPe.GetTargetProcessor(root), source), Is.EqualTo(expected).IgnoreCase);
    }
}
