using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

using Mono.Options;
using Newtonsoft.Json;
using Dependencies.ClrPh;
using Mono.Cecil;

namespace Dependencies;

interface IPrettyPrintable
{
    void PrettyPrint();
}

sealed class NtKnownDlls : IPrettyPrintable
{
    // Keep the existing JSON keys for consumers of -knowndll.
    [JsonProperty("x64")] public List<string> Native { get; } = Phlib.GetKnownDlls(false);
    [JsonProperty("x86")] public List<string> X86 { get; } = Phlib.GetKnownDlls(true);

    public void PrettyPrint()
    {
        Print(64, Environment.SystemDirectory, Native);
        Print(32, Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), X86);

        static void Print(int bits, string folder, List<string> names)
        {
            Console.WriteLine($"[-] {bits}-bit KnownDlls : ");
            foreach (var name in names)
                Console.WriteLine($"  {Path.Combine(folder, name)}");
            Console.WriteLine();
        }
    }
}

sealed class NtApiSet(PE image = null) : IPrettyPrintable
{
    public ApiSetSchema Schema { get; } = image?.GetApiSetSchema() ?? Phlib.GetApiSetSchema();

    public void PrettyPrint()
    {
        Console.WriteLine("[-] Api Sets Map : ");
        foreach (var pair in Schema.GetAll())
            Console.WriteLine($"{pair.Key} -> [ {string.Join(",", pair.Value)} ]");
        Console.WriteLine();
    }
}

sealed class PEManifest : IPrettyPrintable
{
    private readonly string filepath;
    private readonly string error;
    public string Manifest { get; }
    public XDocument XmlManifest { get; }

    public PEManifest(PE image)
    {
        filepath = image.Filepath;
        Manifest = image.GetManifest();
        if (Manifest.Length == 0)
            return;

        try
        {
            // Read through a stream to handle the byte order mark.
            using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Manifest));
            XmlManifest = SxsManifest.ParseSxsManifest(stream, FindPe.GetTargetProcessor(image));
        }
        catch (System.Xml.XmlException ex)
        {
            error = ex.ToString();
        }
    }

    public void PrettyPrint()
    {
        Console.WriteLine($"[-] Manifest for file : {filepath}");
        if (Manifest.Length == 0)
        {
            Console.WriteLine($"[x] No embedded pe manifest for file {filepath}");
        }
        else if (error != null)
        {
            Console.Error.WriteLine($"[x] \"Malformed\" pe manifest for file {filepath} : {Manifest}");
            Console.Error.WriteLine($"[x] Exception : {error}");
        }
        else
        {
            Console.WriteLine(XmlManifest);
        }
    }
}

sealed class PEImports(PE image) : IPrettyPrintable
{
    public List<PeImportDll> Imports { get; } = image.GetImports();

    public void PrettyPrint()
    {
        Console.WriteLine($"[-] Import listing for file : {image.Filepath}");
        foreach (var dll in Imports)
        {
            Console.WriteLine($"Import from module {dll.Name} :");
            foreach (var import in dll.ImportList)
            {
                string symbol = import.ImportByOrdinal ? $"Ordinal_{import.Ordinal} " : $"Function {import.Name}";
                Console.WriteLine($"\t {symbol}{(import.DelayImport ? " (Delay Import)" : "")}");
            }
        }
        Console.WriteLine("[-] Import listing done");
    }
}

sealed class PEExports(PE image) : IPrettyPrintable
{
    public List<PeExport> Exports { get; } = image.GetExports();

    public void PrettyPrint()
    {
        Console.WriteLine($"[-] Export listing for file : {image.Filepath}");
        foreach (var export in Exports)
        {
            Console.WriteLine($"Export {export.Ordinal} :");
            Console.WriteLine($"\t Name : {export.Name}");
            Console.WriteLine($"\t VA : 0x{export.VirtualAddress:X}");
            if (export.ForwardedName.Length > 0)
                Console.WriteLine($"\t ForwardedName : {export.ForwardedName}");
        }
        Console.WriteLine("[-] Export listing done");
    }
}

