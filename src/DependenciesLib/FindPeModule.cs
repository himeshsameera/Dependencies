namespace Dependencies;

public enum ModuleSearchStrategy
{
    ROOT = -1,

    SxS = 0,
    ApiSetSchema = 1,
    WellKnownDlls = 2,
    ApplicationDirectory = 3,
    System32Folder = 4,
    WindowsFolder = 5,
    WorkingDirectory = 6,
    Environment = 7,
    AppInitDLL = 8,
    Fullpath = 9,
    ClrAssembly = 10,
    ClrRuntime = 12,
    UserDefined = 0xfe
}

/// <summary>
/// Dll path resolver emulator for the NT Loader.
/// </summary>
public static class FindPe
{
    private const string Clr2Directory = "v2.0.50727";
    private const string Clr4Directory = "v4.0.30319";
    private static readonly Version Clr2 = new(2, 0, 0, 0);
    private static readonly Version Clr4 = new(4, 0, 0, 0);
    private static readonly string Windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static readonly string FrameworkRoot = Path.Combine(Windows, "Microsoft.NET");
    private static readonly Dictionary<string, (string Directory, string Store)> FrameworkDirectories = new()
    {
        ["x86"] = (Path.Combine(FrameworkRoot, "Framework") + Path.DirectorySeparatorChar, "GAC_32"),
        ["amd64"] = (Path.Combine(FrameworkRoot, "Framework64") + Path.DirectorySeparatorChar, "GAC_64"),
        ["arm64"] = (Path.Combine(FrameworkRoot, "FrameworkArm64") + Path.DirectorySeparatorChar, "GAC_ARM64")
    };
    private static readonly string FrameworkGac = Path.Combine(FrameworkRoot, "assembly") + Path.DirectorySeparatorChar;
    private static readonly string LegacyGac = Path.Combine(Windows, "assembly") + Path.DirectorySeparatorChar;

    // Framework and GAC locations can identify a runtime even without an mscorlib reference.
    internal static (string Processor, Version Version) GetInstalledFramework(string path)
    {
        string ChildDirectory(string parent)
        {
            if (!path.StartsWith(parent, StringComparison.OrdinalIgnoreCase))
                return null;
            var end = path.IndexOf(Path.DirectorySeparatorChar, parent.Length);
            return end < 0 ? null : path[parent.Length..end];
        }

        foreach (var (processor, framework) in FrameworkDirectories)
        {
            if (ChildDirectory(framework.Directory) is { } directory)
                return (processor, directory.ToLowerInvariant() switch
                {
                    Clr2Directory or "v3.0" or "v3.5" => Clr2,
                    Clr4Directory => Clr4,
                    _ => null
                });
        }

        var modern = ChildDirectory(FrameworkGac);
        var store = modern ?? ChildDirectory(LegacyGac);
        if (store == null)
            return default;

        var version = modern == null ? Clr2 : Clr4;
        if (store.Equals("GAC_MSIL", StringComparison.OrdinalIgnoreCase) ||
            (modern == null && store.Equals("GAC", StringComparison.OrdinalIgnoreCase)))
            return (null, version);

        foreach (var (processor, framework) in FrameworkDirectories)
        {
            if (store.Equals(framework.Store, StringComparison.OrdinalIgnoreCase))
                return (processor, version);
        }
        return default;
    }

    internal static AssemblySearchPaths GetFrameworkPaths(PeSnapshot image, string processor)
    {
        if (!image.IsClr)
            return null;

        // Framework facades and portable libraries can reference System.Runtime without mscorlib.
        var version = image.GetMscorlibVersion(processor) ?? GetInstalledFramework(image.Filepath).Version;
        if (version == null)
            return null;

        var useClr2 = version.Major == 2;
        var runtime = GetFrameworkDirectory(processor, useClr2);
        string[] directories = [runtime, Path.Combine(runtime, "WPF"), Path.Combine(runtime, "Facades")];
        var store = FrameworkDirectories.GetValueOrDefault(processor).Store;
        if (store == null || version.Major is not (2 or 4))
            return new(directories, processor, version);

        // CLR 4 searches its own GAC before the legacy stores. Only its folders use the v4.0_ prefix.
        List<(string Directory, string Prefix)> gac = [];
        if (!useClr2)
        {
            gac.Add((Path.Combine(FrameworkGac, store), "v4.0_"));
            gac.Add((Path.Combine(FrameworkGac, "GAC_MSIL"), "v4.0_"));
        }
        gac.Add((Path.Combine(LegacyGac, store), ""));
        gac.Add((Path.Combine(LegacyGac, "GAC_MSIL"), ""));
        gac.Add((Path.Combine(LegacyGac, "GAC"), ""));
        return new(directories, processor, version, gac);
    }

