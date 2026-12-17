using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using Dependencies.ClrPh;
using System.ComponentModel;
using System.Linq;
using System.Security.Cryptography;

namespace Dependencies;

/// <summary>
/// Application wide PE cache on disk. This is used to solve the issue of phlib mapping
/// analyzed binaries in memory and thus locking those in the filesystem (https://github.com/lucasg/Dependencies/issues/9).
/// The BinaryCache copy every PE the application wants to open in a special folder in LocalAppData
/// and open this one instead, prevent the original file from being locked.
/// </summary>
public abstract class BinaryCache
{
    #region Singleton implementation
    private static BinaryCache SingletonInstance;

    /// <summary>
    /// Singleton implemenation for the BinaryCache. This class must be
    /// visible and unique throughout the whole application in order to be efficient.
    /// </summary>
    public static BinaryCache Instance
    {
        get
        {
            return SingletonInstance;
        }
        set
        {
            SingletonInstance = value;
        }
    }

    internal bool VerifyChecksums { get; private set; } = true;

    public static void InitializeBinaryCache(bool UseCache) => InitializeBinaryCache(UseCache, verifyChecksums: true);

    public static void InitializeBinaryCache(bool UseCache, bool verifyChecksums)
    {
        if (UseCache)
        {
            string ApplicationLocalAppDataPath = Path.Combine(
               Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
               "Dependencies"
           );
            Instance = new BinaryCacheImpl(ApplicationLocalAppDataPath, 200) { VerifyChecksums = verifyChecksums };
        }
        else
        {
            Instance = new BinaryNoCacheImpl { VerifyChecksums = verifyChecksums };
        }

        Instance.Load();
    }
    #endregion Singleton implementation

    #region PublicAPI

    /// <summary>
    /// Ask the BinaryCache to load a PE from the filesystem. The
    /// whole cache magic is hidden underneath
    ///
    /// </summary>
    /// <param name="PePath"> Path to desired PE file.</param>
    /// <returns>
    ///     return null if the file is not found
    ///     return PE.LoadSuccessful == false if the file exists but it's not a valid PE file
    /// </returns>
    public static PE LoadPe(string PePath)
    {
        return Instance.GetBinary(PePath);
    }

    // Uncached loads own a native file mapping. Cached PEs are shared until Unload.
    public static void ReleasePe(PE module)
    {
        if (Instance is BinaryNoCacheImpl)
            module?.Dispose();
    }

    public static (ModuleSearchStrategy, PE) ResolveModule(string ModuleName)
    {
        var system = Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess
            ? Environment.SpecialFolder.SystemX86 : Environment.SpecialFolder.System;
        var root = LoadPe(Path.Combine(Environment.GetFolderPath(system), "ntdll.dll"));
        try
        {
            return root?.LoadSuccessful == true
                ? ResolveModule(root, ModuleName)
                : (ModuleSearchStrategy.NOT_FOUND, null);
        }
        finally
        {
            ReleasePe(root);
        }
    }

    public static (ModuleSearchStrategy, PE) ResolveImport(PE rootPe, string moduleName, SxsEntries sxsCache,
        List<string> customSearchFolders, string workingDirectory, bool isRequired, PE declaringAssembly = null,
        string importerPath = null)
    {
        var (strategy, module) = ResolveModule(rootPe, moduleName, sxsCache, customSearchFolders, workingDirectory,
            declaringAssembly?.Filepath, importerPath);
        // A static import must resolve at load time even if its contract is registered.
        if (isRequired && strategy == ModuleSearchStrategy.ApiSetWithoutHost)
            return (ModuleSearchStrategy.NOT_FOUND, null);

        return (strategy, module);
    }

