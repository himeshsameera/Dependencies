using Newtonsoft.Json.Linq;
using NUnit.Framework;
using System;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class CommandLineTests
{
    [TestCase]
    [TestCase("-h", "-imports")]
    [TestCase("-help", "-imports")]
    public void PrintsUsage(params string[] arguments)
    {
        string output = RunSuccessfully(arguments);

        Assert.That(output, Does.Contain("Usage : Dependencies.exe [-h] [-json] [-depth DEPTH]"));
        Assert.That(output, Does.Not.Contain("-cache"));
    }

    [TestCase("-knowndll", "ntdll.dll")]
    [TestCase("-apisets", "api-ms-win-")]
    public void PrintsSystemInformation(string command, string expectedOutput)
    {
        string output = RunSuccessfully(command);

        Assert.That(output, Does.Contain(expectedOutput).IgnoreCase);
    }

    [Test]
    public void PrintsOnlyHeaderWhenNoSideBySideDependencies()
    {
        string executable = TestEnvironment.TestDataPath("changepk.exe");
        string output = RunSuccessfully("-sxsentries", executable);

        Assert.That(output.TrimEnd(), Is.EqualTo($"[-] sxs dependencies for executable : {executable}"));
    }

    [Test]
    public void PrintsSideBySideEntries()
    {
        string executable = TestEnvironment.TestDataPath("SystemSettings.exe");
        string output = RunSuccessfully("-sxsentries", executable);

        // The AMD64 Common Controls assembly requested by SystemSettings.exe may be absent on ARM64.
        const string assemblyPrefix = "amd64_microsoft.windows.common-controls_6595b64144ccf1df_6.0.";
        string expectedEntry = Directory.GetFiles(SxsSearcher.WinSxsManifestDir, assemblyPrefix + "*.manifest").Length > 0
            ? $@"[+] comctl32.dll : {SxsSearcher.WinSxsDir}\{assemblyPrefix}"
            : "[x] Microsoft.Windows.Common-Controls : file ???";

        Assert.That(output, Does.StartWith($"[-] sxs dependencies for executable : {executable}"));
        Assert.That(output, Does.Contain(expectedEntry).IgnoreCase);
    }

    [TestCase("apisetschema.v2.dll")]
    [TestCase("apisetschema.v4.dll")]
    [TestCase("apisetschema.v6.dll")]
    public void PrintsApiSetSchema(string fileName)
    {
        string output = RunSuccessfully("-apisetsdll", TestEnvironment.TestDataPath(fileName));

        // The v2/v4 readers omit the "api-" prefix used by the v6 reader.
        Assert.That(output, Does.Contain("ms-win-core-handle-l1-1-0 -> [ kernelbase.dll ]"));
    }

    [TestCase("-imports", "changepk.exe", "Function EventRegister")]
    [TestCase("-exports", "DevicePairingFolder.dll", "Name : DllGetClassObject")]
    [TestCase("-manifest", "apisetschema.v6.dll", "No embedded pe manifest")]
    public void PrintsFileInformation(string command, string fileName, string expectedOutput)
    {
        string output = RunSuccessfully(command, TestEnvironment.TestDataPath(fileName));

        Assert.That(output, Does.Contain(expectedOutput));
    }

    [TestCase(192, 128, true)]
    [TestCase(192, 16, false)]  // Inside the DOS header
    [TestCase(129, 128, false)] // Truncated signature
    [TestCase(32, 128, false)]  // Truncated DOS header
    public void IdentifiesUnsupportedNeFilesOnlyWithACompleteSignature(int length, int offset, bool isNe)
    {
        string path = Path.GetTempFileName();
        try
        {
            byte[] bytes = new byte[192];
            "MZ"u8.CopyTo(bytes);
            bytes[0x3c] = (byte)offset; // e_lfanew
            "NE"u8.CopyTo(bytes.AsSpan(offset));
            File.WriteAllBytes(path, bytes.AsSpan(0, length));

            var (exitCode, output, error) = TestEnvironment.RunCli("-json", "-imports", path);
            Assert.That(output, Is.Empty);
            Assert.That(error, Does.Contain(path));
            if (isNe)
            {
                Assert.That(exitCode, Is.Not.Zero);
                Assert.That(error, Does.Contain("Unsupported 16-bit NE"));
            }
            else
                Assert.That(error, Does.Contain("Could not load file"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCase("schedsvc.dll.manifest.dcm", "schedsvc.dll.manifest")]
    [TestCase("schedsvc.dll.manifest", "schedsvc.dll.manifest")]
    [TestCase("with-declaration.manifest", "with-declaration.manifest")]
    public void PrintsManifestXmlVerbatim(string inputFile, string expectedXmlFile)
    {
        string output = RunSuccessfully("-wcpex", TestEnvironment.TestDataPath(inputFile));
        string expected = File.ReadAllText(TestEnvironment.TestDataPath(expectedXmlFile));

        Assert.That(output, Is.EqualTo(expected + Environment.NewLine));
    }

    [TestCase("-assemblyrefs", typeof(BinaryCache), "-ClrPhlib : ClrPhlib,")]
    [TestCase("-assemblyrefs", typeof(BinaryCache), "-LibSxS : LibSxS,")]
    [TestCase("-modulerefs", typeof(LibSxS.Delta.DeltaAPI), "-msdelta.dll")]
    public void PrintsManagedReferences(string command, Type type, string expectedReference)
    {
        string output = RunSuccessfully(command, type.Assembly.Location);

        Assert.That(output, Does.Contain(expectedReference));
    }

    [Test]
    public void AssemblyReferenceJsonReportsTheRequestedVersion()
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            WriteAssembly(directory, "Host", 1, "Library");
            WriteAssembly(directory, "Library", 2);
            string path = Path.Combine(directory, "Host.dll");
            var json = JObject.Parse(RunSuccessfully("-json", "-assemblyrefs", path));
            var expected = JObject.Parse("""
                { "AssemblyReferences": [ { "Name": "Library", "Version": "1.0.0.0", "IsWindowsRuntime": false } ] }
                """);
            Assert.That(JToken.DeepEquals(json, expected), Is.True, json.ToString());
            Assert.That(RunSuccessfully("-assemblyrefs", path), Does.Contain("Library, Version=2.0.0.0"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void PrintsModuleReferencesAsJsonStrings()
    {
        string path = typeof(LibSxS.Delta.DeltaAPI).Assembly.Location;
        var modules = JObject.Parse(RunSuccessfully("-json", "-modulerefs", path))["ModuleReferences"];
        Assert.That(modules.Values<string>(), Does.Contain("msdelta.dll"));
    }

    [TestCase("11.0.1")]
    [TestCase("11.0.10")]
    public void ResolvesSdkReferencesFromTheHostingRuntimeAfterLocalAssemblies(string installedVersion)
    {
        string install = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string sdk = Directory.CreateDirectory(Path.Combine(install, "sdk", "11.0.101")).FullName;
        try
        {
            string shared = Path.Combine(install, "shared", "Microsoft.NETCore.App");
            string runtime = Path.Combine(shared, installedVersion);
            string other = Path.Combine(shared, "10.0.5");
            File.WriteAllText(Path.Combine(sdk, "dotnet.runtimeconfig.json"), """
                { "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": "11.0.1" } } }
                """);

            // An SDK can host a library built against an earlier version of .NET.
            WriteAssembly(sdk, "Library", 10, "System.Runtime", "System.Diagnostics.DiagnosticSource", "Local", "OtherRuntimeOnly");
            // A native DLL with the requested name cannot satisfy an assembly reference.
            File.Copy(TestEnvironment.TestDataPath("DevicePairingFolder.dll"), Path.Combine(sdk, "System.Runtime.dll"));
            WriteAssembly(runtime, "System.Runtime", 11);
            WriteAssembly(runtime, "System.Diagnostics.DiagnosticSource", 11);
            WriteAssembly(runtime, "Local", 11);
            WriteAssembly(sdk, "Local", 10);
            WriteAssembly(other, "System.Diagnostics.DiagnosticSource", 10);
            WriteAssembly(other, "OtherRuntimeOnly", 10);

            string output = RunSuccessfully("-assemblyrefs", Path.Combine(sdk, "Library.dll"));
            Assert.That(output, Does.Contain("-System.Diagnostics.DiagnosticSource : System.Diagnostics.DiagnosticSource, Version=11.0.0.0"));
            Assert.That(output, Does.Contain("-System.Runtime : System.Runtime, Version=11.0.0.0"));
            Assert.That(output, Does.Contain("-Local : Local, Version=10.0.0.0"));
            Assert.That(output, Does.Contain("-OtherRuntimeOnly" + Environment.NewLine));
        }
        finally
        {
            Directory.Delete(install, recursive: true);
        }
    }

    [Test]
    public void PrefersDesktopImplementationOverCoreFacadeAfterApplicationFiles()
    {
        string install = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string app = Path.Combine(install, "app");
        try
        {
            WriteAssembly(app, "Example", 10, "WindowsBase", "Local");
            WriteAssembly(app, "Local", 1);
            string shared = Path.Combine(install, "shared");
            WriteAssembly(Path.Combine(shared, "Microsoft.NETCore.App", "10.0.1"), "WindowsBase", 4);
            string desktop = Path.Combine(shared, "Microsoft.WindowsDesktop.App", "10.0.1");
            WriteAssembly(desktop, "WindowsBase", 10);
            WriteAssembly(desktop, "Local", 10);
            File.WriteAllText(Path.Combine(app, "Example.runtimeconfig.json"), """
                { "runtimeOptions": { "frameworks": [
                    { "name": "Microsoft.NETCore.App", "version": "10.0.0" },
                    { "name": "Microsoft.WindowsDesktop.App", "version": "10.0.0" }
                ] } }
                """);

            var (exitCode, output, error) = TestEnvironment.RunCli(
                env => env.Set("DOTNET_ROOT_X64", install), "-assemblyrefs", Path.Combine(app, "Example.dll"));
            Assert.That(exitCode, Is.Zero, error);
            Assert.That(output, Does.Contain("-WindowsBase : WindowsBase, Version=10.0.0.0"));
            Assert.That(output, Does.Contain("-Local : Local, Version=1.0.0.0"));
        }
        finally
        {
            Directory.Delete(install, recursive: true);
        }
    }

    [Test]
    public void ResolvesAppReferencesFromTheConfiguredRuntimeAfterLocalAssemblies()
    {
        string install = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string app = Directory.CreateDirectory(Path.Combine(install, "app")).FullName;
        try
        {
            string shared = Path.Combine(install, "shared", "Microsoft.NETCore.App");
            string older = Path.Combine(shared, "10.0.8");
            string runtime = Path.Combine(shared, "10.0.16");
            string newer = Path.Combine(shared, "11.0.1");
            string path = Path.Combine(app, "Example.dll");
            WriteAssembly(app, "Example", 10, "System.Reflection.Metadata", "System.Runtime", "Local", "OtherRuntimeOnly");
            File.WriteAllText(Path.ChangeExtension(path, ".runtimeconfig.json"), """
                { "runtimeOptions": { "tfm": "net10.0", "rollForward": "major",
                  "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" } } }
                """);
            // The root's own config takes priority even when a sibling app uses it.
            File.WriteAllText(Path.Combine(app, "Other.runtimeconfig.json"), "{}");
            WriteDepsFile(app, "Other", "Example.dll");
            WriteAssembly(older, "System.Reflection.Metadata", 8);
            WriteAssembly(runtime, "System.Reflection.Metadata", 10);
            WriteAssembly(runtime, "System.Runtime", 10);
            WriteAssembly(runtime, "Local", 10);
            // A malformed nested config must not discard the already selected runtime.
            File.WriteAllText(Path.Combine(runtime, "Microsoft.NETCore.App.runtimeconfig.json"), "{");
            WriteAssembly(app, "Local", 1);
            WriteAssembly(newer, "System.Reflection.Metadata", 11);
            WriteAssembly(newer, "OtherRuntimeOnly", 11);

            var (exitCode, output, error) = TestEnvironment.RunCli(
                env => env.Set("DOTNET_ROOT_X64", install), "-assemblyrefs", path);
            Assert.That(exitCode, Is.Zero, error);
            Assert.That(error, Is.Empty);
            Assert.That(output, Does.Contain("-System.Reflection.Metadata : System.Reflection.Metadata, Version=10.0.0.0"));
            Assert.That(output, Does.Contain("-System.Runtime : System.Runtime, Version=10.0.0.0"));
            Assert.That(output, Does.Contain("-Local : Local, Version=1.0.0.0"));
            Assert.That(output, Does.Contain("-OtherRuntimeOnly" + Environment.NewLine));
        }
        finally
        {
            Directory.Delete(install, recursive: true);
        }
    }

    [TestCase("Library.dll")]
    [TestCase("lib/net10.0/library.dll")]
    public void ResolvesLibraryReferencesFromTheApplicationThatListsIt(string asset)
    {
        string install = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string app = Directory.CreateDirectory(Path.Combine(install, "app")).FullName;
        try
        {
            string shared = Path.Combine(install, "shared");
            string desktop = Path.Combine(shared, "Microsoft.WindowsDesktop.App", "10.0.16");
            WriteAssembly(app, "Library", 10, "System.Drawing.Common", "System.Runtime", "Local");
            WriteAssembly(app, "Local", 1);
            WriteAssembly(desktop, "System.Drawing.Common", 10);
            WriteAssembly(desktop, "Local", 10);
            WriteAssembly(Path.Combine(shared, "Microsoft.NETCore.App", "10.0.16"), "System.Runtime", 10);
            File.WriteAllText(Path.Combine(desktop, "Microsoft.WindowsDesktop.App.runtimeconfig.json"), """
                { "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.16" } } }
                """);
            File.WriteAllText(Path.Combine(app, "Desktop.App.runtimeconfig.json"), """
                { "runtimeOptions": { "frameworks": [ { "name": "Microsoft.WindowsDesktop.App", "version": "10.0.0" } ] } }
                """);
            WriteDepsFile(app, "Desktop.App", asset);
            File.WriteAllText(Path.Combine(app, "Other.runtimeconfig.json"), "{}");
            WriteDepsFile(app, "Other", "OtherLibrary.dll");
            File.WriteAllText(Path.Combine(app, "Broken.runtimeconfig.json"), "{}");
            File.WriteAllText(Path.Combine(app, "Broken.deps.json"), "{");

            var (exitCode, output, error) = TestEnvironment.RunCli(
                env => env.Set("DOTNET_ROOT_X64", install), "-assemblyrefs", Path.Combine(app, "Library.dll"));
            Assert.That(exitCode, Is.Zero, error);
            Assert.That(error, Is.Empty);
            Assert.That(output, Does.Contain("-System.Drawing.Common : System.Drawing.Common, Version=10.0.0.0"));
            Assert.That(output, Does.Contain("-System.Runtime : System.Runtime, Version=10.0.0.0"));
            Assert.That(output, Does.Contain("-Local : Local, Version=1.0.0.0"));
        }
        finally
        {
            Directory.Delete(install, recursive: true);
        }
    }

    [TestCase(0)]
    [TestCase(2)]
    public void DoesNotGuessTheLibraryRuntimeWithoutAUniqueHost(int matchingHosts)
    {
        string install = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string app = Path.Combine(install, "app");
        try
        {
            WriteAssembly(app, "Library", 10, "RuntimeOnly");
            WriteAssembly(Path.Combine(install, "shared", "Microsoft.NETCore.App", "10.0.16"), "RuntimeOnly", 10);
            for (int i = 0; i < 2; i++)
            {
                string host = $"Host{i}";
                File.WriteAllText(Path.Combine(app, host + ".runtimeconfig.json"), """
                    { "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" } } }
                    """);
                WriteDepsFile(app, host, i < matchingHosts ? "Library.dll" : "OtherLibrary.dll");
            }

            var (exitCode, output, error) = TestEnvironment.RunCli(
                env => env.Set("DOTNET_ROOT_X64", install), "-assemblyrefs", Path.Combine(app, "Library.dll"));
            Assert.That(exitCode, Is.Zero, error);
            Assert.That(error, Is.Empty);
            Assert.That(output, Does.Contain("-RuntimeOnly" + Environment.NewLine));
        }
        finally
        {
            Directory.Delete(install, recursive: true);
        }
    }

    [TestCase("Microsoft.WindowsDesktop.App")]
    [TestCase("Microsoft.AspNetCore.App")]
    public void ResolvesTransitiveFrameworksUsingTheirOwnRollForwardPolicy(string framework)
    {
        string install = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string app = Directory.CreateDirectory(Path.Combine(install, "app")).FullName;
        try
        {
            string shared = Path.Combine(install, "shared");
            string parent = Path.Combine(shared, framework, "10.0.8");
            string core = Path.Combine(shared, "Microsoft.NETCore.App", "10.0.16");
            WriteAssembly(app, "Example", 10, "FrameworkOnly", "System.Runtime", "Local");
            WriteAssembly(app, "Local", 1);
            WriteAssembly(parent, "FrameworkOnly", 10);
            WriteAssembly(core, "System.Runtime", 10);
            WriteAssembly(core, "Local", 10);
            WriteAssembly(Path.Combine(shared, "Microsoft.NETCore.App", "11.0.1"), "System.Runtime", 11);
            File.WriteAllText(Path.Combine(app, "Example.runtimeconfig.json"), $$"""
                { "runtimeOptions": { "rollForward": "LatestMajor", "frameworks": [
                    { "name": "{{framework}}", "version": "10.0.0" }
                ] } }
                """);
            File.WriteAllText(Path.Combine(parent, framework + ".runtimeconfig.json"), """
                { "runtimeOptions": { "rollForward": "LatestPatch",
                  "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.8" } } }
                """);
            // A cycle in an installed config must not cause another traversal.
            File.WriteAllText(Path.Combine(core, "Microsoft.NETCore.App.runtimeconfig.json"), $$"""
                { "runtimeOptions": { "framework": { "name": "{{framework}}", "version": "10.0.8" } } }
                """);

            var (exitCode, output, error) = TestEnvironment.RunCli(
                env => env.Set("DOTNET_ROOT_X64", install), "-assemblyrefs", Path.Combine(app, "Example.dll"));
            Assert.That(exitCode, Is.Zero, error);
            Assert.That(error, Is.Empty);
            Assert.That(output, Does.Contain("-FrameworkOnly : FrameworkOnly, Version=10.0.0.0"));
            Assert.That(output, Does.Contain("-System.Runtime : System.Runtime, Version=10.0.0.0"));
            Assert.That(output, Does.Contain("-Local : Local, Version=1.0.0.0"));
        }
        finally
        {
            Directory.Delete(install, recursive: true);
        }
    }

    [TestCase("Microsoft.WindowsDesktop.App")]
    [TestCase("Microsoft.AspNetCore.App")]
    public void ResolvesLibrariesOpenedInsideASharedFramework(string framework)
    {
        string install = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string shared = Path.Combine(install, "shared");
        string directory = Path.Combine(shared, framework, "10.0.8");
        try
        {
            WriteAssembly(directory, "Library", 10, "System.Runtime", "Local");
            WriteAssembly(directory, "Local", 1);
            string core = Path.Combine(shared, "Microsoft.NETCore.App", "10.0.16");
            WriteAssembly(core, "System.Runtime", 10);
            WriteAssembly(core, "Local", 10);
            WriteAssembly(Path.Combine(shared, "Microsoft.NETCore.App", "11.0.1"), "System.Runtime", 11);
            File.WriteAllText(Path.Combine(directory, framework + ".runtimeconfig.json"), """
                { "runtimeOptions": { "rollForward": "LatestPatch",
                  "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.8" } } }
                """);

            var (exitCode, output, error) = TestEnvironment.RunCli(
                env => env.Set("DOTNET_ROOT_X64", Path.Combine(install, "other")),
                "-assemblyrefs", Path.Combine(directory.ToLowerInvariant(), "Library.dll"));
            Assert.That(exitCode, Is.Zero, error);
            Assert.That(error, Is.Empty);
            Assert.That(output, Does.Contain("-System.Runtime : System.Runtime, Version=10.0.0.0"));
            Assert.That(output, Does.Contain("-Local : Local, Version=1.0.0.0"));
        }
        finally
        {
            Directory.Delete(install, recursive: true);
        }
    }

    [TestCase("Disable", "10.0.0", 0)]
    [TestCase("LatestPatch", "10.0.0", 10)]
    [TestCase("Minor", "10.0.17", 0)]
    [TestCase("Major", "10.0.17", 11)]
    [TestCase("LatestMajor", "10.0.0", 11)]
    public void HonorsRollForwardForEachSharedFramework(string policy, string requested, int expectedMajor)
    {
        string install = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string app = Directory.CreateDirectory(Path.Combine(install, "app")).FullName;
        try
        {
            string shared = Path.Combine(install, "shared");
            WriteAssembly(Path.Combine(shared, "Microsoft.NETCore.App", "10.0.16"), "CoreOnly", 10);
            WriteAssembly(Path.Combine(shared, "Microsoft.NETCore.App", "11.0.1"), "CoreOnly", 11);
            string desktop = Path.Combine(shared, "Microsoft.WindowsDesktop.App", "10.0.5");
            WriteAssembly(desktop, "DesktopOnly", 10);
            File.WriteAllText(Path.Combine(desktop, "Microsoft.WindowsDesktop.App.runtimeconfig.json"), """
                { "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.5" } } }
                """);
            WriteAssembly(app, "Example", 10, "CoreOnly", "DesktopOnly");
            File.WriteAllText(Path.Combine(app, "Example.runtimeconfig.json"), $$"""
                { "runtimeOptions": { "rollForward": "{{policy}}", "frameworks": [
                    { "name": "Microsoft.WindowsDesktop.App", "version": "10.0.0", "rollForward": "LatestPatch" },
                    { "name": "Microsoft.NETCore.App", "version": "{{requested}}" }
                ] } }
                """);

            var (exitCode, output, error) = TestEnvironment.RunCli(
                env => env.Set("DOTNET_ROOT_X64", install), "-assemblyrefs", Path.Combine(app, "Example.dll"));
            Assert.That(exitCode, Is.Zero, error);
            Assert.That(output, Does.Contain("-DesktopOnly : DesktopOnly, Version=10.0.0.0"));
            Assert.That(output, Does.Contain(expectedMajor == 0
                ? "-CoreOnly" + Environment.NewLine
                : $"-CoreOnly : CoreOnly, Version={expectedMajor}.0.0.0"));
        }
        finally
        {
            Directory.Delete(install, recursive: true);
        }
    }

    private static void WriteDepsFile(string directory, string application, string asset)
    {
        File.WriteAllText(Path.Combine(directory, application + ".deps.json"), $$"""
            {
              "runtimeTarget": { "name": ".NETCoreApp,Version=v10.0" },
              "targets": {
                ".NETCoreApp,Version=v10.0": { "Package/1.0": { "runtime": { "{{asset}}": {} } } },
                "OtherTarget": { "Package/1.0": { "runtime": { "Library.dll": {} } } }
              }
            }
            """);
    }

    private static void WriteAssembly(string directory, string name, int major, params string[] references)
    {
        Directory.CreateDirectory(directory);
        ManagedTestImage.Write(Path.Combine(directory, name + ".dll"), Machine.Amd64, major: major, references: references);
    }

    [Test]
    public void ListsMscorlibQCallOnlyInMetadata()
    {
        string mscorlib = Path.Combine(FrameworkRuntimeDirectory("Framework64"), "mscorlib.dll");
        string clr = Path.Combine(Path.GetDirectoryName(mscorlib), "clr.dll");

        Assert.That(RunSuccessfully("-modulerefs", mscorlib), Does.Contain("-QCall"));
        string output = RunSuccessfully("-modules", "-depth", "1", mscorlib);
        Assert.That(output, Does.Contain($"clr.dll : {clr}").IgnoreCase);
        Assert.That(output, Does.Not.Contain("QCall"));
    }

    private static string FrameworkRuntimeDirectory(string framework)
    {
        string runtime = TestEnvironment.FrameworkDirectory(framework);
        if (framework == "FrameworkArm64" && !Directory.Exists(runtime))
            Assert.Ignore("The ARM64 .NET Framework runtime is not installed.");
        return runtime;
    }

    [TestCase(Machine.I386, "Framework")]
    [TestCase(Machine.Amd64, "Framework64")]
    public void UsesClr2ForLegacyFrameworkAssembliesAndNativeHelpers(Machine machine, string framework)
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string path = Path.Combine(directory, "Legacy.dll");
            ManagedTestImage.Write(path, machine, major: 2, references: ["mscorlib", "System"],
                imports: ["mscorwks.dll", "fusion.dll"]);
            string runtime = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "Microsoft.NET", framework, "v2.0.50727");
            string references = RunSuccessfully("-assemblyrefs", path);
            foreach (var name in new[] { "mscorlib", "System" })
            {
                if (File.Exists(Path.Combine(runtime, name + ".dll")))
                    Assert.That(references, Does.Contain($"-{name} : {name}, Version=2.0.0.0"));
                else
                    Assert.That(references, Does.Contain($"-{name}{Environment.NewLine}"));
            }

            string modules = RunSuccessfully("-modules", "-depth", "1", path);
            foreach (var name in new[] { "mscorwks.dll", "fusion.dll" })
            {
                if (File.Exists(Path.Combine(runtime, name)))
                    Assert.That(modules, Does.Contain($@"[ClrRuntime] {name} : {runtime}\{name}").IgnoreCase);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void ResolvesBothVersionsOfTheSameStrongNamedFrameworkAssembly()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string path = Path.Combine(windows, "Microsoft.NET", "Framework", "v3.5", "Microsoft.Data.Entity.Build.Tasks.dll");
        if (!File.Exists(path))
            Assert.Ignore(".NET Framework 3.5 is not installed.");

        string output = RunSuccessfully("-assemblyrefs", path);
        foreach (string version in new[] { "2.0.0.0", "3.5.0.0" })
            Assert.That(output, Does.Contain($"-Microsoft.Build.Framework : Microsoft.Build.Framework, Version={version},"));
    }

    [Test]
    public void RuntimeConfigTakesPrecedenceOverClr2References()
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string path = Path.Combine(directory, "Configured.dll");
            ManagedTestImage.Write(path, Machine.Amd64, major: 2, references: ["mscorlib"], imports: ["mscorwks.dll"]);
            File.WriteAllText(Path.ChangeExtension(path, ".runtimeconfig.json"), """
                { "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": "999.0.0" } } }
                """);
            Assert.That(RunSuccessfully("-assemblyrefs", path), Does.Not.Contain("-mscorlib :"));
            Assert.That(RunSuccessfully("-modules", "-depth", "1", path), Does.Not.Contain("[ClrRuntime] mscorwks.dll"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestCase(Machine.Arm64, "FrameworkArm64")]
    [TestCase(Machine.Amd64, "Framework64")]
    [TestCase(Machine.I386, "Framework")]
    public void ResolvesMscorlibImportsFromTargetRuntime(Machine architecture, string framework)
    {
        string expected = Path.Combine(FrameworkRuntimeDirectory(framework), "clr.dll");
        string host = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll");
        try
        {
            // Resolve imports for the target even when given the opposite-bitness mscorlib.
            WriteModule(host, architecture, Path.Combine(FrameworkRuntimeDirectory("Framework64"), "mscorlib.dll"));

            string output = RunSuccessfully("-modules", "-depth", "2", host);
            Assert.That(output, Does.Contain($"clr.dll : {expected}").IgnoreCase);
            Assert.That(output, Does.Not.Contain("QCall"));
        }
        finally
        {
            File.Delete(host);
        }
    }

    [Test]
    public void CoreClrInternalCallsStayInMetadataOnly()
    {
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string path = Path.Combine(directory, "System.Private.CoreLib.dll");
            WriteModule(path, "QCall", "System.Globalization.Native", "kernel32.dll");

            string metadata = RunSuccessfully("-modulerefs", path);
            Assert.That(metadata, Does.Contain("QCall").And.Contain("System.Globalization.Native"));

            string modules = RunSuccessfully("-modules", "-depth", "1", path);
            Assert.That(modules, Does.Not.Contain("QCall").And.Not.Contain("System.Globalization.Native"));
            Assert.That(modules, Does.Contain("kernel32.dll").IgnoreCase);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestCase("QCall")]
    [TestCase("System.Globalization.Native")]
    public void ResolvesRuntimeNamesAsFilesOutsideCoreLibraries(string name)
    {
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string host = Path.Combine(directory, "Plugin.dll");
            string library = Path.Combine(directory, name + ".dll");
            WriteModule(host, name);
            WriteModule(library);

            string output = RunSuccessfully("-modules", "-depth", "1", host);
            Assert.That(output, Does.Contain($"[ApplicationDirectory] {name} : {library}").IgnoreCase);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void PrintsExportsAsJson()
    {
        string output = RunSuccessfully("-json", "-exports", TestEnvironment.TestDataPath("DevicePairingFolder.dll"));

        var exports = JObject.Parse(output)["Exports"];
        Assert.That(exports.Values<string>("Name"), Is.EquivalentTo(new[] { "DllCanUnloadNow", "DllGetClassObject" }));
    }

    [Test]
    public void ResolvesTheSameApiSetForTheRootAndItsNativeDependency()
    {
        const string contract = "api-ms-win-core-processthreads-l1-1-0.dll";
        string path = TestEnvironment.TestDataPath("changepk.exe");
        var chain = JObject.Parse(RunSuccessfully("-json", "-chain", "-depth", "2", path));
        var direct = chain["Root"]["Dependencies"];
        var kernel32 = direct.Single(item => item.Value<string>("ModuleName") == "KERNEL32.dll");

        static string Host(JToken imports) => Path.GetFileName(imports.Single(item =>
            item.Value<string>("ModuleName") == contract).Value<string>("Filepath"));

        Assert.That(Host(direct), Is.EqualTo("kernel32.dll").IgnoreCase);
        Assert.That(Host(kernel32["Dependencies"]), Is.EqualTo("kernelbase.dll").IgnoreCase);
    }

    [Test]
    public void PrintsOnlyDirectImportsAtDepthOne()
    {
        string output = RunSuccessfully("-chain", "-depth", "1", TestEnvironment.TestDataPath("changepk.exe"));

        Assert.That(output, Does.Contain("changepk.exe (ROOT)"));
        Assert.That(output, Does.Contain("KERNEL32.dll ("));
        Assert.That(output, Does.Not.Contain("|  |  "), "Second-level dependency rows");
    }

    [Test]
    public void PrintsTransitiveImportsAtDepthTwo()
    {
        string output = RunSuccessfully("-json", "-chain", "-d", "2", TestEnvironment.TestDataPath("changepk.exe"));

        var chain = JObject.Parse(output);
        Assert.That(chain.Value<int>("MaxRecursion"), Is.EqualTo(2));
        Assert.That(chain.SelectTokens("Root.Dependencies[*].Dependencies[*].ModuleName"), Is.Not.Empty);
    }

    private static void WriteModule(string path, params string[] imports) =>
        WriteModule(path, Machine.Amd64, imports);

    private static void WriteModule(string path, Machine architecture, params string[] imports) =>
        ManagedTestImage.Write(path, architecture, imports: imports);

    [Test]
    public void FollowsStandaloneNetmoduleAndKeepsItsImports()
    {
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string part = Path.Combine(directory, "Part.netmodule");
            ManagedTestImage.Write(part, imports: ["user32.dll"], netmodule: true);
            string host = Path.Combine(directory, "Host.dll");
            WriteModule(host, Machine.I386, "Part.netmodule");

            Assert.That(RunSuccessfully("-modulerefs", part), Does.Contain("user32.dll"));
            var tree = JObject.Parse(RunSuccessfully("-json", "-chain", "-depth", "2", host));
            var partNode = tree["Root"]["Dependencies"].Single(d => d.Value<string>("ModuleName") == "Part.netmodule");
            var imports = partNode["Dependencies"];
            Assert.That(imports.Values<string>("ModuleName"), Does.Contain("user32.dll").IgnoreCase);
            var mscoree = imports.Single(d => d.Value<string>("ModuleName") == "mscoree.dll");
            Assert.That(mscoree.Value<int>("SearchStrategy"), Is.EqualTo((int)ModuleSearchStrategy.System32Folder));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void AnyCpuExecutableAcceptsOnlyArchitectureNeutralI386Netmodules()
    {
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string path = Path.Combine(directory, "Host.exe");
            ManagedTestImage.Write(Path.Combine(directory, "Part.netmodule"), netmodule: true);
            ManagedTestImage.Write(Path.Combine(directory, "X86.netmodule"),
                flags: CorFlags.ILOnly | CorFlags.Requires32Bit, netmodule: true);
            ManagedTestImage.Write(path, imports: ["Part.netmodule", "X86.netmodule"]);

            var output = RunSuccessfully("-modules", "-depth", "1", path);
            Assert.That(output, Does.Contain("[ApplicationDirectory] Part.netmodule"));
            Assert.That(output, Does.Contain("[NOT_FOUND] X86.netmodule"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void ManagedImportsPreferLiteralNamesAndOnlyAppendDllWhenEligible()
    {
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string host = Path.Combine(directory, "Host.dll");
            string absolute = Path.Combine(directory, "Absolute.Native");
            string extensionless = Path.Combine(directory, "Absolute");
            WriteModule(host, "Helper.Native", "Exact.Native", "Missing.DLL", "Missing.EXE", absolute, extensionless);
            WriteModule(extensionless + ".dll");
            foreach (string file in new[] { "Helper.Native.dll", "Exact.Native", "Exact.Native.dll",
                "Missing.DLL.dll", "Missing.EXE.dll", "Absolute.Native.dll" })
                WriteModule(Path.Combine(directory, file));

            var tree = JObject.Parse(RunSuccessfully("-json", "-chain", "-depth", "1", host));
            var paths = tree["Root"]["Dependencies"].ToDictionary(
                d => d.Value<string>("ModuleName"), d => d.Value<string>("Filepath"));
            Assert.That(paths["Helper.Native"], Is.EqualTo(Path.Combine(directory, "Helper.Native.dll")));
            Assert.That(paths["Exact.Native"], Is.EqualTo(Path.Combine(directory, "Exact.Native")));
            Assert.That(paths["Missing.DLL"], Is.Null);
            Assert.That(paths["Missing.EXE"], Is.Null);
            Assert.That(paths[absolute], Is.Null);
            Assert.That(paths[extensionless], Is.EqualTo(extensionless + ".dll"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestCase(Machine.I386, Environment.SpecialFolder.SystemX86)]
    [TestCase(Machine.Amd64, Environment.SpecialFolder.System)]
    public void ResolvesManifestLoadFromUsingTargetSystemDirectory(Machine architecture, Environment.SpecialFolder system)
    {
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string host = Path.Combine(directory, "Host.dll");
            WriteModule(host, architecture, "version.dll", "user32.dll", "Other.dll", "Alias.dll");
            WriteModule(Path.Combine(directory, "Actual.dll"), architecture);
            File.WriteAllText(host + ".manifest", """
                <assembly xmlns="urn:schemas-microsoft-com:asm.v1" xmlns:asmv3="urn:schemas-microsoft-com:asm.v3" manifestVersion="1.0">
                    <file name="version.dll" loadFrom="%SystemRoot%\system32\" />
                    <file name="user32.dll" loadFrom="%SystemRoot%\system32" />
                    <asmv3:file name="Other.dll" loadFrom="%SystemRoot%\System32\kernel32.dll" />
                    <file name="Alias.dll" loadFrom="Actual.dll" />
                </assembly>
                """);

            string output = RunSuccessfully("-modules", "-depth", "1", host);
            string folder = Environment.GetFolderPath(system);
            Assert.That(output, Does.Contain($@"[SxS] version.dll : {folder}\version.dll").IgnoreCase);
            Assert.That(output, Does.Contain("[NOT_FOUND] user32.dll").IgnoreCase);
            Assert.That(output, Does.Contain($@"[SxS] Other.dll : {folder}\kernel32.dll").IgnoreCase);
            Assert.That(output, Does.Contain($@"[SxS] Alias.dll : {directory}\Actual.dll").IgnoreCase);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void Arm64RejectsX64KnownDllsIncludingApiSetHosts()
    {
        if (RuntimeInformation.OSArchitecture != Architecture.X64)
            Assert.Ignore("This test needs x64 system DLLs.");

        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            const string contract = "api-ms-win-core-rtlsupport-l1-1-0.dll";
            string path = Path.Combine(directory, "Arm64.dll");
            WriteModule(path, Machine.Arm64, "kernel32.dll", contract, "Helper.dll");
            WriteModule(Path.Combine(directory, "Helper.dll"), Machine.Arm64);
            // A mismatched KnownDLL still takes precedence over an application-local file.
            WriteModule(Path.Combine(directory, "kernel32.dll"), Machine.Arm64);

            string modules = RunSuccessfully("-modules", "-depth", "1", path);
            Assert.That(modules, Does.Contain("[ArchitectureMismatch] kernel32.dll"));
            Assert.That(modules, Does.Contain($"[ArchitectureMismatch] {contract}"));
            Assert.That(modules, Does.Contain($@"[ApplicationDirectory] Helper.dll : {directory}\Helper.dll"));
            var chain = JObject.Parse(RunSuccessfully("-json", "-chain", path));
            foreach (var name in new[] { "kernel32.dll", contract })
            {
                var import = chain["Root"]["Dependencies"].Single(d => d.Value<string>("ModuleName") == name);
                Assert.That(import.Value<string>("Filepath"), Is.Null);
                Assert.That(import["Dependencies"], Is.Empty);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void ReportsInvalidLoadFromAndKeepsOtherRedirects()
    {
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string host = Path.Combine(directory, "Host.dll");
            WriteModule(host, "Before.dll", "A.dll", "After.dll", "Local.dll");
            WriteModule(Path.Combine(directory, "Actual.dll"));
            WriteModule(Path.Combine(directory, "A.dll")); // A bad redirect must still block normal DLL search.
            WriteModule(Path.Combine(directory, "Local.dll"));

            // The directory fits the Windows path limit until the DLL name is appended.
            string longDirectory = @"C:\" + string.Concat(Enumerable.Repeat(@"a\", 16381));
            File.WriteAllText(host + ".manifest", $"""
                <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                    <file name="Before.dll" loadFrom="Actual.dll" />
                    <file name="A.dll" loadFrom="bad|dir\A.dll" />
                    <file name="B.dll" loadFrom="bad:dir\B.dll" />
                    <file name="Long.dll" loadFrom="{longDirectory}" />
                    <file name="After.dll" loadFrom="Actual.dll" />
                </assembly>
                """);

            string output = RunSuccessfully("-modules", "-depth", "1", host);
            Assert.That(output, Does.Contain($@"[SxS] Before.dll : {directory}\Actual.dll"));
            Assert.That(output, Does.Contain("[NOT_FOUND] A.dll"));
            Assert.That(output, Does.Contain($@"[SxS] After.dll : {directory}\Actual.dll"));
            Assert.That(output, Does.Contain($@"[ApplicationDirectory] Local.dll : {directory}\Local.dll"));

            string entries = RunSuccessfully("-sxsentries", host);
            Assert.That(entries, Does.Contain("[x] A.dll : file ???"));
            Assert.That(entries, Does.Contain("[x] B.dll : file ???"));
            Assert.That(entries, Does.Contain("[x] Long.dll : file ???"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void ReportsMissingApiSetHostAndContinuesWithOtherImports()
    {
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            const string contract = "api-ms-win-core-rtlsupport-l1-1-0.dll";
            string path = Path.Combine(directory, "Plugin.dll");
            WriteModule(path, contract, "user32.dll");
            // Redirect the contract's host to a missing file independently of the installed Windows components.
            File.WriteAllText(path + ".manifest", """
                <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                    <file name="ntdll.dll" />
                </assembly>
                """);

            string output = RunSuccessfully("-modules", "-depth", "1", path);

            Assert.That(output, Does.Contain($"[NOT_FOUND] {contract}"));
            Assert.That(output, Does.Contain($"user32.dll : {Path.Combine(Environment.SystemDirectory, "user32.dll")}").IgnoreCase);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void ExpandsSharedModuleOnShortestPathRegardlessOfImportOrder()
    {
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string root = Path.Combine(directory, "Root.dll");
            WriteModule(Path.Combine(directory, "Long.dll"), "Middle.dll");
            WriteModule(Path.Combine(directory, "Middle.dll"), "SHARED.DLL");
            WriteModule(Path.Combine(directory, "Short.dll"), "Shared.dll");
            WriteModule(Path.Combine(directory, "Shared.dll"), "MissingLeaf.dll");

            WriteModule(root, "Long.dll", "Short.dll");
            Assert.That(RunSuccessfully("-modules", "-depth", "3", root), Does.Contain("[NOT_FOUND] MissingLeaf.dll"));
            var chain = JObject.Parse(RunSuccessfully("-json", "-chain", "-depth", "3", root));
            Assert.That(chain.SelectToken("Root.Dependencies[0].Dependencies[0].Dependencies[0].Dependencies"), Is.Empty);
            Assert.That(chain.SelectToken("Root.Dependencies[1].Dependencies[0].Dependencies[0].ModuleName")?.Value<string>(),
                Is.EqualTo("MissingLeaf.dll"));

            WriteModule(root, "Short.dll", "Long.dll");
            Assert.That(RunSuccessfully("-modules", "-depth", "3", root), Does.Contain("[NOT_FOUND] MissingLeaf.dll"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void RelativeSelfImportIsALeaf()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll");
        try
        {
            WriteModule(path, @".\" + Path.GetFileName(path));
            var chain = JObject.Parse(RunSuccessfully("-json", "-chain", "-depth", "3", path));
            var self = chain["Root"]["Dependencies"].Single();
            Assert.That(self.Value<string>("Filepath"), Is.EqualTo(path).IgnoreCase);
            Assert.That(self["Dependencies"], Is.Empty);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void SharedReferencesAndCyclesStayWithinChainDepth()
    {
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string root = Path.Combine(directory, "Root.dll");
            WriteModule(root, "Middle.dll", "Shared.dll");
            WriteModule(Path.Combine(directory, "Middle.dll"), "SHARED.DLL");
            WriteModule(Path.Combine(directory, "Shared.dll"), "ROOT.DLL", "MissingLeaf.dll");

            string output = RunSuccessfully("-chain", "-depth", "2", root);
            Assert.That(output, Does.Contain("MissingLeaf.dll (NOT_FOUND)"));
            Assert.That(output, Does.Not.Contain("|  |  |  "));

            var chain = JObject.Parse(RunSuccessfully("-json", "-chain", "-depth", "2", root));
            Assert.That(chain.SelectTokens("Root.Dependencies[*].Dependencies[*].Dependencies[*]"), Is.Empty);
            Assert.That(chain.SelectTokens("Root.Dependencies[1].Dependencies[*].ModuleName").Values<string>(),
                Is.EquivalentTo(new[] { "Root.dll", "MissingLeaf.dll" }).IgnoreCase);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestCase(false, false, "Example")]
    [TestCase(true, false, "Example")]
    [TestCase(false, true, "Example")]
    [TestCase(false, false, "Host")]
    [TestCase(true, false, "Host")]
    public void UsesAppHostArchitectureUnlessTheAssemblyRequires32Bit(bool x86Host, bool requires32Bit, string host)
    {
        string install = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string app = Directory.CreateDirectory(Path.Combine(install, "app")).FullName;
        try
        {
            string path = Path.Combine(app, "Example.dll");
            string launcher = x86Host
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "cmd.exe")
                : TestEnvironment.TestDataPath("changepk.exe");
            File.Copy(launcher, Path.Combine(app, host + ".exe"));
            var flags = CorFlags.ILOnly;
            if (requires32Bit)
                flags |= CorFlags.Requires32Bit;
            ManagedTestImage.Write(path, flags: flags, major: 10, references: ["RuntimeOnly"],
                imports: ["user32.dll", "version.dll"]);
            if (host != "Example")
                WriteDepsFile(app, host, "Example.dll");
            File.WriteAllText(Path.Combine(app, host + ".runtimeconfig.json"), """
                { "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" } } }
                """);
            File.WriteAllText(path + ".manifest", """
                <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                    <file name="version.dll" loadFrom="%SystemRoot%\system32\" />
                </assembly>
                """);
            bool x86 = x86Host || requires32Bit;
            string system = Environment.GetFolderPath(x86 ? Environment.SpecialFolder.SystemX86 : Environment.SpecialFolder.System);
            string modules = RunSuccessfully("-modules", "-depth", "1", path);
            Assert.That(modules, Does.Contain($@"user32.dll : {system}\user32.dll").IgnoreCase);
            Assert.That(modules, Does.Contain($@"mscoree.dll : {system}\mscoree.dll").IgnoreCase);
            Assert.That(modules, Does.Contain($@"[SxS] version.dll : {system}\version.dll").IgnoreCase);

            WriteAssembly(Path.Combine(install, "shared", "Microsoft.NETCore.App", "10.0.16"), "RuntimeOnly", 10);
            var (exitCode, output, error) = TestEnvironment.RunCli(
                env => env.Set(x86 ? "DOTNET_ROOT_X86" : "DOTNET_ROOT_X64", install), "-assemblyrefs", path);
            Assert.That(exitCode, Is.Zero, error);
            Assert.That(error, Is.Empty);
            Assert.That(output, Does.Contain("-RuntimeOnly : RuntimeOnly, Version=10.0.0.0"));
        }
        finally
        {
            Directory.Delete(install, recursive: true);
        }
    }

    [TestCase(CorFlags.ILOnly, Environment.SpecialFolder.System)]
    [TestCase(CorFlags.ILOnly | CorFlags.Requires32Bit, Environment.SpecialFolder.SystemX86)]
    [TestCase(CorFlags.ILOnly | CorFlags.Prefers32Bit, Environment.SpecialFolder.SystemX86)]
    [TestCase(CorFlags.ILOnly | CorFlags.Requires32Bit | CorFlags.Prefers32Bit, Environment.SpecialFolder.SystemX86)]
    public void ResolvesManagedExecutablesWithoutRuntimeConfig(CorFlags flags, Environment.SpecialFolder system)
    {
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string path = Path.Combine(directory, "Example.exe");
            ManagedTestImage.Write(path, flags: flags, imports: ["user32.dll", "Helper.dll"]);
            string helper = Path.Combine(directory, "Helper.dll");
            WriteModule(helper, system == Environment.SpecialFolder.SystemX86 ? Machine.I386 :
                RuntimeInformation.OSArchitecture == Architecture.Arm64 ? Machine.Arm64 : Machine.Amd64);

            string output = RunSuccessfully("-modules", "-depth", "1", path);
            Assert.That(output, Does.Contain($@"user32.dll : {Environment.GetFolderPath(system)}\user32.dll").IgnoreCase);
            Assert.That(output, Does.Contain($"[ApplicationDirectory] Helper.dll : {helper}").IgnoreCase);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void AnyCpuImportsUseHostArchitectureAndDeclaringAssemblyDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string pluginDirectory = Path.Combine(directory, "plugin");
        Directory.CreateDirectory(pluginDirectory);
        try
        {
            string hostPath = Path.Combine(directory, "Host.exe");
            string pluginPath = Path.Combine(pluginDirectory, "Plugin.dll");
            string nativePath = Path.Combine(pluginDirectory, "PluginNative.dll");
            string applicationPath = Path.Combine(directory, "winmm.dll");
            File.Copy(TestEnvironment.TestDataPath("DevicePairingFolder.dll"), nativePath);
            File.Copy(nativePath, Path.Combine(directory, "PluginNative.dll"));
            File.Copy(nativePath, applicationPath);

            ManagedTestImage.Write(pluginPath, imports: ["user32.dll", "PluginNative.dll", "winmm.dll"]);

            // Use an absolute reference so the CLI visits the AnyCPU plugin in its own directory.
            WriteModule(hostPath, pluginPath);

            string output = RunSuccessfully("-modules", "-depth", "2", hostPath);
            string user32 = Path.Combine(Environment.SystemDirectory, "user32.dll");
            Assert.That(output, Does.Contain($"user32.dll : {user32}").IgnoreCase);
            Assert.That(output, Does.Contain($"PluginNative.dll : {nativePath}").IgnoreCase);
            Assert.That(output, Does.Contain($"[ApplicationDirectory] winmm.dll : {applicationPath}").IgnoreCase);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestCase("FrameworkArm64")]
    [TestCase("Framework64")]
    [TestCase("Framework")]
    public void ResolvesPerfCounterBesideSystemDllWhenOpenedDirectly(string framework)
    {
        string runtime = FrameworkRuntimeDirectory(framework);
        string output = RunSuccessfully("-modules", "-depth", "1", Path.Combine(runtime, "System.dll"));
        Assert.That(output, Does.Contain($@"perfcounter.dll : {runtime}\perfcounter.dll").IgnoreCase);
    }

    [TestCase("GAC_64", "Framework64")]
    [TestCase("GAC_32", "Framework")]
    public void ResolvesGacPresentationCoreHelpersFromWpfDirectory(string gac, string framework)
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET");
        string assembly = Path.Combine(root, "assembly", gac, "PresentationCore",
            "v4.0_4.0.0.0__31bf3856ad364e35", "PresentationCore.dll");
        string wpf = Path.Combine(FrameworkRuntimeDirectory(framework), "WPF");

        string output = RunSuccessfully("-modules", "-depth", "1", assembly);
        foreach (string helper in new[] { "PresentationNative_v0400.dll", "wpfgfx_v0400.dll" })
            Assert.That(output, Does.Contain($@"[ClrRuntime] {helper} : {wpf}\{helper}").IgnoreCase);
    }

    [TestCase(Machine.Arm64, "FrameworkArm64")]
    [TestCase(Machine.Amd64, "Framework64")]
    [TestCase(Machine.I386, "Framework")]
    public void ResolvesSystemPerfCounterFromTargetRuntime(Machine architecture, string framework)
    {
        string expected = Path.Combine(FrameworkRuntimeDirectory(framework), "PerfCounter.dll");
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string host = Path.Combine(directory, "Host.dll");
            string local = Path.Combine(directory, "PerfCounter.dll");
            WriteModule(local, architecture);
            string system = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "Microsoft.NET", "assembly", "GAC_MSIL", "System", "v4.0_4.0.0.0__b77a5c561934e089", "System.dll");
            WriteModule(host, architecture, "perfcounter.dll", system);

            string output = RunSuccessfully("-modules", "-depth", "2", host);
            Assert.That(output, Does.Contain($"[ApplicationDirectory] perfcounter.dll : {local}").IgnoreCase);
            Assert.That(output, Does.Contain($"[ClrRuntime] perfcounter.dll : {expected}").IgnoreCase);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void MergesCaseVariantsOfResolvedAndMissingModules()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll");
        try
        {
            ManagedTestImage.Write(path, imports: ["KERNEL32.dll", "kernel32.DLL", "MissingExample.dll", "missingexample.DLL"]);

            var chain = JObject.Parse(RunSuccessfully("-json", "-chain", "-depth", "1", path));
            foreach (string collection in new[] { "GetModules.*.ModuleName", "Root.Dependencies[*].ModuleName" })
            {
                var names = chain.SelectTokens(collection).Values<string>();
                Assert.That(names, Does.Contain("KERNEL32.dll"));
                Assert.That(names, Does.Contain("MissingExample.dll"));
                Assert.That(names, Is.Unique.IgnoreCase);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void LegacyCacheSwitchDoesNotChangeModuleListing()
    {
        string executable = TestEnvironment.TestDataPath("changepk.exe");
        string kernel32 = Path.Combine(Environment.SystemDirectory, "kernel32.dll");
        string output = RunSuccessfully("-cache", "-modules", "-depth", "1", executable);

        Assert.That(output, Is.EqualTo(RunSuccessfully("-modules", "-depth", "1", executable)));
        Assert.That(output, Does.Contain($"[ROOT] changepk.exe : {executable}"));
        Assert.That(output, Does.Contain($"KERNEL32.dll : {kernel32}").IgnoreCase);
    }

    [Test]
    public void ListsNativeSystemModuleWithoutOpeningItsWow64Counterpart()
    {
        // On 64-bit Windows this file is in System32 and has no SysWOW64 counterpart.
        string path = Path.Combine(Environment.SystemDirectory, "apisetschema.dll");
        string output = RunSuccessfully("-modules", "-depth", "1", path);

        Assert.That(output, Does.Contain($"[ROOT] apisetschema.dll : {path}").IgnoreCase);
    }

    [Test]
    public void ResolvesModulesAtDepthTwo()
    {
        string output = RunSuccessfully("-modules", "-depth", "2", TestEnvironment.TestDataPath("changepk.exe"));

        string ntdll = Path.Combine(Environment.SystemDirectory, "ntdll.dll");
        Assert.That(output, Does.Contain($"[ApiSetSchema] api-ms-win-core-rtlsupport-l1-1-0.dll : {ntdll}").IgnoreCase);
        Assert.That(output, Does.Contain($"ntdll.dll : {ntdll}").IgnoreCase);
        Assert.That(output, Does.Not.Contain("[NOT_FOUND]"));
        Assert.That(output, Does.Not.Match(@"(?m) :[ \t]*\r?$"), "Module with an empty path");
    }

    [Test]
    public void ReportsUnsupportedJsonModuleListing()
    {
        var (_, output, error) = TestEnvironment.RunCli("-json", "-modules", TestEnvironment.TestDataPath("apisetschema.v6.dll"));

        Assert.That(error, Does.Contain("Json output is not currently supported").IgnoreCase);
        Assert.That(output, Is.Empty);
    }

    [TestCase("changepk.exe", "<requestedExecutionLevel level=\"requireAdministrator\" />")]
    [TestCase("SystemSettings.exe", "<assembly xmlns=\"urn:schemas-microsoft-com:asm.v1\" xmlns:asmv3=\"urn:schemas-microsoft-com:asm.v3\" manifestVersion=\"1.0\">")]
    [TestCase("DevicePairingFolder.dll", "<assemblyIdentity name=\"Microsoft.Windows.Shell.DevicePairingFolder\" processorArchitecture=\"amd64\"")]
    public void PrintsEmbeddedManifest(string fileName, string expectedManifest)
    {
        var (exitCode, standardOutput, standardError) = TestEnvironment.RunCli("-manifest", TestEnvironment.TestDataPath(fileName));

        Assert.That(standardOutput, Does.Contain(expectedManifest).IgnoreCase);
        Assert.That(standardOutput, Does.Not.Contain("System.Xml.XmlException"));
    }

    [Test]
    public void PrintsCorrectNamespacesForUndeclaredAssemblyV3Prefix()
    {
        var (exitCode, output, error) = TestEnvironment.RunCli("-manifest", TestEnvironment.TestDataPath("changepk.exe"));
        Assert.That(exitCode, Is.Zero, error);
        Assert.That(output, Does.Contain("xmlns:asmv3=\"urn:schemas-microsoft-com:asm.v3\""));
        Assert.That(output, Does.Contain("<asmv3:application>"));
        Assert.That(output, Does.Contain("<asmv3:windowsSettings xmlns=\"http://schemas.microsoft.com/SMI/2005/WindowsSettings\">"));
        Assert.That(output, Does.Contain("<dpiAware>true</dpiAware>"));

        using var reader = new StringReader(output);
        reader.ReadLine(); // Skip the filename printed before the manifest.
        Assert.That(() => XElement.Load(reader), Throws.Nothing);
    }
    private static string RunSuccessfully(params string[] arguments)
    {
        var (exitCode, output, error) = TestEnvironment.RunCli(arguments);
        Assert.That(exitCode, Is.Zero, error);
        Assert.That(error, Is.Empty);
        return output;
    }
}
