using Dependencies.ClrPh;
using Mono.Options;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Xml;

namespace Dependencies;

sealed class CommandOutput
{
    public bool Json { get; set; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        IncludeFields = true, // C++/CLI exposes import and export records as public fields.
        MaxDepth = 2048, // Allow over 1,000 dependency levels, each with an object and an array.
        WriteIndented = true
    };

    private void Print<T>(T data, Action<T> printText)
    {
        if (Json)
            Console.WriteLine(JsonSerializer.Serialize(data, JsonOptions));
        else
            printText(data);
    }

    public void KnownDlls() => Print(new { x64 = Phlib.GetKnownDlls(false), x86 = Phlib.GetKnownDlls(true) }, dlls =>
    {
        PrintList(64, Environment.SystemDirectory, dlls.x64);
        PrintList(32, Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), dlls.x86);

        static void PrintList(int bits, string folder, List<string> names)
        {
            Console.WriteLine($"[-] {bits}-bit KnownDlls : ");
            foreach (var name in names)
                Console.WriteLine($"  {Path.Combine(folder, name)}");
            Console.WriteLine();
        }
    });

    public void ApiSets(PeSnapshot image = null) =>
        Print(new { Schema = (image?.ApiSetSchema ?? Phlib.GetApiSetSchema()).GetAll() }, data =>
        {
            Console.WriteLine("[-] Api Sets Map : ");
            foreach (var pair in data.Schema)
                Console.WriteLine($"{pair.Key} -> [ {string.Join(",", pair.Value)} ]");
            Console.WriteLine();
        });

    public void Manifest(PeSnapshot image) => Print(new { image.Manifest }, data =>
    {
        Console.WriteLine($"[-] Manifest for file : {image.Filepath}");
        if (data.Manifest.Length == 0)
        {
            Console.WriteLine($"[x] No embedded pe manifest for file {image.Filepath}");
            return;
        }

        try
        {
            // Read through a stream to handle the byte order mark.
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(data.Manifest));
            Console.WriteLine(SxsManifest.ParseSxsManifest(stream, FindPe.GetTargetProcessor(image)));
        }
        catch (XmlException ex)
        {
            Console.Error.WriteLine($"[x] \"Malformed\" pe manifest for file {image.Filepath} : {data.Manifest}");
            Console.Error.WriteLine($"[x] Exception : {ex}");
        }
    });

    public void Imports(PeSnapshot image)
    {
        foreach (var dll in image.Imports)
        {
            var unreadable = dll.GetUnreadableEntryCount();
            if (unreadable > 0)
                Console.Error.WriteLine($"[!] {image.Filepath} has unreadable imports from {dll.Name} ({unreadable} of {dll.NumberOfEntries}).");
        }

        Print(new { image.Imports }, data =>
        {
            Console.WriteLine($"[-] Import listing for file : {image.Filepath}");
            foreach (var dll in data.Imports)
            {
                Console.WriteLine($"Import from module {dll.Name} :");
                foreach (var import in dll.ImportList)
                {
                    var symbol = import.ImportByOrdinal ? $"Ordinal_{import.Ordinal} " : $"Function {import.Name}";
                    Console.WriteLine($"\t {symbol}{(import.DelayImport ? " (Delay Import)" : "")}");
                }
            }
            Console.WriteLine("[-] Import listing done");
        });
    }

    public void Exports(PeSnapshot image) => Print(new { image.Exports }, data =>
    {
        Console.WriteLine($"[-] Export listing for file : {image.Filepath}");
        foreach (var export in data.Exports)
        {
            Console.WriteLine($"Export {export.Ordinal} :");
            Console.WriteLine($"\t Name : {export.Name}");
            Console.WriteLine($"\t VA : 0x{export.VirtualAddress:X}");
            if (export.ForwardedName.Length > 0)
                Console.WriteLine($"\t ForwardedName : {export.ForwardedName}");
        }
        Console.WriteLine("[-] Export listing done");
    });

    public void SxsEntries(PeSnapshot image) => Print(new { SxS = SxsManifest.GetSxsEntries(image) }, data =>
    {
        Console.WriteLine($"[-] sxs dependencies for executable : {image.Filepath}");
        if (data.SxS.HasError)
        {
            Console.WriteLine($"[x] Error while parsing sxs dependencies for executable : {image.Filepath}");
            return;
        }

        foreach (var entry in data.SxS)
        {
            if (entry.Path == SxsEntry.UnresolvedPath)
                Console.WriteLine($"  [x] {entry.Name} : {entry.Path}");
            else
                Console.WriteLine($"  [+] {entry.Name} : {Path.GetFullPath(entry.Path)}");
        }
    });

    public void ModuleReferences(PeSnapshot image) => Print(new { image.ModuleReferences }, data =>
    {
        Console.WriteLine($"[-] Module references listing for file : {image.Filepath}");
        foreach (var name in data.ModuleReferences)
            Console.WriteLine($"-{name}");
        Console.WriteLine("[-] Import listing done");
    });

    public void AssemblyReferences(BinaryCache cache, PeSnapshot image) => Print(new { image.AssemblyReferences }, data =>
    {
        Console.WriteLine($"[-] Assembly references listing for file : {image.Filepath}");
        var resolver = new ModuleResolver(cache, image);
        foreach (var reference in data.AssemblyReferences)
        {
            var assembly = resolver.ResolveAssembly(image, reference).Module;
            Console.WriteLine(assembly == null ? $"-{reference.Name}" : $"-{reference.Name} : {assembly.AssemblyFullName}");
        }
        Console.WriteLine("[-] Import listing done");
    });

    public void Modules(PeDependencies dependencies)
    {
        var modules = dependencies.Modules.OrderBy(m => m.Resolution.SearchOrder)
            .Select(m => new { m.ModuleName, m.Filepath, m.SearchStrategy });
        Print(new { Modules = modules }, data =>
        {
            foreach (var item in data.Modules)
                Console.WriteLine($"[{item.SearchStrategy}] {item.ModuleName} : {item.Filepath} ");
        });
    }

    public void Chain(PeDependencies dependencies) => Print(dependencies.Root, root => PrintNode(root, 0));

    private static void PrintNode(PeDependencyItem item, int depth)
    {
        var tabs = string.Concat(Enumerable.Repeat("|  ", depth));
        var delay = item.DelayImport ? " (DELAY_IMPORT)" : "";
        Console.WriteLine($"{tabs}├ {item.ModuleName} ({item.SearchStrategy}){delay} : {item.Filepath} ");
        foreach (var dependency in item.Dependencies)
            PrintNode(dependency, depth + 1);
    }
}

