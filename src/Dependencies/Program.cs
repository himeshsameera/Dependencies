using System;
using System.Collections.Generic;
using System.Xml.Linq;
using System.IO;
using System.Linq;
using System.Diagnostics;

using Mono.Options;
using Newtonsoft.Json;
using Dependencies.ClrPh;
using Mono.Cecil;

namespace Dependencies;

interface IPrettyPrintable
{
    void PrettyPrint();
}

/// <summary>
/// Printable KnownDlls object
/// </summary>
class NtKnownDlls : IPrettyPrintable
{
    public NtKnownDlls()
    {
        x64 = Phlib.GetKnownDlls(false);
        x86 = Phlib.GetKnownDlls(true);
    }

    public void PrettyPrint()
    {
        Console.WriteLine("[-] 64-bit KnownDlls : ");

        foreach (var KnownDll in this.x64)
        {
            string System32Folder = Environment.GetFolderPath(Environment.SpecialFolder.System);
            Console.WriteLine("  {0:s}\\{1:s}", System32Folder, KnownDll);
        }

        Console.WriteLine("");

        Console.WriteLine("[-] 32-bit KnownDlls : ");

        foreach (var KnownDll in this.x86)
        {
            string SysWow64Folder = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
            Console.WriteLine("  {0:s}\\{1:s}", SysWow64Folder, KnownDll);
        }


        Console.WriteLine("");
    }

    public List<string> x64;
    public List<string> x86;
}

/// <summary>
/// Printable ApiSet schema object
/// </summary>
class NtApiSet : IPrettyPrintable
{
    public NtApiSet()
    {
        Schema = Phlib.GetApiSetSchema();
    }

    public NtApiSet(PE ApiSetSchemaDll)
    {
        Schema = ApiSetSchemaDll.GetApiSetSchema();
    }

    public void PrettyPrint()
    {
        Console.WriteLine("[-] Api Sets Map : ");

        foreach (var ApiSetEntry in this.Schema.GetAll())
        {
            ApiSetTarget ApiSetImpl = ApiSetEntry.Value;
            string ApiSetName = ApiSetEntry.Key;
            string ApiSetImplStr = (ApiSetImpl.Count > 0) ? string.Join(",", ApiSetImpl.ToArray()) : "";

            Console.WriteLine("{0:s} -> [ {1:s} ]", ApiSetName, ApiSetImplStr);
        }

        Console.WriteLine("");
    }

    public ApiSetSchema Schema;
}


class PEManifest : IPrettyPrintable
{

    public PEManifest(PE _Application)
    {
        Application = _Application;
        Manifest = Application.GetManifest();
        XmlManifest = null;
        Exception = "";

        if (Manifest.Length != 0)
        {
            try
            {
                // Use a memory stream to correctly handle BOM encoding for manifest resource
                using (var stream = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(Manifest)))
                {
                    XmlManifest = SxsManifest.ParseSxsManifest(stream);
                }
            }
            catch (System.Xml.XmlException e)
            {
                //Console.Error.WriteLine("[x] \"Malformed\" pe manifest for file {0:s} : {1:s}", Application.Filepath, PeManifest);
                //Console.Error.WriteLine("[x] Exception : {0:s}", e.ToString());
                XmlManifest = null;
                Exception = e.ToString();
            }
        }
    }


    public void PrettyPrint()
    {
        Console.WriteLine("[-] Manifest for file : {0}", Application.Filepath);

        if (Manifest.Length == 0)
        {
            Console.WriteLine("[x] No embedded pe manifest for file {0:s}", Application.Filepath);
            return;
        }

        if (Exception.Length != 0)
        {
            Console.Error.WriteLine("[x] \"Malformed\" pe manifest for file {0:s} : {1:s}", Application.Filepath, Manifest);
            Console.Error.WriteLine("[x] Exception : {0:s}", Exception);
            return;
        }

        Console.WriteLine(XmlManifest);
    }

    public string Manifest;
    public XDocument XmlManifest;

    // stays private in order not end up in the json output
    private PE Application;
    private string Exception;
}

