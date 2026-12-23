using Dependencies.ClrPh;
using System.Text.Json;
using System.Xml;

namespace Dependencies;

sealed class CommandOutput(bool json)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        IncludeFields = true, // C++/CLI exposes import and export records as public fields.
        MaxDepth = 2048, // Allow over 1,000 dependency levels, each with an object and an array.
        WriteIndented = true
    };

    private void Print<T>(T data, Action<T> printText)
    {
        if (json)
            Console.WriteLine(JsonSerializer.Serialize(data, JsonOptions));
        else
            printText(data);
    }

    public static void Warn(DependencyResult result) =>
        Console.Error.WriteLine($"[!] {result.Image.Filepath}: {result.Error}");

    public static void DecompressManifest(string path)
    {
        using var stream = File.OpenRead(path);
        Console.WriteLine(SxsManifest.ReadManifest(stream));
    }

    public void PrintKnownDlls() => Print(new { x64 = KnownDlls.Native.Order(), x86 = KnownDlls.Wow64.Order() }, dlls =>
    {
        PrintList(64, Environment.SystemDirectory, dlls.x64);
        PrintList(32, Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), dlls.x86);

        static void PrintList(int bits, string folder, IEnumerable<string> names)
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
            Console.WriteLine($"Error: No embedded pe manifest for file {image.Filepath}");
            return;
        }

        try
        {
            Console.WriteLine(SxsManifest.ParseSxsManifest(data.Manifest, FindPe.GetTargetProcessor(image)));
        }
        catch (XmlException ex)
        {
            Console.Error.WriteLine($"Error: \"Malformed\" pe manifest for file {image.Filepath} : {data.Manifest}");
            Console.Error.WriteLine($"Error: Exception : {ex}");
        }
    });

    public void Imports(PeSnapshot image)
    {
        foreach (var dll in image.Imports)
        {
            var unreadable = dll.GetUnreadableEntryCount();
            if (unreadable > 0)
                Console.Error.WriteLine($"Error: {image.Filepath} has unreadable imports from {dll.Name} ({unreadable} of {dll.NumberOfEntries}).");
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
            Console.WriteLine($"Error: error while parsing sxs dependencies for executable : {image.Filepath}");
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
        Console.WriteLine("[-] Module references listing done");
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
        Console.WriteLine("[-] Assembly references listing done");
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