// The console's tree is a projection of the graph. Only the first occurrence of
// each file has children; all occurrences retain the importing edge's details.
sealed class PeDependencyItem(ModuleCacheKey key, Dependency dependency)
{
    internal ModuleCacheKey Key { get; } = key;
    internal ModuleResolution Resolution => dependency.Resolution;

    public string ModuleName => Key.Name;
    public string Filepath => Key.Filepath;
    public string SearchStrategy => Resolution.Strategy?.ToString() ??
        (Resolution.Status == ResolutionStatus.Missing ? "NOT_FOUND" : Resolution.Status.ToString());
    public bool DelayImport => dependency.Flags.HasFlag(ModuleFlag.DelayLoad);
    public List<PeDependencyItem> Dependencies { get; } = [];
}

sealed class PeDependencies
{
    private readonly Dictionary<(ModuleCacheKey, ResolutionStatus), PeDependencyItem> modules = [];

    public IEnumerable<PeDependencyItem> Modules => modules.Values;
    public PeDependencyItem Root { get; }

    public PeDependencies(BinaryCache cache, PeSnapshot application, int recursionDepth)
    {
        var graph = new DependencyGraph(cache, application, includeImplicitDependencies: false);
        Root = AddModule(graph.Root);
        var first = new Dictionary<PeSnapshot, PeDependencyItem> { [application] = Root };
        foreach (var result in graph.Analyze(application, recursionDepth))
        {
            if (result.Error != null)
                Console.Error.WriteLine($"[!] {result.Image.Filepath}: {result.Error}");

            var parent = first[result.Image];
            // The console format cannot distinguish two failed bindings (native
            // and managed) with the same name and failure reason.
            foreach (var import in result.Imports.DistinctBy(d => (d.Key.Module, d.Resolution.Strategy, d.Resolution.Status)))
            {
                var item = AddModule(import);
                parent.Dependencies.Add(item);
                if (import.Image != null)
                    first.TryAdd(import.Image, item);
            }
        }
    }

    private PeDependencyItem AddModule(Dependency import)
    {
        // Preserve the first spelling in the flat listing and the tree.
        var key = (import.Key.Module, import.Resolution.Status);
        if (modules.TryGetValue(key, out var existing))
            return new PeDependencyItem(existing.Key, import);

        var item = new PeDependencyItem(import.Key.Module, import);
        modules.Add(key, item);
        return item;
    }
}

