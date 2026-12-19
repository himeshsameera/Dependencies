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
    ApiSetWithoutHost = 11,
    ClrRuntime = 12,
    ArchitectureMismatch = 13,
    OptionalClrImport = 14,
    UnresolvedTypeForwarder = 15,

    UserDefined = 0xfe,
    NOT_FOUND = 0xff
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
    internal static readonly string FrameworkGac = Path.Combine(FrameworkRoot, "assembly") + Path.DirectorySeparatorChar;
    internal static readonly string LegacyGac = Path.Combine(Windows, "assembly") + Path.DirectorySeparatorChar;

    internal static string GetGacStore(string processor) => FrameworkDirectories.GetValueOrDefault(processor).Store;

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

    public static string GetTargetProcessor(PeSnapshot root)
    {
        if (root.IsAnyCpu)
        {
            try
            {
                var file = new FileInfo(root.Filepath);
                if (GetInstalledFramework(file.FullName).Processor is { } processor)
                    return processor;

                var configs = ManagedAssemblySearch.FindRuntimeConfigs(file, out var install);
                if (configs.Length > 0 || install != null || file.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
                    return ManagedAssemblySearch.GetCommonHostProcessor(file, configs, install) ?? root.Processor;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Fall back to the PE header when the runtime configuration cannot be read.
            }
        }
        return root.Processor;
    }

    public static string GetSystemPath(string processor) => processor switch
    {
        "arm" => Path.Combine(Windows, "SysArm32"),
        "x86" => Environment.GetFolderPath(Environment.SpecialFolder.SystemX86),
        _ => Environment.SystemDirectory
    };

    internal static string GetFrameworkDirectory(string processorArch, bool useClr2)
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

    internal static string GetFrameworkProbeDirectory(PeSnapshot declaringAssembly, string moduleName, string processorArch)
    {
        if (declaringAssembly == null || Path.GetFileName(moduleName) != moduleName)
            return null;

        // Framework 3.5 assemblies can import these CLR 2 helpers from outside the runtime directory.
        if ((moduleName.Equals("mscorwks.dll", StringComparison.OrdinalIgnoreCase) ||
             moduleName.Equals("fusion.dll", StringComparison.OrdinalIgnoreCase)) &&
            declaringAssembly.GetMscorlibVersion(processorArch)?.Major == 2 &&
            ManagedAssemblySearch.FindRuntimeConfigs(new FileInfo(declaringAssembly.Filepath), out _).Length == 0)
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
