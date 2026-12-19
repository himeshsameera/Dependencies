using Dependencies.ClrPh;
using Mono.Options;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;

namespace Dependencies;

interface IPrettyPrintable
{
    void PrettyPrint();
}

sealed class NtKnownDlls : IPrettyPrintable
{
    // Keep the existing JSON keys for consumers of -knowndll.
    [JsonPropertyName("x64")] public List<string> Native { get; } = Phlib.GetKnownDlls(false);
    [JsonPropertyName("x86")] public List<string> X86 { get; } = Phlib.GetKnownDlls(true);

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

sealed class NtApiSet(PeSnapshot image = null) : IPrettyPrintable
{
    public IReadOnlyList<KeyValuePair<string, ApiSetTarget>> Schema { get; } =
        (image?.ApiSetSchema ?? Phlib.GetApiSetSchema()).GetAll();

    public void PrettyPrint()
    {
        Console.WriteLine("[-] Api Sets Map : ");
        foreach (var pair in Schema)
            Console.WriteLine($"{pair.Key} -> [ {string.Join(",", pair.Value)} ]");
        Console.WriteLine();
    }
}

sealed class PEManifest(PeSnapshot image) : IPrettyPrintable
{
    public string Manifest => image.Manifest;

    public void PrettyPrint()
    {
        Console.WriteLine($"[-] Manifest for file : {image.Filepath}");
        if (Manifest.Length == 0)
        {
            Console.WriteLine($"[x] No embedded pe manifest for file {image.Filepath}");
            return;
        }

        try
        {
            // Read through a stream to handle the byte order mark.
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Manifest));
            Console.WriteLine(SxsManifest.ParseSxsManifest(stream, FindPe.GetTargetProcessor(image)));
        }
        catch (XmlException ex)
        {
            Console.Error.WriteLine($"[x] \"Malformed\" pe manifest for file {image.Filepath} : {Manifest}");
            Console.Error.WriteLine($"[x] Exception : {ex}");
        }
    }
}

sealed class PEImports(PeSnapshot image) : IPrettyPrintable
{
    public IReadOnlyList<PeImportDll> Imports { get; } = image.Imports;

    public void PrettyPrint()
    {
        Console.WriteLine($"[-] Import listing for file : {image.Filepath}");
        foreach (var dll in Imports)
        {
            Console.WriteLine($"Import from module {dll.Name} :");
            foreach (var import in dll.ImportList)
            {
                var symbol = import.ImportByOrdinal ? $"Ordinal_{import.Ordinal} " : $"Function {import.Name}";
                Console.WriteLine($"\t {symbol}{(import.DelayImport ? " (Delay Import)" : "")}");
            }
        }
        Console.WriteLine("[-] Import listing done");
    }
}

sealed class PEExports(PeSnapshot image) : IPrettyPrintable
{
    public IReadOnlyList<PeExport> Exports { get; } = image.Exports;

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

sealed class SxsDependencies(PeSnapshot image) : IPrettyPrintable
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

sealed class PEModuleReferences(PeSnapshot image) : IPrettyPrintable
{
    public IReadOnlyList<string> ModuleReferences { get; } = image.ModuleReferences;

    public void PrettyPrint()
    {
        Console.WriteLine($"[-] Module references listing for file : {image.Filepath}");
        foreach (var name in ModuleReferences)
            Console.WriteLine($"-{name}");
        Console.WriteLine("[-] Import listing done");
    }
}

sealed class PEAssemblyReferences(BinaryCache cache, PeSnapshot image) : IPrettyPrintable
{
    public IReadOnlyList<ManagedAssemblyReference> AssemblyReferences { get; } = image.AssemblyReferences;

    public void PrettyPrint()
    {
        Console.WriteLine($"[-] Assembly references listing for file : {image.Filepath}");
        var resolver = new ManagedAssemblySearch(cache, image);
        foreach (var reference in AssemblyReferences)
        {
            var assembly = resolver.Resolve(reference);
            Console.WriteLine(assembly == null ? $"-{reference.Name}" : $"-{reference.Name} : {assembly.AssemblyFullName}");
        }
        Console.WriteLine("[-] Import listing done");
    }
}

sealed class PeDependencyItem
{
    public string ModuleName => Key.Name;
    public string Filepath => Key.Filepath;
    public readonly ModuleSearchStrategy SearchStrategy;
    public List<PeDependencyItem> Dependencies { get; } = [];

    internal ModuleCacheKey Key { get; }
    internal PeDependencyItem Parent { get; }
    internal int Depth { get; }

    public PeDependencyItem(ModuleCacheKey key, ModuleSearchStrategy strategy, PeDependencyItem parent = null)
    {
        Key = key;
        SearchStrategy = strategy;
        Parent = parent;
        Depth = parent == null ? 0 : parent.Depth + 1;
    }