    public static string GetTargetProcessor(PeSnapshot root) => GetTargetProcessor(root, null);

    internal static string GetTargetProcessor(PeSnapshot root, DotNetRuntime runtime)
    {
        if (!root.IsAnyCpu)
            return root.Processor;

        return GetInstalledFramework(root.Filepath).Processor
            ?? (runtime ?? new DotNetRuntime()).GetHostProcessor(root)
            ?? root.Processor;
    }

    public static string GetSystemPath(string processor) => processor switch
    {
        "arm" => Path.Combine(Windows, "SysArm32"),
        "x86" => Environment.GetFolderPath(Environment.SpecialFolder.SystemX86),
        _ => Environment.SystemDirectory
    };

    private static string GetFrameworkDirectory(string processorArch, bool useClr2)
    {
        if (!FrameworkDirectories.TryGetValue(processorArch, out var framework))
            framework = FrameworkDirectories["x86"];
        // Framework 2.0, 3.0 and 3.5 share CLR 2. Do not silently substitute CLR 4 if it is absent.
        return Path.Combine(framework.Directory, useClr2 ? Clr2Directory : Clr4Directory);
    }

    public static string GetClrAssemblyPath(string processor, string assemblyPath)
    {
        // A Framework mscorlib can come from the GAC or a different architecture's CLR.
        if (assemblyPath.StartsWith(FrameworkRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(assemblyPath).Equals("mscorlib.dll", StringComparison.OrdinalIgnoreCase))
        {
            var runtime = Path.GetFileName(Path.GetDirectoryName(assemblyPath));
            var useClr2 = runtime.Equals(Clr2Directory, StringComparison.OrdinalIgnoreCase);
            return Path.Combine(GetFrameworkDirectory(processor, useClr2), "mscorlib.dll");
        }

        return assemblyPath;
    }

    public static bool IsExternalModuleReference(string assemblyName, string moduleName)
    {
        // Only the runtime's own core library can use these internal bindings.
        return (assemblyName, moduleName) switch
        {
            (_, null or "") => false,
            ("mscorlib" or "System.Private.CoreLib", "QCall") => false,
            ("System.Private.CoreLib", "System.Globalization.Native") => false,
            _ => true
        };
    }

    internal static string GetFrameworkProbeDirectory(PeSnapshot declaringAssembly, string moduleName, string processorArch,
        DotNetRuntime dotnet)
    {
        if (declaringAssembly == null || Path.GetFileName(moduleName) != moduleName)
            return null;

        // Framework 3.5 assemblies can import these CLR 2 helpers from outside the runtime directory.
        if ((moduleName.Equals("mscorwks.dll", StringComparison.OrdinalIgnoreCase) ||
             moduleName.Equals("fusion.dll", StringComparison.OrdinalIgnoreCase)) &&
            declaringAssembly.GetMscorlibVersion(processorArch)?.Major == 2 &&
            dotnet.GetConfiguration(declaringAssembly).Config == null)
            return GetFrameworkDirectory(processorArch, useClr2: true);

        var path = declaringAssembly.Filepath;
        if (!path.StartsWith(FrameworkGac, StringComparison.OrdinalIgnoreCase) &&
            !path.StartsWith(LegacyGac, StringComparison.OrdinalIgnoreCase))
            return null;

        // mscorlib has no reference to itself. Its GAC store identifies the CLR version.
        if (GetInstalledFramework(path).Version is not { } installedVersion)
            return null;
        var version = declaringAssembly.GetMscorlibVersion(processorArch) ?? installedVersion;

        // Only probe the runtime directory containing the corresponding framework assembly.
        var runtime = GetFrameworkDirectory(processorArch, useClr2: version.Major == 2);
        var assembly = Path.GetFileName(path);
        if (!File.Exists(Path.Combine(runtime, assembly)))
        {
            runtime = Path.Combine(runtime, "WPF");
            if (!File.Exists(Path.Combine(runtime, assembly)))
                return null;
        }

        return runtime;
    }
}
