using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Dependencies.ClrPh;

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
};

#region FindPe

/// <summary>
/// Dll path resolver emulator for the NT Loader.
/// </summary>
public class FindPe
{
    private static readonly string FrameworkRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET");
    private static readonly Dictionary<string, string> FrameworkDirectories = new()
    {
        ["x86"] = Path.Combine(FrameworkRoot, "Framework") + Path.DirectorySeparatorChar,
        ["amd64"] = Path.Combine(FrameworkRoot, "Framework64") + Path.DirectorySeparatorChar,
        ["arm64"] = Path.Combine(FrameworkRoot, "FrameworkArm64") + Path.DirectorySeparatorChar
    };
    private static readonly string FrameworkGac = Path.Combine(FrameworkRoot, "assembly") + Path.DirectorySeparatorChar;
    private static readonly ConditionalWeakTable<PE, string> TargetProcessors = new();

    // A cached assembly can outlive changes to its apphost or runtime configuration.
    public static void InvalidateTargetProcessor(PE rootPe) => TargetProcessors.Remove(rootPe);

    // Probe the apphost once per root, without changing the PE machine used to check native candidates.
    public static string GetTargetProcessor(PE rootPe) => TargetProcessors.GetValue(rootPe, static root =>
    {
        if (root.IsWow64Dll() && root.IsClrDll())
        {
            try
            {
                var file = new FileInfo(root.Filepath);
                // Windows on ARM shares AnyCPU assemblies across runtimes, each with its own native DLLs.
                foreach (var framework in FrameworkDirectories)
                {
                    if (file.FullName.StartsWith(framework.Value, StringComparison.OrdinalIgnoreCase))
                        return ManagedAssemblySearch.GetAppProcessor(file.FullName, config: null, frameworkProcessor: framework.Key);
                }

                string config = ManagedAssemblySearch.FindRuntimeConfig(file, out _);
                if (config != null || file.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
                    return ManagedAssemblySearch.GetAppProcessor(file.FullName, config);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
            {
                // Fall back to the PE header when the CLR metadata cannot be read.
            }
        }
        return root.GetProcessor();
    });

    public static string GetSystemPath(PE RootPe) => GetSystemPath(GetTargetProcessor(RootPe));

    private static string GetSystemPath(string processor) => processor switch
    {
        "arm" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysArm32"),
        "x86" => Environment.GetFolderPath(Environment.SpecialFolder.SystemX86),
        _ => Environment.GetFolderPath(Environment.SpecialFolder.System)
    };

    static bool IsFilepathInvalid(string Filepath)
    {
        foreach (char InvalidChar in System.IO.Path.GetInvalidFileNameChars())
        {
            // do not treat these characters as invalid since the are necessary
            // for absolute imports
            // also allow '/' because path env var manages it
            if (InvalidChar == ':' || InvalidChar == '\\' || InvalidChar == '/')
                continue;

            if (Filepath.IndexOf(InvalidChar) != -1)
                return true;
        }

        return false;
    }

    static string FindPeFromPath(string ModuleName, List<string> CandidateFolders, string ProcessorArch,
        bool allowNetmodules = false)
    {
        string PeFilePath = null;

        // Filter out "problematic" search paths before it triggers an exception from Path.Combine
        // see https://github.com/lucasg/Dependencies/issues/49
        var CuratedCandidateFolders = CandidateFolders.Where(
            path => !IsFilepathInvalid(path)
        );


        foreach (var CandidatePath in CuratedCandidateFolders)
        {

            PeFilePath = Path.Combine(CandidatePath, ModuleName);
            PE TestPe = BinaryCache.LoadPe(PeFilePath);
            try
            {
                if (TestPe == null || !TestPe.LoadSuccessful)
                    continue;

                Debug.WriteLine("Attempt to load {0:s} {1:s} {2:s}", PeFilePath, TestPe.GetProcessor(), ProcessorArch);
                if (TestPe.CheckProcessor(ProcessorArch) ||
                    (allowNetmodules && ManagedAssemblySearch.IsAnyCpuNetmodule(TestPe)))
                    return PeFilePath;
            }
            finally
            {
                BinaryCache.ReleasePe(TestPe);
            }
        }

        return null;
    }

    private static string GetFrameworkDirectory(string processorArch)
    {
        if (!FrameworkDirectories.TryGetValue(processorArch, out string framework))
            framework = FrameworkDirectories["x86"];
        return Path.Combine(framework, RuntimeEnvironment.GetSystemVersion());
    }

    public static string GetClrAssemblyPath(PE rootPe, string assemblyPath)
    {
        // Cecil resolves mscorlib against the analyzer's CLR. Use the target's runtime
        // so its native imports (including clr.dll) match the rest of the tree.
        if (string.Equals(assemblyPath, typeof(object).Assembly.Location, StringComparison.OrdinalIgnoreCase))
            return Path.Combine(GetFrameworkDirectory(GetTargetProcessor(rootPe)), "mscorlib.dll");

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

    private static string FindFrameworkModule(string declaringAssemblyPath, string moduleName, string processorArch)
    {
        if (!declaringAssemblyPath.StartsWith(FrameworkGac, StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(moduleName) != moduleName)
            return null;

        // Only probe the runtime directory containing the corresponding framework assembly.
        string runtime = GetFrameworkDirectory(processorArch);
        string assembly = Path.GetFileName(declaringAssemblyPath);
        if (!NativeFile.Exists(Path.Combine(runtime, assembly)))
        {
            runtime = Path.Combine(runtime, "WPF");
            if (!NativeFile.Exists(Path.Combine(runtime, assembly)))
                return null;
        }

        return FindPeFromPath(moduleName, [runtime], processorArch);
    }

    // default search order :
    // https://msdn.microsoft.com/en-us/library/windows/desktop/ms682586(v=vs.85).aspx
    //
    // if (SafeDllSearchMode) {
    //      -1. Sxs manifests
    //      0. KnownDlls list
    //      1. Loaded PE folder
    //      2. C:\Windows\(System32 | SysWow64 )
    //      3. 16-bit system directory   <-- ignored
    //      4. C:\Windows
    //      5. %pwd%
    //      6. AppDatas
    //      }
    public static Tuple<ModuleSearchStrategy, string> FindPeFromDefault(PE RootPe, string ModuleName, SxsEntries SxsCache = null,
        List<string> CustomSearchFolders = null, string WorkingDirectory = null, string declaringAssemblyPath = null)
    {
        SxsCache ??= SxsManifest.GetSxsEntries(RootPe);
        CustomSearchFolders ??= [];
        string applicationDirectory = Path.GetDirectoryName(RootPe.Filepath);
        WorkingDirectory ??= applicationDirectory;

        string ProcessorArch = GetTargetProcessor(RootPe);
        bool Wow64Dll = ProcessorArch == "x86";
        string FoundPePath = null;
        var WindowsSystemFolderPath = GetSystemPath(ProcessorArch);

        // -1. Look in Sxs manifest (copious reversing needed)
        // TODO : find dll search order
        if (SxsCache.Count != 0)
        {
            SxsEntry Entry = SxsCache.Find(SxsItem =>
                string.Equals(SxsItem.Name, ModuleName, StringComparison.OrdinalIgnoreCase)
            );

            if (Entry != null)
            {
                return new Tuple<ModuleSearchStrategy, string>(ModuleSearchStrategy.SxS, Entry.Path);
            }
        }


        // 0. Look in well-known dlls list
        // HKEY_LOCAL_MACHINE\System\CurrentControlSet\Control\Session Manager\KnownDLLs
        // https://blogs.msdn.microsoft.com/larryosterman/2004/07/19/what-are-known-dlls-anyway/
        String KnownDll = Phlib.GetKnownDlls(Wow64Dll).Find(x => string.Equals(x, ModuleName, StringComparison.OrdinalIgnoreCase));
        if (KnownDll != null)
        {
            return new Tuple<ModuleSearchStrategy, string>(
                ModuleSearchStrategy.WellKnownDlls,
                Path.Combine(WindowsSystemFolderPath, KnownDll)
            );
        }


        // 1. P/Invoke probes beside the declaring assembly before the host's application directory.
        List<string> applicationFolders = [applicationDirectory];
        if (declaringAssemblyPath != null)
        {
            FoundPePath = FindFrameworkModule(declaringAssemblyPath, ModuleName, ProcessorArch);
            if (FoundPePath != null)
                return Tuple.Create(ModuleSearchStrategy.ClrRuntime, FoundPePath);

            string declaringDirectory = Path.GetDirectoryName(GetClrAssemblyPath(RootPe, declaringAssemblyPath));
            if (!string.Equals(declaringDirectory, applicationDirectory, StringComparison.OrdinalIgnoreCase))
                applicationFolders.Insert(0, declaringDirectory);
        }

        FoundPePath = FindPeFromPath(ModuleName, applicationFolders, ProcessorArch,
            allowNetmodules: declaringAssemblyPath != null);
        if (FoundPePath != null)
        {
            return new Tuple<ModuleSearchStrategy, string>(
                ModuleSearchStrategy.ApplicationDirectory,
               FoundPePath
            );
        }

        // {2-3-4}. Look in system folders
        FoundPePath = FindPeFromPath(ModuleName, [WindowsSystemFolderPath], ProcessorArch);
        if (FoundPePath != null)
            return Tuple.Create(ModuleSearchStrategy.System32Folder, FoundPePath);

        FoundPePath = FindPeFromPath(ModuleName, [Environment.GetFolderPath(Environment.SpecialFolder.Windows)], ProcessorArch);
        if (FoundPePath != null)
            return Tuple.Create(ModuleSearchStrategy.WindowsFolder, FoundPePath);

        // 5. Look in current directory
        // Ignored for the time being since we can't know from
        // where the exe is run
        // TODO : Add a user supplied path emulating %cwd%
        FoundPePath = FindPeFromPath(ModuleName, new List<string>(new string[] { WorkingDirectory }), ProcessorArch);
        if (FoundPePath != null)
        {
            return new Tuple<ModuleSearchStrategy, string>(
                ModuleSearchStrategy.WorkingDirectory,
               FoundPePath
            );
        }

        // 6. Look in local app data (check for python for exemple)



        // 7. Find in PATH
        string PATH = Environment.GetEnvironmentVariable("PATH");
        var PATHFolders = new List<string>(PATH.Split(';'));

        // Filter out empty paths, since it resolve to the current working directory
        // fix https://github.com/lucasg/Dependencies/issues/51
        PATHFolders = PATHFolders.Where(path => path.Length != 0).ToList();


        FoundPePath = FindPeFromPath(ModuleName, PATHFolders, ProcessorArch);
        if (FoundPePath != null)
        {
            return new Tuple<ModuleSearchStrategy, string>(
                ModuleSearchStrategy.Environment,
               FoundPePath
            );
        }


        // 8. Check if it's an absolute import
        if (ModuleName != "" && (Path.GetFullPath(ModuleName) == ModuleName) && File.Exists(ModuleName))
        {
            return new Tuple<ModuleSearchStrategy, string>(
               ModuleSearchStrategy.Fullpath,
               ModuleName
           );
        }


        // 0xff. Allow the user to supply custom search folders, to take into account
        // specific cases.
        FoundPePath = FindPeFromPath(ModuleName, CustomSearchFolders, ProcessorArch);
        if (FoundPePath != null)
        {
            return new Tuple<ModuleSearchStrategy, string>(
                ModuleSearchStrategy.UserDefined,
               FoundPePath
            );
        }

        return new Tuple<ModuleSearchStrategy, string>(
            ModuleSearchStrategy.NOT_FOUND,
            null
        );
    }
}
#endregion FindPe