    public static (ModuleSearchStrategy, PE) ResolveModule(PE RootPe, string ModuleName, SxsEntries SxsCache = null,
        List<string> CustomSearchFolders = null, string WorkingDirectory = null, string declaringAssemblyPath = null,
        string importerPath = null)
    {
        if (declaringAssemblyPath == null && Path.GetExtension(ModuleName) == string.Empty)
            ModuleName += ".dll";

        // The immediate importer selects the host. The application still controls the DLL search.
        bool isApiSet = TryLookupApiSetLibrary(ModuleName, importerPath ?? declaringAssemblyPath ?? RootPe.Filepath, out string host);
        if (isApiSet)
        {
            // A registered contract with no host has no DLL to search for on this system.
            if (string.IsNullOrEmpty(host))
                return (ModuleSearchStrategy.ApiSetWithoutHost, null);

            ModuleName = host;
        }

        var (location, path) = FindPe.FindPeFromDefault(RootPe, ModuleName, SxsCache, CustomSearchFolders,
            WorkingDirectory, declaringAssemblyPath);
        // P/Invoke probes the literal name first. Only append .dll to a rooted path
        // when its filename has no dot. Relative names can include dots.
        if (path == null && declaringAssemblyPath != null && !isApiSet &&
            (!Path.IsPathRooted(ModuleName) || !Path.GetFileName(ModuleName).Contains(".")) &&
            !ModuleName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
            !ModuleName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            (location, path) = FindPe.FindPeFromDefault(RootPe, ModuleName + ".dll", SxsCache,
                CustomSearchFolders, WorkingDirectory, declaringAssemblyPath);
        }
        return LoadResolvedModule(isApiSet ? ModuleSearchStrategy.ApiSetSchema : location, path);
    }

    public static (ModuleSearchStrategy, PE) ResolveModule(PE RootPe, string ModulePath, string WorkingDirectory)
    {
        string absPath;
        if (string.IsNullOrWhiteSpace(ModulePath))
            throw new ArgumentException("File path cannot be null or empty.", nameof(ModulePath));

        if (Path.IsPathRooted(ModulePath))
        {
            // If already an absolute path, get the normalized full path
            absPath = Path.GetFullPath(ModulePath);
        }
        else
        {
            // If relative, combine with the working directory
            if (string.IsNullOrWhiteSpace(WorkingDirectory))
                throw new ArgumentException("Base folder must be provided for relative paths.", nameof(WorkingDirectory));

            // Combine base folder and relative file path, then get full path
            absPath = Path.Combine(WorkingDirectory, ModulePath);
            absPath = Path.GetFullPath(absPath);
        }

        return LoadResolvedModule(ModuleSearchStrategy.Fullpath, absPath);
    }

    private static (ModuleSearchStrategy, PE) LoadResolvedModule(ModuleSearchStrategy strategy, string path)
    {
        // A named API-set host can be missing even when its contract is registered.
        // Uncached loads can also return a PE whose mapping failed.
        PE module = path == null || path == SxsEntry.UnresolvedPath ? null : LoadPe(path);
        if (module?.LoadSuccessful == true)
            return (strategy, module);

        ReleasePe(module);
        return (ModuleSearchStrategy.NOT_FOUND, null);
    }

    private static readonly ApiSetSchema ApiSetmapCache = Phlib.GetApiSetSchema();

    private static bool TryLookupApiSetLibrary(string moduleName, string importerPath, out string host)
    {
        host = string.Empty;
        if (!moduleName.StartsWith("api-", StringComparison.OrdinalIgnoreCase) &&
            !moduleName.StartsWith("ext-", StringComparison.OrdinalIgnoreCase))
            return false;

        var targets = ApiSetmapCache.Lookup(Path.GetFileNameWithoutExtension(moduleName));
        if (targets == null)
            return false;

        host = targets.GetHost(Path.GetFileName(importerPath));
        return true;
    }

    public static string LookupApiSetLibrary(string ImportDllName, string importerPath = null)
    {
        TryLookupApiSetLibrary(ImportDllName, importerPath, out string host);
        return host;
    }