class PEImports : IPrettyPrintable
{
    public PEImports(PE _Application)
    {
        Application = _Application;
        Imports = Application.GetImports();
    }

    public void PrettyPrint()
    {
        Console.WriteLine("[-] Import listing for file : {0}", Application.Filepath);

        foreach (PeImportDll DllImport in Imports)
        {
            Console.WriteLine("Import from module {0:s} :", DllImport.Name);

            foreach (PeImport Import in DllImport.ImportList)
            {
                if (Import.ImportByOrdinal)
                {
                    Console.Write("\t Ordinal_{0:d} ", Import.Ordinal);
                }
                else
                {
                    Console.Write("\t Function {0:s}", Import.Name);
                }
                if (Import.DelayImport)
                    Console.WriteLine(" (Delay Import)");
                else
                    Console.WriteLine("");
            }
        }

        Console.WriteLine("[-] Import listing done");
    }

    public List<PeImportDll> Imports;
    private PE Application;
}

class PEExports : IPrettyPrintable
{
    public PEExports(PE _Application)
    {
        Application = _Application;
        Exports = Application.GetExports();
    }

    public void PrettyPrint()
    {
        Console.WriteLine("[-] Export listing for file : {0}", Application.Filepath);

        foreach (PeExport Export in Exports)
        {
            Console.WriteLine("Export {0:d} :", Export.Ordinal);
            Console.WriteLine("\t Name : {0:s}", Export.Name);
            Console.WriteLine("\t VA : 0x{0:X}", (int)Export.VirtualAddress);
            if (Export.ForwardedName.Length > 0)
                Console.WriteLine("\t ForwardedName : {0:s}", Export.ForwardedName);
        }

        Console.WriteLine("[-] Export listing done");
    }

    public List<PeExport> Exports;
    private PE Application;
}


class SxsDependencies : IPrettyPrintable
{
    public SxsDependencies(PE _Application)
    {
        Application = _Application;
        SxS = SxsManifest.GetSxsEntries(Application);
    }

    public void PrettyPrint()
    {
        Console.WriteLine("[-] sxs dependencies for executable : {0}", Application.Filepath);
        if (SxS.HasError)
        {
            Console.WriteLine("[x] Error while parsing sxs dependencies for executable : {0}", Application.Filepath);
            return;
        }
        foreach (var entry in SxS)
        {
            if (entry.Path.Contains("???"))
            {
                Console.WriteLine("  [x] {0:s} : {1:s}", entry.Name, entry.Path);
            }
            else
            {
                Console.WriteLine("  [+] {0:s} : {1:s}", entry.Name, Path.GetFullPath(entry.Path));
            }
        }
    }

    public SxsEntries SxS;
    private PE Application;

}


// Basic custom exception used to be able to differentiate between a "native" exception
// and one that has been already catched, processed and rethrown
public class RethrownException : Exception
{
    public RethrownException(Exception e)
    : base(e.Message, e.InnerException)
    {
    }

}


internal static class ManagedReferences
{
    public static List<T> Read<T>(PE pe, Func<ModuleDefinition, IEnumerable<T>> getReferences)
    {
        if (!pe.LoadSuccessful || !pe.IsClrDll())
            return [];

        try
        {
            using var stream = NativeFile.OpenRead(pe.Filepath);
            // A standalone netmodule has CLR metadata but no assembly manifest.
            var module = ModuleDefinition.ReadModule(stream);
            using var owner = (IDisposable)module.Assembly ?? module;
            return (module.Assembly?.Modules ?? [module]).SelectMany(getReferences).ToList();
        }
        catch (BadImageFormatException)
        {
            return [];
        }
    }

    public static List<ModuleReference> ReadModuleImports(PE pe) =>
        Read(pe, module => module.ModuleReferences.Where(reference =>
            FindPe.IsExternalModuleReference(module.Assembly?.Name.Name, reference.Name)));
}

