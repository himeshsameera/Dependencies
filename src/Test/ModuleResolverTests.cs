using NUnit.Framework;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class ModuleResolverTests : ModuleTestFixture
{
    private static ModuleResolver CreateResolver(string path)
    {
        var cache = new BinaryCache(PeReadOptions.Dependencies, manifestRoot: path);
        return new ModuleResolver(cache, cache.GetBinary(path));
    }

    private static void AssertResolved(ModuleResolution result, ModuleSearchStrategy strategy, string path)
    {
        Assert.That(result.Status, Is.EqualTo(ResolutionStatus.Resolved), path);
        Assert.That(result.Strategy, Is.EqualTo(strategy), path);
        Assert.That(result.Filepath, Is.EqualTo(path).IgnoreCase);
    }

    [Test]
    public void CorruptCompressedManifestDoesNotPreventResolvingImports()
    {
        var host = WriteModule("Host.dll");
        var helper = WriteModule("Helper.dll");
        File.WriteAllBytes(host + ".manifest", "DCM\u0001"u8);

        var resolver = CreateResolver(host);
        Assert.That(resolver.Manifest.HasError, Is.True);
        AssertResolved(resolver.ResolveNativeImport(resolver.Root, "Helper.dll"), ModuleSearchStrategy.ApplicationDirectory, helper);
    }

    [Test]
    public void ScopesIsolationAwareManifestRedirectsToTheImportingDll()
    {
        var host = WriteModule("Host.exe", "Plugin.dll", "Sibling.dll");
        File.WriteAllText(host + ".manifest", """
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                <file name="msvcrt.dll" loadFrom="Default.dll" />
                <file name="SHLWAPI.dll" loadFrom="Shared.dll" />
            </assembly>
            """);
        const string redirect = """
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                <file name="msvcrt.dll" loadFrom="Private.dll" />
            </assembly>
            """;
        ManifestTestImage.WriteDll(TempPath("Plugin.dll"), 2, redirect);
        ManifestTestImage.WriteDll(TempPath("Sibling.dll"), 123, redirect);
        File.WriteAllText(TempPath("Sibling.dll.manifest"), redirect);
        foreach (var target in new[] { "Default.dll", "Shared.dll", "Private.dll" })
            WriteModule(target);

        var root = Analyze(host, depth: 2).Root;
        Check("Plugin.dll", "msvcrt.dll", "Private.dll");
        Check("Plugin.dll", "SHLWAPI.dll", "Shared.dll");
        Check("Sibling.dll", "msvcrt.dll", "Default.dll");

        void Check(string parent, string import, string target)
        {
            var dependency = Import(Import(root, parent), import);
            Assert.That(dependency.Resolution.Strategy, Is.EqualTo(ModuleSearchStrategy.SxS));
            Assert.That(dependency.Filepath, Is.EqualTo(TempPath(target)));
        }
    }

    [Test]
    public void ResolvesTheSameApiSetForTheRootAndItsNativeDependency()
    {
        const string contract = "api-ms-win-core-processthreads-l1-1-0.dll";
        var root = Analyze(TestEnvironment.TestDataPath("changepk.exe"), depth: 2).Root;
        var kernel32 = Import(root, "KERNEL32.dll");

        Assert.That(Path.GetFileName(Import(root, contract).Filepath), Is.EqualTo("kernel32.dll").IgnoreCase);
        Assert.That(Path.GetFileName(Import(kernel32, contract).Filepath), Is.EqualTo("kernelbase.dll").IgnoreCase);
        Assert.That(Import(root, contract).Resolution.Host, Is.EqualTo("kernel32.dll").IgnoreCase);
        Assert.That(Import(kernel32, contract).Resolution.Host, Is.EqualTo("kernelbase.dll").IgnoreCase);
    }

    [Test]
    public void OnlyRequiredImportsReportAnUnavailableContractAsMissing()
    {
        var resolver = CreateResolver(WriteModule("Host.dll"));
        var contract = ClrPh.Phlib.GetApiSetSchema().GetAll()
            .FirstOrDefault(entry => entry.Key.StartsWith("api-", StringComparison.OrdinalIgnoreCase)
                && entry.Value.GetHost("Host.dll") == "").Key;
        if (contract == null)
            Assert.Ignore("The installed API set schema has no unavailable contracts.");

        var name = contract + ".dll";
        var required = resolver.ResolveNativeImport(resolver.Root, name);
        Assert.That(required.Status, Is.EqualTo(ResolutionStatus.Missing));
        Assert.That(required.Host, Is.Empty);
        Assert.That(required.IsMissingOptionalImport, Is.False);
        var delayed = resolver.ResolveNativeImport(resolver.Root, name, delayed: true);
        Assert.That(delayed.Status, Is.EqualTo(ResolutionStatus.ApiSetWithoutHost));
        Assert.That(delayed.IsMissingOptionalImport, Is.True);
        Assert.That(resolver.ResolvePInvoke(resolver.Root, name), Is.EqualTo(delayed));
    }

    [Test]
    public void ManagedImportsPreferLiteralNamesAndOnlyAppendDllWhenEligible()
    {
        var host = WriteModule("Host.dll");
        var absolute = TempPath("Absolute.Native");
        var extensionless = TempPath("Absolute");
        var helper = WriteModule("Helper.Native.dll");
        var exact = WriteModule("Exact.Native");
        foreach (var file in new[] { "Exact.Native.dll", "Missing.DLL.dll", "Missing.EXE.dll", "Absolute.Native.dll", "Absolute.dll" })
            WriteModule(file);

        var resolver = CreateResolver(host);
        string Resolve(string name) => resolver.ResolvePInvoke(resolver.Root, name).Filepath;

        Assert.That(Resolve("Helper.Native"), Is.EqualTo(helper));
        Assert.That(Resolve("Exact.Native"), Is.EqualTo(exact));
        Assert.That(Resolve("Missing.DLL"), Is.Null);
        Assert.That(Resolve("Missing.EXE"), Is.Null);
        Assert.That(Resolve(absolute), Is.Null);
        Assert.That(Resolve(extensionless), Is.EqualTo(extensionless + ".dll"));
    }

    [TestCase(Machine.I386, Environment.SpecialFolder.SystemX86)]
    [TestCase(Machine.Amd64, Environment.SpecialFolder.System)]
    public void ResolvesAbsoluteSystem32ImportsUsingTargetSystemDirectory(Machine architecture, Environment.SpecialFolder system)
    {
        var host = TempPath("Host.dll");
        var requested = Path.Combine(Environment.SystemDirectory, "version.dll");
        var expected = Path.Combine(Environment.GetFolderPath(system), "version.dll");
        Directory.CreateDirectory(TempPath("System32"));
        var local = WriteModule(@"System32\version.dll", architecture);
        var flags = architecture == Machine.I386 ? CorFlags.ILOnly | CorFlags.Requires32Bit : CorFlags.ILOnly;
        ManagedTestImage.Write(host, architecture, flags);

        // Native descriptors and managed ModuleRefs must see the same system directory.
        var resolver = CreateResolver(host);
        AssertResolved(resolver.ResolvePInvoke(resolver.Root, requested), ModuleSearchStrategy.Fullpath, expected);
        AssertResolved(resolver.ResolvePInvoke(resolver.Root, local), ModuleSearchStrategy.Fullpath, local);
        AssertResolved(resolver.ResolveNativeImport(resolver.Root, requested), ModuleSearchStrategy.Fullpath, expected);
        AssertResolved(resolver.ResolveNativeImport(resolver.Root, @"\\?\" + requested), ModuleSearchStrategy.Fullpath, @"\\?\" + expected);
    }

    [Test]
    public void Wow64ExemptsOnlyMatchingSystem32Subdirectories()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (var relative in new[] { @"System32\Drivers\Etc\A.dll", @"System32\spool\drivers\B.dll", @"System32Backup\D.dll" })
        {
            var path = Path.Combine(windows, relative);
            Assert.That(Wow64.RedirectSystemPath(path, "x86"), Is.EqualTo(path).IgnoreCase);
        }

        var spooler = Path.Combine(windows, @"System32\spooler\C.dll");
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), @"spooler\C.dll");
        Assert.That(Wow64.RedirectSystemPath(spooler, "x86"), Is.EqualTo(expected).IgnoreCase);
    }

    [TestCase(Machine.I386, Environment.SpecialFolder.SystemX86)]
    [TestCase(Machine.Amd64, Environment.SpecialFolder.System)]
    public void ResolvesManifestLoadFromUsingTargetSystemDirectory(Machine architecture, Environment.SpecialFolder system)
    {
        var host = WriteModule("Host.dll", architecture);
        var actual = WriteModule("Actual.dll", architecture);
        File.WriteAllText(host + ".manifest", """
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" xmlns:asmv3="urn:schemas-microsoft-com:asm.v3" manifestVersion="1.0">
                <file name="version.dll" loadFrom="%SystemRoot%\system32\" />
                <file name="user32.dll" loadFrom="%SystemRoot%\system32" />
                <asmv3:file name="Other.dll" loadFrom="%SystemRoot%\System32\kernel32.dll" />
                <file name="Alias.dll" loadFrom="Actual.dll" />
            </assembly>
            """);

        var resolver = CreateResolver(host);
        ModuleResolution Resolve(string name) => resolver.ResolvePInvoke(resolver.Root, name);

        var folder = Environment.GetFolderPath(system);
        AssertResolved(Resolve("version.dll"), ModuleSearchStrategy.SxS, Path.Combine(folder, "version.dll"));
        Assert.That(Resolve("user32.dll").Status, Is.EqualTo(ResolutionStatus.Missing));
        AssertResolved(Resolve("Other.dll"), ModuleSearchStrategy.SxS, Path.Combine(folder, "kernel32.dll"));
        AssertResolved(Resolve("Alias.dll"), ModuleSearchStrategy.SxS, actual);
    }

    [Test]
    public void ReportsInvalidLoadFromAndKeepsOtherRedirects()
    {
        var host = WriteModule("Host.dll");
        var actual = WriteModule("Actual.dll");
        var local = WriteModule("Local.dll");
        WriteModule("A.dll"); // A bad redirect must still block normal DLL search.

        // The directory fits the Windows path limit until the DLL name is appended.
        var longDirectory = @"C:\" + string.Concat(Enumerable.Repeat(@"a\", 16381));
        File.WriteAllText(host + ".manifest", $"""
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                <file name="Before.dll" loadFrom="Actual.dll" />
                <file name="A.dll" loadFrom="bad|dir\A.dll" />
                <file name="B.dll" loadFrom="bad:dir\B.dll" />
                <file name="Long.dll" loadFrom="{longDirectory}" />
                <file name="After.dll" loadFrom="Actual.dll" />
            </assembly>
            """);

        var resolver = CreateResolver(host);
        ModuleResolution Resolve(string name) => resolver.ResolvePInvoke(resolver.Root, name);

        AssertResolved(Resolve("Before.dll"), ModuleSearchStrategy.SxS, actual);
        Assert.That(Resolve("A.dll").Status, Is.EqualTo(ResolutionStatus.Missing));
        AssertResolved(Resolve("After.dll"), ModuleSearchStrategy.SxS, actual);
        AssertResolved(Resolve("Local.dll"), ModuleSearchStrategy.ApplicationDirectory, local);

        var unresolved = resolver.Manifest.Where(entry => entry.Path == SxsEntry.UnresolvedPath);
        Assert.That(unresolved.Select(entry => entry.Name), Is.EquivalentTo(new[] { "A.dll", "B.dll", "Long.dll" }));
    }

    [Test]
    public void Arm64RejectsX64KnownDllsIncludingApiSetHosts()
    {
        if (RuntimeInformation.OSArchitecture != Architecture.X64)
            Assert.Ignore("This test needs x64 system DLLs.");

        const string contract = "api-ms-win-core-rtlsupport-l1-1-0.dll";
        var path = WriteModule("Arm64.dll", Machine.Arm64, "kernel32.dll", contract, "Helper.dll");
        var helper = WriteModule("Helper.dll", Machine.Arm64);
        // A mismatched KnownDLL still takes precedence over an application-local file.
        WriteModule("kernel32.dll", Machine.Arm64);

        var root = Analyze(path).Root;
        var local = Import(root, "Helper.dll");
        Assert.That(local.Resolution.Strategy, Is.EqualTo(ModuleSearchStrategy.ApplicationDirectory));
        Assert.That(local.Filepath, Is.EqualTo(helper));
        Assert.That(Import(root, contract).Resolution.Host, Is.EqualTo("ntdll.dll").IgnoreCase);
        Assert.That(Import(root, "kernel32.dll").Resolution.Host, Is.Null);
        foreach (var name in new[] { "kernel32.dll", contract })
        {
            var import = Import(root, name);
            Assert.That(import.Resolution.Status, Is.EqualTo(ResolutionStatus.ArchitectureMismatch));
            Assert.That(import.Resolution.Strategy, Is.Null);
            Assert.That(import.Filepath, Is.Null);
            Assert.That(import.Dependencies, Is.Empty);
        }
    }

    [Test]
    public void ReportsMissingApiSetHostAndContinuesWithOtherImports()
    {
        const string contract = "api-ms-win-core-rtlsupport-l1-1-0.dll";
        var path = WriteModule("Plugin.dll", contract, "user32.dll");
        // Redirect the contract's host to a missing file independently of the installed Windows components.
        File.WriteAllText(path + ".manifest", """
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                <file name="ntdll.dll" />
            </assembly>
            """);

        var root = Analyze(path, depth: 1).Root;
        var unresolved = Import(root, contract).Resolution;
        Assert.That(unresolved.Status, Is.EqualTo(ResolutionStatus.Missing));
        Assert.That(unresolved.Strategy, Is.Null);
        Assert.That(unresolved.Host, Is.EqualTo("ntdll.dll").IgnoreCase);
        Assert.That(Import(root, "user32.dll").Filepath,
            Is.EqualTo(Path.Combine(Environment.SystemDirectory, "user32.dll")).IgnoreCase);
    }

    [TestCase(Machine.I386, Machine.Amd64, false)]
    [TestCase(Machine.I386, Machine.Amd64, true)]
    [TestCase(Machine.Amd64, Machine.Arm64, false)]
    [TestCase(Machine.Arm64, Machine.Amd64, false)]
    public void IncompatibleRedirectsAndAbsolutePathsReportArchitectureMismatch(Machine target, Machine other, bool isManaged)
    {
        var host = TempPath("Host.dll");
        var incompatible = TempPath("Wrong.dll");
        ManagedTestImage.Write(host, target, flags: 0);
        ManagedTestImage.Write(incompatible, other);
        // The redirect must take precedence over a compatible application-local DLL.
        ManagedTestImage.Write(TempPath("Helper.dll"), target);
        File.WriteAllText(host + ".manifest", """
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                <file name="Helper.dll" loadFrom="Wrong.dll" />
            </assembly>
            """);

        var resolver = CreateResolver(host);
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
        var host = TempPath("Host.dll");
        var path = TempPath("Helper");
        ManagedTestImage.Write(host, Machine.Amd64);
        ManagedTestImage.Write(path, Machine.I386, CorFlags.ILOnly | CorFlags.Requires32Bit);
        ManagedTestImage.Write(path + ".dll");

        var cache = new BinaryCache();
        var resolver = new ModuleResolver(cache, cache.GetBinary(host));
        // An existing incompatible target must not be hidden by retrying with a .dll suffix.
        var literal = resolver.ResolvePInvoke(resolver.Root, path);
        Assert.That(literal.Status, Is.EqualTo(ResolutionStatus.ArchitectureMismatch));
        var anyCpu = resolver.ResolvePInvoke(resolver.Root, path + ".dll");
        Assert.That(anyCpu.Strategy, Is.EqualTo(ModuleSearchStrategy.Fullpath));
        Assert.That(anyCpu.Module, Is.SameAs(cache.GetBinary(path + ".dll")));
    }

    [Test]
    public void ResolvesExtensionlessNativeImportUsingTheTargetSystemDirectory()
    {
        var resolver = CreateResolver(Path.Combine(Environment.SystemDirectory, "cmd.exe"));
        var result = resolver.ResolveNativeImport(resolver.Root, "kernel32");
        Assert.That(result.Status, Is.EqualTo(ResolutionStatus.Resolved));
        Assert.That(result.Strategy, Is.EqualTo(ModuleSearchStrategy.WellKnownDlls));
        Assert.That(result.Module.Filepath, Is.EqualTo(Path.Combine(Environment.SystemDirectory, "kernel32.dll")).IgnoreCase);
        Assert.That(result.Module.Processor, Is.Not.EqualTo("x86"));
    }

    [Test]
    public void OnlyTheOptionalWindowsBasePinvokeCanOmitPresentationHost()
    {
        const string host = "Presentationhost_cor3.dll";
        var resolver = CreateResolver(typeof(System.Windows.DependencyObject).Assembly.Location);
        var image = resolver.Root;

        var pinvoke = resolver.ResolvePInvoke(image, host);
        Assert.That(pinvoke.Status, Is.EqualTo(ResolutionStatus.OptionalClrImport));
        Assert.That(pinvoke.IsMissingOptionalImport, Is.True);
        Assert.That(resolver.ResolveNativeImport(image, host).Status, Is.EqualTo(ResolutionStatus.Missing));
    }
}