    private static List<PeExport> ReadExports(string moduleFilePath)
    {
        if (moduleFilePath == null)
            return [];

        string host = LookupApiSetLibrary(moduleFilePath);
        var module = string.IsNullOrEmpty(host) ? LoadPe(moduleFilePath) : ResolveModule(host).Item2;
        try
        {
            return module?.GetExports() ?? [];
        }
        finally
        {
            ReleasePe(module);
        }
    }

    private static bool MatchesImport(PeExport export, string name, int ordinal, bool byOrdinal)
    {
        // A named export can also be imported by its ordinal.
        return byOrdinal ? export.Ordinal == ordinal : export.Name == name || export.ForwardedName == name;
    }

    public static bool LookupImport(string ModuleFilePath, string ImportName, int ImportOrdinal, bool ImportByOrdinal)
    {
        return ReadExports(ModuleFilePath).Exists(export =>
            MatchesImport(export, ImportName, ImportOrdinal, ImportByOrdinal));
    }

    public static List<Tuple<PeImport, bool>> LookupImports(PeImportDll ParentImports, List<PeExport> ModuleExports)
    {
        List<Tuple<PeImport, bool>> result = new(ParentImports.ImportList.Count);
        foreach (var import in ParentImports.ImportList)
        {
            bool found = ModuleExports.Exists(export =>
                MatchesImport(export, import.Name, import.Ordinal, import.ImportByOrdinal));
            result.Add(Tuple.Create(import, found));
        }
        return result;
    }

    public static List<Tuple<PeImport, bool>> LookupImports(PeImportDll ModuleImport, string ModuleFilePath) =>
        LookupImports(ModuleImport, ReadExports(ModuleFilePath));

    #endregion PublicAPI



    #region constructors
    #endregion constructors

    #region Contract

    // Attempt to load a file as a PE
    public abstract PE GetBinary(string PePath);

    // static initialization => warmup
    public abstract void Load();

    // Graceful cleanup
    public abstract void Unload();

    #endregion Contract


    #region Members
    #endregion Members
}

public class BinaryCacheImpl : BinaryCache
{
    public BinaryCacheImpl(string ApplicationAppDataPath, int _MaxBinaryCount)
    {
        BinaryDatabase = new Dictionary<string, PE>(StringComparer.OrdinalIgnoreCase);
        MaxBinaryCount = _MaxBinaryCount;
        string platform = (IntPtr.Size == 8) ? "x64" : "x86";

        BinaryCacheFolderPath = Path.Combine(ApplicationAppDataPath, "BinaryCache", platform);
        Directory.CreateDirectory(BinaryCacheFolderPath);
    }

    public override void Load()
    {
        string System32Folder = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string SysWow64Folder = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);

        // wow64.dll, wow64cpu.dll and wow64win.dll are listed as wow64 known dlls,
        // but they are actually x64 binaries.
        var Wow64Dlls = new List<string>([
                "wow64.dll",
                "wow64cpu.dll",
                "wow64win.dll"
            ]);

        // preload all well known dlls
        foreach (var KnownDll in Phlib.GetKnownDlls(false))
        {
            GetBinaryAsync(Path.Combine(System32Folder, KnownDll));
        }