internal class PEModuleReferences : IPrettyPrintable
{
    public PEModuleReferences(PE _Application)
    {
        Application = _Application;
        ModuleReferences = ManagedReferences.Read(Application, module =>
            module.ModuleReferences.Where(reference => reference.Name.Length > 0));
    }

    public void PrettyPrint()
    {
        Console.WriteLine("[-] Module references listing for file : {0}", Application.Filepath);

        foreach (ModuleReference moduleReference in ModuleReferences)
        {
            Console.WriteLine("-{0:s}", moduleReference.Name);
        }

        Console.WriteLine("[-] Import listing done");
    }

    private PE Application;

    public IEnumerable<ModuleReference> ModuleReferences { get; }
}

internal class PEAssemblyReferences : IPrettyPrintable
{
    public PEAssemblyReferences(PE _Application)
    {
        Application = _Application;

        AssemblyReferences = ManagedReferences.Read(Application, module => module.AssemblyReferences);
    }

    public void PrettyPrint()
    {
        Console.WriteLine("[-] Assembly references listing for file : {0}", Application.Filepath);

        using var Resolver = new ManagedAssemblySearch(Application.Filepath).CreateResolver();
        foreach (AssemblyNameReference assemblyReference in AssemblyReferences)
        {
            AssemblyDefinition definition;
            try
            {
                definition = Resolver.Resolve(assemblyReference);
                Console.WriteLine("-{0:s} : {1:s}", assemblyReference.Name, definition);
            }
            catch (AssemblyResolutionException)
            {
                Console.WriteLine("-{0:s}", assemblyReference.Name);
            }


        }

        Console.WriteLine("[-] Import listing done");
    }

    private PE Application;

    public IEnumerable<AssemblyNameReference> AssemblyReferences { get; }
}

class PeDependencyItem
{
    public readonly string ModuleName;
    public readonly string Filepath;
    public readonly ModuleSearchStrategy SearchStrategy;
    public List<PeDependencyItem> Dependencies { get; } = [];

    internal PeDependencyItem Parent { get; }
    internal int Depth { get; }

    public PeDependencyItem(ModuleCacheKey key, ModuleSearchStrategy strategy, PeDependencyItem parent = null)
    {
        ModuleName = key.Item1;
        Filepath = key.Item2;
        SearchStrategy = strategy;
        Parent = parent;
        Depth = parent == null ? 0 : parent.Depth + 1;
    }

    public void PrettyPrint(int level = 0)
    {
        string tabs = string.Concat(Enumerable.Repeat("|  ", level));
        Console.WriteLine($"{tabs}├ {ModuleName} ({SearchStrategy}) : {Filepath} ");
        foreach (var dependency in Dependencies)
            dependency.PrettyPrint(level + 1);
    }
}

sealed class ModuleCacheKey : Tuple<string, string>
{
    private static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

    public ModuleCacheKey(string Name, string Filepath)
    : base(Name, Filepath == null ? null : Path.GetFullPath(Filepath))
    {
    }

    public override bool Equals(object obj) =>
        obj is ModuleCacheKey other && Comparer.Equals(Item1, other.Item1) && Comparer.Equals(Item2, other.Item2);

    public override int GetHashCode() =>
        (Comparer.GetHashCode(Item1), Comparer.GetHashCode(Item2 ?? string.Empty)).GetHashCode();
}

class ModuleEntries : Dictionary<ModuleCacheKey, PeDependencyItem>, IPrettyPrintable
{
    public void PrettyPrint()
    {
        foreach (var item in this.Values.OrderBy(module => module.SearchStrategy))
        {
            Console.WriteLine("[{0:s}] {1:s} : {2:s} ", item.SearchStrategy.ToString(), item.ModuleName, item.Filepath);
        }

    }
}

class PeDependencies : IPrettyPrintable
{
    public readonly PeDependencyItem Root;
    public readonly int MaxRecursion;
    public ModuleEntries GetModules { get; } = new();

