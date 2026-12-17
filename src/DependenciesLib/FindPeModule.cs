using System;
using System.IO;
using System.Collections.Generic;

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

    UserDefined = 0xfe,
    NOT_FOUND = 0xff
}

/// <summary>
/// Dll path resolver emulator for the NT Loader.
/// </summary>
public static class FindPe
{
    private static readonly string FrameworkRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET");
    private static readonly Dictionary<string, string> FrameworkDirectories = new()
    {
        ["x86"] = Path.Combine(FrameworkRoot, "Framework") + Path.DirectorySeparatorChar,
        ["amd64"] = Path.Combine(FrameworkRoot, "Framework64") + Path.DirectorySeparatorChar,
        ["arm64"] = Path.Combine(FrameworkRoot, "FrameworkArm64") + Path.DirectorySeparatorChar
    };
    private static readonly string FrameworkGac = Path.Combine(FrameworkRoot, "assembly") + Path.DirectorySeparatorChar;

    public static string GetTargetProcessor(PeSnapshot root)
    {
        if (root.IsAnyCpu)
        {
            try
            {
                var file = new FileInfo(root.Filepath);
                // Windows on ARM shares AnyCPU assemblies across runtimes, each with its own native DLLs.
                foreach (var framework in FrameworkDirectories)
                {
                    if (file.FullName.StartsWith(framework.Value, StringComparison.OrdinalIgnoreCase))
                        return framework.Key;
                }

                string config = ManagedAssemblySearch.FindRuntimeConfig(file, out _);
                if (config != null || file.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
                    return ManagedAssemblySearch.GetHostProcessor(file.FullName, config);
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
        "arm" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysArm32"),
        "x86" => Environment.GetFolderPath(Environment.SpecialFolder.SystemX86),
        _ => Environment.SystemDirectory
    };

    internal static string GetFrameworkDirectory(string processorArch)
    {
        if (!FrameworkDirectories.TryGetValue(processorArch, out string framework))
            framework = FrameworkDirectories["x86"];
        // All .NET Framework 4.x releases use this CLR directory, independent of the analyzer's runtime.
        return Path.Combine(framework, "v4.0.30319");
    }

    public static string GetClrAssemblyPath(string processor, string assemblyPath)
    {
        // A Framework mscorlib can come from the GAC or a different architecture's CLR.
        if (assemblyPath.StartsWith(FrameworkRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(assemblyPath).Equals("mscorlib.dll", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(GetFrameworkDirectory(processor), "mscorlib.dll");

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

    internal static string GetFrameworkProbeDirectory(string declaringAssemblyPath, string moduleName, string processorArch)
    {
        if (!declaringAssemblyPath.StartsWith(FrameworkGac, StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(moduleName) != moduleName)
            return null;

        // Only probe the runtime directory containing the corresponding framework assembly.
        string runtime = GetFrameworkDirectory(processorArch);
        string assembly = Path.GetFileName(declaringAssemblyPath);
        if (!File.Exists(Path.Combine(runtime, assembly)))
        {
            runtime = Path.Combine(runtime, "WPF");
            if (!File.Exists(Path.Combine(runtime, assembly)))
                return null;
        }

        return runtime;
    }
}