        foreach (var KnownDll in Phlib.GetKnownDlls(true))
        {
            if (Wow64Dlls.Contains(KnownDll))
            {
                GetBinaryAsync(Path.Combine(System32Folder, KnownDll));
            }
            else
            {
                GetBinaryAsync(Path.Combine(SysWow64Folder, KnownDll));
            }
        }
    }

    public override void Unload()
    {
        foreach (var kv in BinaryDatabase)
        {
            kv.Value.Unload();
        }
        BinaryDatabase.Clear();
        sourceHashes.Clear();

        foreach (var file in new DirectoryInfo(BinaryCacheFolderPath).EnumerateFiles()
            .OrderByDescending(fi => fi.LastAccessTime).Skip(MaxBinaryCount))
        {
            try
            {
                file.Delete();
            }
            catch (System.UnauthorizedAccessException uae)
            {
                // The BinaryCache is shared among serveral Dependencies.exe instance
                // so only the last one alive can clear the cache.
                Debug.WriteLine("[BinaryCache] Could not unload file {0:s} : {1:s} ", file.FullName, uae);
            }
        }
    }

    private PE LoadCachedBinary(string peHash)
    {
        var cachedBinaryFile = Path.Combine(BinaryCacheFolderPath, peHash);
        if (!NativeFile.Exists(cachedBinaryFile))
        {
            return null;
        }

        PE cachedPE = new PE(cachedBinaryFile);
        try
        {
            // update LastAccessTime to save LRU to disk
            // note: Windows from Vista disable updating LastAccessTime by default,
            // so we have to update it manually.
            new FileInfo(cachedBinaryFile).LastAccessTime = DateTime.Now;
        }
        catch { }

        if (!cachedPE.Load(VerifyChecksums))
        {
            return null;
        }

        return cachedPE;
    }

    public void GetBinaryAsync(string PePath, RunWorkerCompletedEventHandler Callback = null)
    {
        BackgroundWorker bw = new BackgroundWorker();
        bw.DoWork += (sender, e) =>
        {
            GetBinary(PePath);
        };

        if (Callback != null)
        {
            bw.RunWorkerCompleted += Callback;
        }

        bw.RunWorkerAsync();
    }

    public override PE GetBinary(string PePath)
    {
        if (!NativeFile.Exists(PePath))
            return null;

        string fullPath = Path.GetFullPath(PePath);
        try
        {
            // Keep the source stable until any required disk copy is complete.
            using var stream = NativeFile.OpenRead(fullPath);
            // Keep full-file hashes separate from the old first-kilobyte cache entries.
            string hash = "sha256-" + GetBinaryHash(fullPath, stream);
            lock (BinaryDatabase)
            {
                // Identical bytes can share a disk copy, but each path owns its search context.
                string cacheKey = hash + ":" + fullPath;
                if (BinaryDatabase.TryGetValue(cacheKey, out var cachedPE))
                    return cachedPE;

                cachedPE = LoadCachedBinary(hash);
                if (cachedPE == null)
                {
                    string destination = Path.Combine(BinaryCacheFolderPath, hash);
                    if (!File.Exists(destination))
                        NativeFile.Copy(fullPath, destination);
                    cachedPE = LoadCachedBinary(hash);
                    if (cachedPE == null)
                        return null;
                }
                cachedPE.Filepath = fullPath;
                BinaryDatabase.Add(cacheKey, cachedPE);
                return cachedPE;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file may have been removed or locked after the existence check.
            return null;
        }
    }

    protected string GetBinaryHash(string path)
    {
        string fullPath = Path.GetFullPath(path);
        using var stream = NativeFile.OpenRead(fullPath);
        return GetBinaryHash(fullPath, stream);
    }

    private string GetBinaryHash(string fullPath, FileStream stream)
    {
        long changed = NativeFile.GetChangeTime(stream);
        long length = stream.Length;
        if (sourceHashes.TryGetValue(fullPath, out var cached) &&
            cached.ChangeTime == changed && cached.Length == length)
            return cached.Hash;

        string hash = Convert.ToHexString(SHA256.HashData(stream));
        // Rapid writes can share a timestamp. Only reuse hashes of stable files.
        if (changed > 0 && changed < DateTime.UtcNow.AddSeconds(-2).ToFileTimeUtc())
            sourceHashes[fullPath] = (changed, length, hash);
        return hash;
    }

    #region Members
    private readonly ConcurrentDictionary<string, (long ChangeTime, long Length, string Hash)> sourceHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PE> BinaryDatabase;
    private int MaxBinaryCount;

    private string BinaryCacheFolderPath;

    #endregion Members
}


public class BinaryNoCacheImpl : BinaryCache
{
    public override PE GetBinary(string PePath)
    {
        PE pefile = new PE(PePath);
        pefile.Load(VerifyChecksums);

        return pefile;
    }

    // static initialization => warmup
    public override void Load()
    {

    }

    // Graceful cleanup
    public override void Unload()
    {

    }
}