    private readonly PE rootPe;
    private readonly SxsEntries sxsEntries;
    private readonly Queue<PeDependencyItem> pending = new();
    private readonly HashSet<string> expandedPaths = new(StringComparer.OrdinalIgnoreCase);

    public PeDependencies(PE application, int recursionDepth)
    {
        rootPe = application;
        sxsEntries = SxsManifest.GetSxsEntries(application);
        MaxRecursion = recursionDepth;

        // Breadth-first discovery gives each file its shortest path before applying the depth limit.
        var rootKey = new ModuleCacheKey(Path.GetFileName(application.Filepath), application.Filepath);
        Root = AddModule(rootKey, ModuleSearchStrategy.ROOT, null);
        while (pending.Count > 0)
        {
            var item = pending.Dequeue();
            try
            {
                ResolveDirectImports(item);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[!] Unhandled exception occurred while processing \"{item.Filepath}\" (level {item.Depth})");
                Console.Error.WriteLine("Stacktrace:\n{0:s}\n", ex.StackTrace);
                Console.Error.WriteLine("Modules backtrace:");
                for (var parent = item.Parent; parent != null; parent = parent.Parent)
                    Console.Error.WriteLine(" - \"{0:s}\"", parent.Filepath);
                throw new RethrownException(ex);
            }
        }
    }

    private PeDependencyItem AddModule(ModuleCacheKey key, ModuleSearchStrategy strategy, PeDependencyItem parent)
    {
        if (GetModules.TryGetValue(key, out var existing))
            return existing;

        // Keep the module list and repeated references as leaves. Only the first occurrence
        // of a file gets children, even when several API-set contracts share the same host.
        var reference = new PeDependencyItem(key, strategy);
        GetModules.Add(key, reference);
        if (reference.Filepath == null ||
            (MaxRecursion > 0 && parent != null && parent.Depth + 1 >= MaxRecursion) ||
            !expandedPaths.Add(reference.Filepath))
            return reference;

        var branch = new PeDependencyItem(key, strategy, parent);
        pending.Enqueue(branch);
        return branch;
    }

    private void ResolveDirectImports(PeDependencyItem item)
    {
        PE module = BinaryCache.LoadPe(item.Filepath);
        if (module == null)
            return;

        HashSet<ModuleCacheKey> imports = [];
        try
        {
            foreach (var import in module.GetImports())
                AddImport(import.Name, isRequired: !import.IsDelayLoad());

            foreach (var reference in ManagedReferences.ReadModuleImports(module))
                AddImport(reference.Name, isRequired: false, declaringAssembly: module);
        }
        finally
        {
            BinaryCache.ReleasePe(module);
        }

        void AddImport(string name, bool isRequired, PE declaringAssembly = null)
        {
            var (strategy, resolved) = BinaryCache.ResolveImport(rootPe, name, sxsEntries, [],
                Path.GetDirectoryName(rootPe.Filepath), isRequired, declaringAssembly, item.Filepath);
            if (strategy == ModuleSearchStrategy.ApiSetWithoutHost)
                return;

            var key = new ModuleCacheKey(name, resolved?.Filepath);
            BinaryCache.ReleasePe(resolved);
            if (imports.Add(key))
                item.Dependencies.Add(AddModule(key, strategy, item));
        }
    }

    public void PrettyPrint() => Root.PrettyPrint();
}

class Program
{
    public static void PrettyPrinter(IPrettyPrintable obj)
    {
        obj.PrettyPrint();
    }

    public static void JsonPrinter(IPrettyPrintable obj)
    {
        JsonSerializerSettings Settings = new JsonSerializerSettings
        {
            ReferenceLoopHandling = ReferenceLoopHandling.Serialize,
            //PreserveReferencesHandling = PreserveReferencesHandling.Objects,
        };

        Console.WriteLine(JsonConvert.SerializeObject(obj, Formatting.Indented, Settings));
    }

