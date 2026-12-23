using CommandLine;
using CommandLine.Text;
using Dependencies.ClrPh;
using System.Buffers.Binary;
using System.Text;

[assembly: System.Reflection.AssemblyCopyright("")]
[assembly: AssemblyUsage("Console tool for dumping dependencies and various utilities.")]

namespace Dependencies;

static class Program
{
    private const PeReadOptions ManifestOptions = PeReadOptions.Manifest | PeReadOptions.ManagedReferences;

    static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var result = Parser.Default.ParseArguments<ApiSets, KnownDlls, Wcpex, ApiSetsDll, Manifest, SxsEntries,
            Imports, Exports, AssemblyRefs, ModuleRefs, Modules, Chain>(args.Length == 0 ? ["--help"] : args);

        if (result.Value is not Command command)
            return result.Errors.IsHelp() || result.Errors.IsVersion() ? 0 : 1;

        try
        {
            Phlib.InitializePhLib();
            command.Execute();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private abstract class Command
    {
        public abstract void Execute();
    }

    private abstract class OutputCommand : Command
    {
        [Option("json", HelpText = "Write JSON instead of text.")]
        public bool Json { get; set; }

        protected CommandOutput Output => new(Json);
    }

    private abstract class PeCommand : OutputCommand
    {
        [Value(0, MetaName = "file", Required = true, HelpText = "Executable or DLL to inspect.")]
        public string FilePath { get; set; }

        protected PeSnapshot Read(PeReadOptions options) => ReadWithCache(options).Image;

        protected (BinaryCache Cache, PeSnapshot Image) ReadWithCache(PeReadOptions options)
        {
            if (!File.Exists(FilePath))
                throw new FileNotFoundException($"Could not find file {FilePath} on disk");

            var cache = new BinaryCache(options, manifestRoot: FilePath);
            if (cache.GetBinary(FilePath) is { } image)
                return (cache, image);

            throw new BadImageFormatException($"Could not load file {FilePath} as a PE");
        }
    }

    private abstract class AnalysisCommand : PeCommand
    {
        [Option("depth", Default = DependencyGraph.UnlimitedDepth,
            HelpText = "Levels to analyze. 1 lists direct dependencies; 0 means unlimited.")]
        public int Depth { get; set; }

        protected PeDependencies Analyze()
        {
            ArgumentOutOfRangeException.ThrowIfNegative(Depth);
            var (cache, image) = ReadWithCache(PeReadOptions.Dependencies);
            return new PeDependencies(cache, image, Depth, CommandOutput.Warn);
        }
    }

    [Verb("apisets", HelpText = "Show the system API set schema.")]
    private sealed class ApiSets : OutputCommand
    {
        public override void Execute() => Output.ApiSets();
    }

    [Verb("knowndll", HelpText = "List the system's 32-bit and 64-bit known DLLs.")]
    private sealed class KnownDlls : OutputCommand
    {
        public override void Execute() => Output.PrintKnownDlls();
    }

    [Verb("wcpex", HelpText = "Decompress a DCM manifest and print the XML.")]
    private sealed class Wcpex : Command
    {
        [Value(0, MetaName = "file", Required = true, HelpText = "Manifest to decompress.")]
        public string FilePath { get; set; }

        public override void Execute() => CommandOutput.DecompressManifest(FilePath);
    }

    [Verb("apisetsdll", HelpText = "Show the API set schema from a DLL.")]
    private sealed class ApiSetsDll : PeCommand
    {
        public override void Execute() => Output.ApiSets(Read(PeReadOptions.ApiSetSchema));
    }

    [Verb("manifest", HelpText = "Show the embedded manifest.")]
    private sealed class Manifest : PeCommand
    {
        public override void Execute() => Output.Manifest(Read(ManifestOptions));
    }

    [Verb("sxsentries", HelpText = "List side-by-side dependencies.")]
    private sealed class SxsEntries : PeCommand
    {
        public override void Execute() => Output.SxsEntries(Read(ManifestOptions));
    }

    [Verb("imports", HelpText = "List native imports.")]
    private sealed class Imports : PeCommand
    {
        public override void Execute() => Output.Imports(Read(PeReadOptions.Imports));
    }

    [Verb("exports", HelpText = "List native exports.")]
    private sealed class Exports : PeCommand
    {
        public override void Execute() => Output.Exports(Read(PeReadOptions.Exports));
    }

    [Verb("assemblyrefs", HelpText = "List resolved assemblies, or requested names, versions and Windows Runtime flags in JSON.")]
    private sealed class AssemblyRefs : PeCommand
    {
        public override void Execute()
        {
            var (cache, image) = ReadWithCache(PeReadOptions.ManagedReferences);
            Output.AssemblyReferences(cache, image);
        }
    }

    [Verb("modulerefs", HelpText = "List CLR module references, including P/Invoke targets.")]
    private sealed class ModuleRefs : PeCommand
    {
        public override void Execute() => Output.ModuleReferences(Read(PeReadOptions.ManagedReferences));
    }

    [Verb("modules", HelpText = "List native modules and managed assemblies.")]
    private sealed class Modules : AnalysisCommand
    {
        public override void Execute() => Output.Modules(Analyze());
    }

    [Verb("chain", HelpText = "Show the native and managed dependency tree.")]
    private sealed class Chain : AnalysisCommand
    {
        public override void Execute() => Output.Chain(Analyze());
    }
}
