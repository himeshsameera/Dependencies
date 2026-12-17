using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Dependencies.ClrPh;
using Microsoft.Win32.SafeHandles;

namespace Dependencies;

public abstract class BinaryCache(bool verifyChecksums = true) : IDisposable
{
    protected bool VerifyChecksums { get; } = verifyChecksums;

    public static BinaryCache Create(bool useCache, bool verifyChecksums = true) => useCache
        ? new BinaryCacheImpl(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Dependencies"), 200, verifyChecksums)
        : new BinaryNoCacheImpl(verifyChecksums);

    /// <summary>
    /// Dispose the returned lease after the last read. A missing or invalid file has a null Module.
    /// </summary>
    public abstract PeLease GetBinary(string path, ModuleSearchStrategy strategy = ModuleSearchStrategy.Fullpath);

    public PeLease ResolveModule(string moduleName)
    {
        using var root = GetBinary(Path.Combine(Environment.SystemDirectory, "ntdll.dll"));
        return root.Module == null ? PeLease.Missing : new ModuleResolver(this, root.Module).ResolveImport(moduleName);
    }

    public static bool MatchesImport(PeExport export, string name, int ordinal, bool byOrdinal) =>
        byOrdinal ? export.Ordinal == ordinal : export.Name == name || export.ForwardedName == name;

    public static IEnumerable<(PeImport Import, bool Found)> LookupImports(PeImportDll descriptor, List<PeExport> exports)
    {
        foreach (var import in descriptor.ImportList)
        {
            bool found = exports.Exists(export => MatchesImport(export, import.Name, import.Ordinal, import.ImportByOrdinal));
            yield return (import, found);
        }
    }

    public virtual void Dispose() { }
}

public sealed class BinaryNoCacheImpl(bool verifyChecksums = true) : BinaryCache(verifyChecksums)
{
    public override PeLease GetBinary(string path, ModuleSearchStrategy strategy = ModuleSearchStrategy.Fullpath) =>
        PeLease.Open(path, VerifyChecksums, strategy);
}

/// <summary>Map disk copies so that the original binaries can be rebuilt while being analyzed.</summary>
public sealed class BinaryCacheImpl : BinaryCache
{
    private readonly ConcurrentDictionary<string, (long ChangeTime, long Length, string Hash)> sourceHashes =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PeLease> binaries = new(StringComparer.OrdinalIgnoreCase);
    private readonly string directory;
    private readonly int maxBinaryCount;
    private bool disposed;

    public BinaryCacheImpl(string appDataPath, int maxBinaryCount, bool verifyChecksums = true) : base(verifyChecksums)
    {
        this.maxBinaryCount = maxBinaryCount;
        directory = Path.Combine(appDataPath, "BinaryCache", Phlib.GetClrPhArch().ToString());
        Directory.CreateDirectory(directory);
    }

    public void PreloadKnownDlls()
    {
        var wow64 = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        foreach (var dll in Phlib.GetKnownDlls(false))
            Preload(Environment.SystemDirectory, dll);

        // These WOW64 helpers are native 64-bit binaries even when listed in KnownDlls32.
        foreach (var dll in Phlib.GetKnownDlls(true))
        {
            bool native = dll is "wow64.dll" or "wow64cpu.dll" or "wow64win.dll";
            Preload(native ? Environment.SystemDirectory : wow64, dll);
        }

        void Preload(string folder, string name) => Task.Run(() =>
        {
            using var lease = GetBinary(Path.Combine(folder, name));
        });
    }

    public override PeLease GetBinary(string path, ModuleSearchStrategy strategy = ModuleSearchStrategy.Fullpath)
    {
        if (!File.Exists(path))
            return PeLease.Missing;

        string fullPath = Path.GetFullPath(path);
        try
        {
            // Keep the source stable until any required disk copy is complete.
            using var stream = File.OpenRead(fullPath);
            string hash = "sha256-" + GetBinaryHash(fullPath, stream);
            lock (binaries)
            {
                if (disposed)
                    return PeLease.Missing;

                // Identical bytes can share a disk copy, but each path owns its search context.
                string key = hash + ":" + fullPath;
                if (!binaries.TryGetValue(key, out var cached))
                {
                    string copy = GetDiskCopy(fullPath, hash);
                    cached = PeLease.Open(copy, VerifyChecksums, strategy);
                    if (cached.Module == null)
                        return PeLease.Missing;

                    cached.Module.Filepath = fullPath;
                    binaries.Add(key, cached);
                }
                return cached.Borrow(strategy);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file may have been removed or locked after the existence check.
            return PeLease.Missing;
        }
    }

    private string GetDiskCopy(string source, string hash)
    {
        string destination = Path.Combine(directory, hash);
        if (!File.Exists(destination))
        {
            try
            {
                File.Copy(source, destination);
            }
            catch (IOException) when (File.Exists(destination))
            {
                // Another process populated the shared cache first.
            }
        }

        // Windows does not reliably update last access times automatically.
        try
        {
            File.SetLastAccessTimeUtc(destination, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine(ex);
        }
        return destination;
    }

    // FILE_BASIC_INFO.ChangeTime tracks changes even when a build restores LastWriteTime.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct FileBasicInfo
    {
        [FieldOffset(24)] public long ChangeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FileBasicInfo info, int size);

    private string GetBinaryHash(string fullPath, FileStream stream)
    {
        long changed = GetFileInformationByHandleEx(stream.SafeFileHandle, 0, out var info, Marshal.SizeOf<FileBasicInfo>())
            ? info.ChangeTime : 0;
        long length = stream.Length;
        if (changed > 0 && sourceHashes.TryGetValue(fullPath, out var cached) &&
            cached.ChangeTime == changed && cached.Length == length)
            return cached.Hash;

        string hash = Convert.ToHexString(SHA256.HashData(stream));
        // Rapid writes can share a timestamp. Only reuse hashes of stable files.
        if (changed > 0 && changed < DateTime.UtcNow.AddSeconds(-2).ToFileTimeUtc())
            sourceHashes[fullPath] = (changed, length, hash);
        return hash;
    }

    public override void Dispose()
    {
        lock (binaries)
        {
            if (disposed)
                return;

            disposed = true;
            foreach (var lease in binaries.Values)
                lease.Dispose();
            binaries.Clear();
            sourceHashes.Clear();
        }

        foreach (var file in new DirectoryInfo(directory).EnumerateFiles()
            .OrderByDescending(fi => fi.LastAccessTimeUtc).Skip(maxBinaryCount))
        {
            try
            {
                file.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A background reader or another process may still have the file mapped.
                Debug.WriteLine(ex);
            }
        }
    }
}