    public static void DumpKnownDlls(Action<IPrettyPrintable> Printer)
    {
        NtKnownDlls KnownDlls = new NtKnownDlls();
        Printer(KnownDlls);
    }

    public static void DumpApiSets(Action<IPrettyPrintable> Printer)
    {
        NtApiSet ApiSet = new NtApiSet();
        Printer(ApiSet);
    }

    public static void DumpApiSets(PE Application, Action<IPrettyPrintable> Printer, int recursion_depth = 0)
    {
        NtApiSet ApiSet = new NtApiSet(Application);
        Printer(ApiSet);
    }

    public static void DumpManifest(PE Application, Action<IPrettyPrintable> Printer, int recursion_depth = 0)
    {
        PEManifest Manifest = new PEManifest(Application);
        Printer(Manifest);
    }

    public static void DecompressManifest(string filename)
    {
        using var stream = File.OpenRead(filename);
        Console.WriteLine(SxsManifest.ReadManifest(stream));
    }

    public static void DumpSxsEntries(PE Application, Action<IPrettyPrintable> Printer, int recursion_depth = 0)
    {
        SxsDependencies SxsDeps = new SxsDependencies(Application);
        Printer(SxsDeps);
    }


    public static void DumpExports(PE Pe, Action<IPrettyPrintable> Printer, int recursion_depth = 0)
    {
        PEExports Exports = new PEExports(Pe);
        Printer(Exports);
    }

    public static void DumpImports(PE Pe, Action<IPrettyPrintable> Printer, int recursion_depth = 0)
    {
        PEImports Imports = new PEImports(Pe);
        Printer(Imports);
    }
    public static void DumpAssemblyReferences(PE Pe, Action<IPrettyPrintable> Printer, int recursion_depth = 0)
    {
        PEAssemblyReferences AssemblyReferences = new PEAssemblyReferences(Pe);
        Printer(AssemblyReferences);
    }

    public static void DumpModuleReferences(PE Pe, Action<IPrettyPrintable> Printer, int recursion_depth = 0)
    {
        PEModuleReferences ModuleReferences = new PEModuleReferences(Pe);
        Printer(ModuleReferences);
    }

    public static void DumpDependencyChain(PE Pe, Action<IPrettyPrintable> Printer, int recursion_depth = 0)
    {
        PeDependencies Deps = new PeDependencies(Pe, recursion_depth);
        Printer(Deps);
    }

    public static void DumpModules(PE Pe, Action<IPrettyPrintable> Printer, int recursion_depth = 0)
    {
        if (Printer == JsonPrinter)
        {
            Console.Error.WriteLine("Json output is not currently supported when dumping the dependency chain.");
            return;
        }

        PeDependencies Deps = new PeDependencies(Pe, recursion_depth);
        Printer(Deps.GetModules);
    }

    public static void DumpUsage()
    {
        var Usage = @"Command line tool for dumping dependencies and various utilities.

Usage : Dependencies.exe [-h] [-json] [-cache] [-depth DEPTH] [-apisets | -knowndll | -wcpex WCPEX | -apisetsdll <FILE> | -manifest <FILE> | -sxsentries <FILE> | -imports <FILE> | -exports <FILE> | -assemblyrefs <FILE> | -modulerefs <FILE> | -modules <FILE> | -chain <FILE>]

Exactly one command must be specified.

Options :
  -h, -help : display this help
  -json : activate json output.
  -cache : load and use binary cache in order to prevent dll file locking.
  -depth DEPTH : limit recursion depth when analysing loaded modules or dependency chain. Default value is infinite.
  -apisets : dump the system's ApiSet schema (api set dll -> host dll)
  -knowndll : dump all the system's known dlls (x86 and x64)
  -wcpex WCPEX : decompress DCM manifest
  -apisetsdll <FILE> : dump the ApiSet schema from apisetschema <FILE> (api set dll -> host dll)
  -manifest <FILE> : dump <FILE> embedded manifest, if it exists.
  -sxsentries <FILE> : dump all of <FILE>'s sxs dependencies.
  -imports <FILE> : dump <FILE> imports
  -exports <FILE> : dump <FILE> exports
  -assemblyrefs <FILE> : dump <FILE> assemblyrefs
  -modulerefs <FILE> : dump <FILE> modulerefs
  -modules <FILE> : dump <FILE> resolved modules
  -chain <FILE> : dump <FILE> whole dependency chain";

        Console.WriteLine(Usage);
    }