    public void PrettyPrint(int level = 0)
    {
        var tabs = string.Concat(Enumerable.Repeat("|  ", level));
        Console.WriteLine($"{tabs}├ {ModuleName} ({SearchStrategy}) : {Filepath} ");
        foreach (var dependency in Dependencies)
            dependency.PrettyPrint(level + 1);
    }
}

sealed class ModuleEntries : Dictionary<(ModuleCacheKey Module, bool ArchitectureMismatch), PeDependencyItem>, IPrettyPrintable
{
    public void PrettyPrint()
    {
        foreach (var item in Values.OrderBy(module => module.SearchStrategy))
            Console.WriteLine($"[{item.SearchStrategy}] {item.ModuleName} : {item.Filepath} ");
    }
}

sealed class PeDependencies : IPrettyPrintable
{
    public readonly PeDependencyItem Root;
    public readonly int MaxRecursion;
    internal ModuleEntries Modules { get; } = new();
    // Keep the original JSON keys unless two failures share the same name and null path.
    public Dictionary<string, PeDependencyItem> GetModules => Modules.ToDictionary(
        pair => pair.Key.ArchitectureMismatch && Modules.ContainsKey((pair.Key.Module, false))
            ? $"{pair.Key.Module} [{pair.Value.SearchStrategy}]" : pair.Key.Module.ToString(),
        pair => pair.Value);

    private readonly BinaryCache cache;
    private readonly ModuleResolver resolver;

    public PeDependencies(BinaryCache cache, PeSnapshot application, int recursionDepth)
    {
        this.cache = cache;
        resolver = new ModuleResolver(cache, application);
        MaxRecursion = recursionDepth;

        var rootKey = new ModuleCacheKey(Path.GetFileName(application.Filepath), application.Filepath);
        Root = AddModule(rootKey, ModuleSearchStrategy.ROOT, null);
        var traversal = DependencyTraversal.BreadthFirst(Root, recursionDepth, node => node.Filepath, node => node.Dependencies);
        foreach (var item in traversal)
        {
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
                throw;
            }
        }
    }

    private PeDependencyItem AddModule(ModuleCacheKey key, ModuleSearchStrategy strategy, PeDependencyItem parent)
    {
        var lookup = (key, strategy == ModuleSearchStrategy.ArchitectureMismatch);
        if (Modules.TryGetValue(lookup, out var existing))
        {
            // A repeated file can be reached by a different search strategy, including a cycle to the root.
            return existing.SearchStrategy == strategy ? existing : new PeDependencyItem(existing.Key, strategy);
        }

        // Keep the module list and repeated references as leaves, separate from the expandable tree.
        var reference = new PeDependencyItem(key, strategy);
        Modules.Add(lookup, reference);
        return reference.Filepath == null ? reference : new PeDependencyItem(key, strategy, parent);
    }

    private void ResolveDirectImports(PeDependencyItem item)
    {
        var module = cache.GetBinary(item.Filepath);
        if (module == null)
            return;

        HashSet<(ModuleCacheKey, ModuleSearchStrategy)> imports = [];
        foreach (var import in module.Imports)
            AddImport(import.Name, isRequired: !import.IsDelayLoad());

        foreach (var name in module.GetExternalModules(resolver.Processor))
            AddImport(name, isRequired: false, isManaged: true);

        void AddImport(string name, bool isRequired, bool isManaged = false)
        {
            var resolved = resolver.ResolveImport(name, isRequired, item.Filepath, isManaged);
            if (resolved.IsMissingOptionalImport)
                return;

            var key = new ModuleCacheKey(name, resolved.Filepath);
            if (imports.Add((key, resolved.Strategy)))
                item.Dependencies.Add(AddModule(key, resolved.Strategy, item));
        }
    }

    public void PrettyPrint() => Root.PrettyPrint();
}