static class Program
{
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
        Action<BinaryCache, PeSnapshot> Execute);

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
              -json : write JSON. Not supported with "-wcpex".
              -depth DEPTH : limit recursion depth when analysing loaded modules or dependency chain. Default value is infinite.
              -apisets : dump the system's ApiSet schema (api set dll -> host dll)
              -knowndll : dump the system's 32-bit and 64-bit known DLLs
              -wcpex WCPEX : decompress DCM manifest
            {descriptions}
            """);
    }

    static void Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        Phlib.InitializePhLib();

        var output = new CommandOutput();
        var depth = DependencyGraph.UnlimitedDepth;
        const PeReadOptions manifestOptions = PeReadOptions.Manifest | PeReadOptions.ManagedReferences;
        FileCommand[] fileCommands =
        [
            new("apisetsdll", PeReadOptions.ApiSetSchema, "dump the ApiSet schema from apisetschema <FILE> (api set dll -> host dll)",
                (_, pe) => output.ApiSets(pe)),
            new("manifest", manifestOptions, "dump <FILE> embedded manifest, if it exists.", (_, pe) => output.Manifest(pe)),
            new("sxsentries", manifestOptions, "dump all of <FILE>'s sxs dependencies.", (_, pe) => output.SxsEntries(pe)),
            new("imports", PeReadOptions.Imports, "dump <FILE> imports", (_, pe) => output.Imports(pe)),
            new("exports", PeReadOptions.Exports, "dump <FILE> exports", (_, pe) => output.Exports(pe)),
            new("assemblyrefs", PeReadOptions.ManagedReferences,
                "list managed references and their resolved identities.\n" +
                "                         With -json, show each requested name, version and Windows Runtime flag.",
                output.AssemblyReferences),
            new("modulerefs", PeReadOptions.ManagedReferences, "list module names from CLR metadata, including P/Invoke targets.",
                (_, pe) => output.ModuleReferences(pe)),
            new("modules", PeReadOptions.Dependencies, "list native modules and managed assemblies for <FILE>",
                (cache, pe) => output.Modules(new PeDependencies(cache, pe, depth))),
            new("chain", PeReadOptions.Dependencies, "dump the native and managed dependency chain for <FILE>",
                (cache, pe) => output.Chain(new PeDependencies(cache, pe, depth)))
        ];

        bool help = false;
        string command = null;
        string manifestPath = null;
        var options = new OptionSet
        {
            { "h|help", _ => help = true },
            { "json", _ => output.Json = true },
            { "d|depth=", (int value) => depth = value },
            // Accept -wcpex=FILE or a positional file without consuming a following -json as the path.
            { "wcpex:", value => { command = "wcpex"; manifestPath = value; } },
            { "knowndll", _ => command = "knowndll" },
            { "apisets", _ => command = "apisets" }
        };
        foreach (var fileCommand in fileCommands)
            options.Add(fileCommand.Name, _ => command = fileCommand.Name);

        var separator = Array.IndexOf(args, "--");
        var files = options.Parse(separator < 0 ? args : args[..separator]);
        if (files.FirstOrDefault(arg => arg.StartsWith('-')) is { } unknown)
        {
            Console.Error.WriteLine($"[x] Unknown option: {unknown}");
            Environment.ExitCode = 1;
            return;
        }
        if (separator >= 0)
            files.AddRange(args[(separator + 1)..]);

        if (help || command == null)
        {
            DumpUsage(fileCommands);
            return;
        }

        if (command == "wcpex" && output.Json)
        {
            Console.Error.WriteLine("[x] -json is not supported with -wcpex.");
            Environment.ExitCode = 1;
            return;
        }
        if (command == "knowndll")
        {
            output.KnownDlls();
            return;
        }
        if (command == "apisets")
        {
            output.ApiSets();
            return;
        }
        var path = manifestPath ?? files.FirstOrDefault();
        if (path == null)
        {
            Console.Error.WriteLine($"[x] Command {command} requires a <FILE> argument");
            DumpUsage(fileCommands);
            return;
        }

        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"[x] Could not find file {path} on disk");
            return;
        }

        if (command == "wcpex")
        {
            using var stream = File.OpenRead(path);
            Console.WriteLine(SxsManifest.ReadManifest(stream));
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

        selected.Execute(cache, pe);
    }
}