    static Action<IPrettyPrintable> GetObjectPrinter(bool export_as_json)
    {
        if (export_as_json)
            return JsonPrinter;

        return PrettyPrinter;
    }


    public delegate void DumpCommand(PE Application, Action<IPrettyPrintable> Printer, int recursion_depth = 0);

    static void Main(string[] args)
    {
        // always the first call to make
        Phlib.InitializePhLib();

        int recursion_depth = 0;
        bool early_exit = false;
        bool show_help = false;
        bool export_as_json = false;
        bool use_bin_cache = false;
        DumpCommand command = null;

        OptionSet opts = new OptionSet() {
                        { "h|help",  "show this message and exit", v => show_help = v != null },
                        { "json",  "Export results in json format", v => export_as_json = v != null },
                        { "cache",  "load and use binary cache to prevent dll file locking", v => use_bin_cache = v != null },
                        { "d|depth=",  "limit recursion depth when analysing loaded modules or dependency chain. Default value is infinite", (int v) =>  recursion_depth = v },
                        { "knowndll", "List all known dlls", v => { DumpKnownDlls(GetObjectPrinter(export_as_json));  early_exit = true; } },
                        { "apisets", "List apisets redirections", v => { DumpApiSets(GetObjectPrinter(export_as_json));  early_exit = true; } },
                        { "wcpex=", "Decompress DCM manifest", v => { DecompressManifest(v);  early_exit = true; } },
                        { "apisetsdll", "List apisets redirections from apisetschema <FILE>", v => command = DumpApiSets },
                        { "manifest", "show manifest information embedded in <FILE>", v => command = DumpManifest },
                        { "sxsentries", "dump all of <FILE>'s sxs dependencies", v => command = DumpSxsEntries },
                        { "imports", "dump <FILE> imports", v => command = DumpImports },
                        { "exports", "dump <FILE> exports", v => command = DumpExports },
                        { "assemblyrefs", "dump <FILE> assemblyrefs", v => command = DumpAssemblyReferences},
                        { "modulerefs", "dump <FILE> modulerefs", v => command = DumpModuleReferences},
                        { "chain", "dump <FILE> whole dependency chain", v => command = DumpDependencyChain },
                        { "modules", "dump <FILE> resolved modules", v => command = DumpModules },
                    };

        List<string> eps = opts.Parse(args);

        if (early_exit)
            return;

        if ((show_help) || (args.Length == 0) || (command == null))
        {
            DumpUsage();
            return;
        }

        // No CLI command displays checksum validity. Avoid scanning every byte on each import probe.
        BinaryCache.InitializeBinaryCache(use_bin_cache, verifyChecksums: false);

        if (eps.Count == 0)
        {
            Console.Error.WriteLine("[x] Command {0:s} needs to have a PE <FILE> argument", command.Method.Name);
            Console.Error.WriteLine("");

            DumpUsage();
            return;
        }

        string FileName = eps[0];
        if (!NativeFile.Exists(FileName))
        {
            Console.Error.WriteLine("[x] Could not find file {0:s} on disk", FileName);
            return;
        }

        Debug.WriteLine("[-] Loading file {0:s} ", FileName);
        PE Pe = new PE(FileName);
        if (!Pe.Load(verifyChecksum: false))
        {
            Console.Error.WriteLine("[x] Could not load file {0:s} as a PE", FileName);
            return;
        }

        command(Pe, GetObjectPrinter(export_as_json), recursion_depth);

    }
}