sealed class SxsDependencies(PE image) : IPrettyPrintable
{
    public SxsEntries SxS { get; } = SxsManifest.GetSxsEntries(image);

    public void PrettyPrint()
    {
        Console.WriteLine($"[-] sxs dependencies for executable : {image.Filepath}");
        if (SxS.HasError)
        {
            Console.WriteLine($"[x] Error while parsing sxs dependencies for executable : {image.Filepath}");
            return;
        }

        foreach (var entry in SxS)
        {
            if (entry.Path == SxsEntry.UnresolvedPath)
                Console.WriteLine($"  [x] {entry.Name} : {entry.Path}");
            else
                Console.WriteLine($"  [+] {entry.Name} : {Path.GetFullPath(entry.Path)}");
        }
    }
}

internal static class ManagedReferences
{
    public static List<T> Read<T>(PE pe, Func<ModuleDefinition, IEnumerable<T>> getReferences)
    {
        if (!pe.IsClrDll())
            return [];

        try
        {
            using var stream = File.OpenRead(pe.Filepath);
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

sealed class PEModuleReferences(PE image) : IPrettyPrintable
{
    public IEnumerable<ModuleReference> ModuleReferences { get; } = ManagedReferences.Read(image,
        module => module.ModuleReferences.Where(reference => reference.Name.Length > 0));

    public void PrettyPrint()
    {
        Console.WriteLine($"[-] Module references listing for file : {image.Filepath}");
        foreach (var reference in ModuleReferences)
            Console.WriteLine($"-{reference.Name}");
        Console.WriteLine("[-] Import listing done");
    }
}

sealed class PEAssemblyReferences(PE image) : IPrettyPrintable
{
    public IEnumerable<AssemblyNameReference> AssemblyReferences { get; } =
        ManagedReferences.Read(image, module => module.AssemblyReferences);

    public void PrettyPrint()
    {
        Console.WriteLine($"[-] Assembly references listing for file : {image.Filepath}");
        using var resolver = new ManagedAssemblySearch(image.Filepath).CreateResolver();
        foreach (var reference in AssemblyReferences)
        {
            try
            {
                Console.WriteLine($"-{reference.Name} : {resolver.Resolve(reference)}");
            }
            catch (AssemblyResolutionException)
            {
                Console.WriteLine($"-{reference.Name}");
            }
        }
        Console.WriteLine("[-] Import listing done");
    }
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
        ModuleName = key.Name;
        Filepath = key.Filepath;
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

class ModuleEntries : Dictionary<ModuleCacheKey, PeDependencyItem>, IPrettyPrintable
{
    public void PrettyPrint()
    {
        foreach (var item in Values.OrderBy(module => module.SearchStrategy))
            Console.WriteLine($"[{item.SearchStrategy}] {item.ModuleName} : {item.Filepath} ");
    }
}

class PeDependencies : IPrettyPrintable
{
    public readonly PeDependencyItem Root;
    public readonly int MaxRecursion;
    public ModuleEntries GetModules { get; } = new();

    private readonly BinaryCache cache;
    private readonly ModuleResolver resolver;
    private readonly Queue<PeDependencyItem> pending = new();
    private readonly HashSet<string> expandedPaths = new(StringComparer.OrdinalIgnoreCase);

    public PeDependencies(BinaryCache cache, PE application, int recursionDepth)
    {
        this.cache = cache;
        resolver = new ModuleResolver(cache, application);
        MaxRecursion = recursionDepth;

        // Breadth-first discovery gives each file its shortest path before applying the depth limit.
        var rootKey = new ModuleCacheKey(Path.GetFileName(application.Filepath), application.Filepath);
        Root = AddModule(rootKey, ModuleSearchStrategy.ROOT, null);
        while (pending.Count > 0)
        {
            var item = pending.Dequeue();
            try
            {
                ResolveDirectImports(item, application);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[!] Unhandled exception occurred while processing \"{item.Filepath}\" (level {item.Depth})");
                Console.Error.WriteLine("Stacktrace:\n{0:s}\n", ex.StackTrace);
                Console.Error.WriteLine("Modules backtrace:");
                for (var parent = item.Parent; parent != null; parent = parent.Parent)
                    Console.Error.WriteLine(" - \"{0:s}\"", parent.Filepath);
                throw;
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

    private void ResolveDirectImports(PeDependencyItem item, PE application)
    {
        using var lease = item == Root ? null : cache.GetBinary(item.Filepath);
        var module = item == Root ? application : lease.Module;
        if (module == null)
            return;

        HashSet<ModuleCacheKey> imports = [];
        foreach (var import in module.GetImports())
            AddImport(import.Name, isRequired: !import.IsDelayLoad());

        foreach (var reference in ManagedReferences.ReadModuleImports(module))
            AddImport(reference.Name, isRequired: false, isManaged: true);

        void AddImport(string name, bool isRequired, bool isManaged = false)
        {
            using var resolved = resolver.ResolveImport(name, isRequired, item.Filepath, isManaged);
            if (resolved.Strategy == ModuleSearchStrategy.ApiSetWithoutHost)
                return;

            var key = new ModuleCacheKey(name, resolved.Module?.Filepath);
            if (imports.Add(key))
                item.Dependencies.Add(AddModule(key, resolved.Strategy, item));
        }
    }

    public void PrettyPrint() => Root.PrettyPrint();
}

static class Program
{
    private static void DumpUsage()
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
  -knowndll : dump the system's 32-bit and 64-bit known DLLs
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

    static void Main(string[] args)
    {
        Phlib.InitializePhLib();

        int depth = 0;
        bool help = false, json = false, useCache = false;
        string command = null;
        string manifest = null;
        var options = new OptionSet
        {
            { "h|help", _ => help = true },
            { "json", _ => json = true },
            { "cache", _ => useCache = true },
            { "d|depth=", (int value) => depth = value },
            { "wcpex=", value => manifest = value }
        };
        foreach (var name in new[] { "knowndll", "apisets", "apisetsdll", "manifest", "sxsentries",
            "imports", "exports", "assemblyrefs", "modulerefs", "chain", "modules" })
            options.Add(name, _ => command = name);

        var files = options.Parse(args);
        if (help || (command == null && manifest == null))
        {
            DumpUsage();
            return;
        }

        if (manifest != null)
        {
            using var stream = File.OpenRead(manifest);
            Console.WriteLine(SxsManifest.ReadManifest(stream));
            return;
        }
        if (command is "knowndll" or "apisets")
        {
            Print(command == "knowndll" ? new NtKnownDlls() : new NtApiSet());
            return;
        }
        if (files.Count == 0)
        {
            Console.Error.WriteLine($"[x] Command {command} needs to have a PE <FILE> argument");
            DumpUsage();
            return;
        }

        string path = files[0];
        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"[x] Could not find file {path} on disk");
            return;
        }

        // No CLI command displays checksum validity. Avoid scanning every byte on each import probe.
        using var cache = BinaryCache.Create(useCache, verifyChecksums: false);
        using var root = cache.GetBinary(path);
        if (root.Module is not { } pe)
        {
            Console.Error.WriteLine($"[x] Could not load file {path} as a PE");
            return;
        }

        if (command == "modules" && json)
        {
            Console.Error.WriteLine("Json output is not currently supported when dumping the dependency chain.");
            return;
        }

        Print(command switch
        {
            "apisetsdll" => new NtApiSet(pe),
            "manifest" => new PEManifest(pe),
            "sxsentries" => new SxsDependencies(pe),
            "imports" => new PEImports(pe),
            "exports" => new PEExports(pe),
            "assemblyrefs" => new PEAssemblyReferences(pe),
            "modulerefs" => new PEModuleReferences(pe),
            "chain" => new PeDependencies(cache, pe, depth),
            "modules" => new PeDependencies(cache, pe, depth).GetModules,
            _ => throw new ArgumentException($"Unknown command {command}")
        });

        void Print(IPrettyPrintable value)
        {
            if (json)
                Console.WriteLine(JsonConvert.SerializeObject(value, Formatting.Indented));
            else
                value.PrettyPrint();
        }
    }
}