static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        IncludeFields = true, // C++/CLI exposes import and export records as public fields.
        MaxDepth = 2048, // Allow over 1,000 dependency levels, each with an object and an array.
        WriteIndented = true
    };

    private static bool IsNewExecutable(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            Span<byte> dosHeader = stackalloc byte[64];
            file.ReadExactly(dosHeader);
            if (!dosHeader.StartsWith("MZ"u8))
                return false;

            var offset = BinaryPrimitives.ReadInt32LittleEndian(dosHeader[0x3c..]);
            if (offset < dosHeader.Length || offset > file.Length - 2)
                return false;

            file.Position = offset;
            return file.ReadByte() == 'N' && file.ReadByte() == 'E';
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private sealed record FileCommand(string Name, PeReadOptions ReadOptions, string Help,
        Func<BinaryCache, PeSnapshot, IPrettyPrintable> Execute, bool SupportsJson = true);

    private static void DumpUsage(FileCommand[] commands)
    {
        var choices = string.Join(" | ", commands.Select(c => $"-{c.Name} <FILE>"));
        var descriptions = string.Join("\n", commands.Select(c => $"  -{c.Name} <FILE> : {c.Help}"));
        Console.WriteLine($"""
            Command line tool for dumping dependencies and various utilities.

            Usage : Dependencies.exe [-h] [-json] [-depth DEPTH] [-apisets | -knowndll | -wcpex WCPEX | {choices}]

            Exactly one command must be specified.

            Options :
              -h, -help : display this help
              -json : activate json output.
              -depth DEPTH : limit recursion depth when analysing loaded modules or dependency chain. Default value is infinite.
              -apisets : dump the system's ApiSet schema (api set dll -> host dll)
              -knowndll : dump the system's 32-bit and 64-bit known DLLs
              -wcpex WCPEX : decompress DCM manifest
            {descriptions}
            """);
    }

    static void Main(string[] args)
    {
        Phlib.InitializePhLib();

        var depth = DependencyTraversal.UnlimitedDepth;
        const PeReadOptions manifestOptions = PeReadOptions.Manifest | PeReadOptions.ManagedReferences;
        FileCommand[] fileCommands =
        [
            new("apisetsdll", PeReadOptions.ApiSetSchema, "dump the ApiSet schema from apisetschema <FILE> (api set dll -> host dll)",
                (_, pe) => new NtApiSet(pe)),
            new("manifest", manifestOptions, "dump <FILE> embedded manifest, if it exists.", (_, pe) => new PEManifest(pe)),
            new("sxsentries", manifestOptions, "dump all of <FILE>'s sxs dependencies.", (_, pe) => new SxsDependencies(pe)),
            new("imports", PeReadOptions.Imports, "dump <FILE> imports", (_, pe) => new PEImports(pe)),
            new("exports", PeReadOptions.Exports, "dump <FILE> exports", (_, pe) => new PEExports(pe)),
            new("assemblyrefs", PeReadOptions.ManagedReferences,
                "list managed references and their resolved identities.\n" +
                "                         With -json, show each requested name, version and Windows Runtime flag.",
                (cache, pe) => new PEAssemblyReferences(cache, pe)),
            new("modulerefs", PeReadOptions.ManagedReferences, "list module names from CLR metadata, including P/Invoke targets.",
                (_, pe) => new PEModuleReferences(pe)),
            new("modules", PeReadOptions.Dependencies, "dump <FILE> resolved modules",
                (cache, pe) => new PeDependencies(cache, pe, depth).Modules, SupportsJson: false),
            new("chain", PeReadOptions.Dependencies, "dump <FILE> whole dependency chain",
                (cache, pe) => new PeDependencies(cache, pe, depth))
        ];

        bool help = false, json = false;
        string command = null;
        string manifest = null;
        var options = new OptionSet
        {
            { "h|help", _ => help = true },
            { "json", _ => json = true },
            { "cache", _ => { } }, // Accept older command lines. All analyses now use memory only.
            { "d|depth=", (int value) => depth = value },
            { "wcpex=", value => manifest = value },
            { "knowndll", _ => command = "knowndll" },
            { "apisets", _ => command = "apisets" }
        };
        foreach (var fileCommand in fileCommands)
            options.Add(fileCommand.Name, _ => command = fileCommand.Name);

        var files = options.Parse(args);
        if (help || (command == null && manifest == null))
        {
            DumpUsage(fileCommands);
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
            DumpUsage(fileCommands);
            return;
        }

        var path = files[0];
        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"[x] Could not find file {path} on disk");
            return;
        }

        var selected = fileCommands.Single(c => c.Name == command);
        var cache = new BinaryCache(selected.ReadOptions, manifestRoot: path);
        if (cache.GetBinary(path) is not { } pe)
        {
            if (IsNewExecutable(path))
            {
                Console.Error.WriteLine($"[x] Unsupported 16-bit NE (New Executable) file: {path}");
                Environment.ExitCode = 1;
            }
            else
                Console.Error.WriteLine($"[x] Could not load file {path} as a PE");
            return;
        }

        if (json && !selected.SupportsJson)
        {
            Console.Error.WriteLine("Json output is not currently supported when dumping the dependency chain.");
            return;
        }

        if (command == "imports")
        {
            foreach (var dll in pe.Imports)
            {
                var unreadable = dll.GetUnreadableEntryCount();
                if (unreadable > 0)
                    Console.Error.WriteLine($"[!] {pe.Filepath} has unreadable imports from {dll.Name} ({unreadable} of {dll.NumberOfEntries}).");
            }
        }

        Print(selected.Execute(cache, pe));

        void Print(IPrettyPrintable value)
        {
            if (json)
                Console.WriteLine(JsonSerializer.Serialize(value, value.GetType(), JsonOptions));
            else
                value.PrettyPrint();
        }
    }
}
