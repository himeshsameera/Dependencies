using System.Reflection;

namespace Dependencies;

internal sealed record AssemblySearchPaths(string[] Directories, string TargetProcessor, Version FrameworkVersion = null,
    IReadOnlyList<(string Directory, string Prefix)> GacDirectories = null,
    IReadOnlyDictionary<string, string> RuntimeAssets = null);

internal sealed class ManagedAssemblySearch
{
    private readonly DotNetRuntime dotnet = new();
    private readonly BinaryCache cache;
    private readonly string applicationDirectory;
    private readonly AssemblySearchPaths localOnly;
    private readonly Dictionary<PeSnapshot, AssemblySearchPaths> importerPaths = [];
    private readonly Lazy<AssemblySearchPaths> search;
    private readonly Lazy<List<BindingRedirect>> redirects;

    public string TargetProcessor { get; }

    public ManagedAssemblySearch(BinaryCache cache, PeSnapshot image)
    {
        this.cache = cache;
        applicationDirectory = Path.GetDirectoryName(image.Filepath);
        // A missing runtime configuration does not erase a fixed PE architecture.
        localOnly = new([], image.IsAnyCpu ? null : image.Processor);
        TargetProcessor = FindPe.GetTargetProcessor(image, dotnet);
        // Defer framework and binding-policy reads until a managed reference needs them.
        search = new(() => dotnet.GetPaths(image, TargetProcessor)
            ?? FindPe.GetFrameworkPaths(image, TargetProcessor)
            ?? DotNetRuntime.GetStandalonePaths(image, localOnly), isThreadSafe: false);
        redirects = new(() => BindingRedirect.Read(image.Filepath + ".config"), isThreadSafe: false);
    }

    public string GetFrameworkProbeDirectory(PeSnapshot importer, string name) =>
        FindPe.GetFrameworkProbeDirectory(importer, name, TargetProcessor, dotnet);

    public PeSnapshot Resolve(ManagedAssemblyReference reference, PeSnapshot importer = null)
    {
        if (search.Value is { } paths)
            return Resolve(reference, paths);
        if (importer == null)
            return Resolve(reference, localOnly);

        // A native host may have no runtime information. Use the importer's Framework
        // version while keeping the host's architecture and application directory.
        if (!importerPaths.TryGetValue(importer, out paths))
        {
            paths = FindPe.GetFrameworkPaths(importer, TargetProcessor) ?? localOnly;
            importerPaths.Add(importer, paths);
        }
        return Resolve(reference, paths);
    }

    // Probe only the target's files. The analyzer's working directory and runtime
    // can contain assemblies with the same names but different implementations.
    private PeSnapshot Resolve(ManagedAssemblyReference reference, AssemblySearchPaths paths)
    {
        var name = reference.Name;
        if (!ManagedMetadata.IsFileName(name))
            return null;

        string[] filenames = reference.IsWindowsRuntime
            ? [name + ".winmd", name + ".dll"] : [name + ".dll", name + ".exe"];
        var (identity, unifyRuntime) = GetFrameworkBinding(reference, paths.FrameworkVersion);

        // A package can ship a portable stub beside the app and its Windows implementation under runtimes/.
        if (paths.RuntimeAssets is { } assets)
        {
            foreach (var filename in filenames)
            {
                if (assets.TryGetValue(filename, out var path) && LoadCandidate(path) is { } implementation)
                    return implementation;
            }
        }
        if (identity == null && Probe(applicationDirectory) is { } local)
            return local;

        foreach (var directory in paths.Directories)
        {
            if (Probe(directory, unifyRuntime) is { } runtime)
                return runtime;
        }

        if (identity == null)
            return null; // Already probed the application directory.

        // Strong-named Framework references probe private files after the GAC.
        if (paths.GacDirectories is { } gacDirectories)
        {
            var folder = $"{identity.Version}_{identity.Culture}_{identity.PublicKeyToken}";
            foreach (var (directory, prefix) in gacDirectories)
            {
                if (Probe(Path.Combine(directory, name, prefix + folder)) is { } candidate)
                    return candidate;
            }
        }
        return Probe(applicationDirectory);

        PeSnapshot Probe(string directory, bool unify = false)
        {
            foreach (var filename in filenames)
            {
                if (LoadCandidate(Path.Combine(directory, filename), unify) is { } candidate)
                    return candidate;
            }
            return null;
        }

        PeSnapshot LoadCandidate(string path, bool unify = false)
        {
            var candidate = cache.GetBinary(path);
            return Matches(candidate, reference, paths, identity, unify) ? candidate : null;
        }
    }

    private (AssemblyIdentity Identity, bool UnifyRuntime) GetFrameworkBinding(ManagedAssemblyReference reference, Version framework)
    {
        if (framework == null || reference.StrongName is not { } identity)
            return (null, false);

        // The application's binding policy also governs transitive Framework references.
        var redirect = redirects.Value.Find(rule => rule.Matches(reference.Name, identity, framework));
        if (redirect == null)
            return (identity, framework.Major == 4);

        // Explicit redirects disable unification. Keep the requested identity intact for metadata output.
        var redirected = new AssemblyName(identity.FullName) { Version = redirect.Target };
        return (AssemblyIdentity.From(redirected), false);
    }

    private static bool Matches(PeSnapshot candidate, ManagedAssemblyReference reference, AssemblySearchPaths paths,
        AssemblyIdentity identity, bool unify)
    {
        if (!string.Equals(candidate?.AssemblyName, reference.Name, StringComparison.OrdinalIgnoreCase) ||
            (paths.TargetProcessor != null && !candidate.SupportsProcessor(paths.TargetProcessor, allowAnyCpu: true)))
            return false;

        // Modern .NET can satisfy an AssemblyRef with a newer version, but cannot downgrade it.
        if (paths.FrameworkVersion == null)
            return candidate.AssemblyVersion >= reference.Version;

        return identity == null ||
            string.Equals(candidate.AssemblyFullName, identity.FullName, StringComparison.OrdinalIgnoreCase) ||
            (unify && identity.CanUnifyWith(candidate.StrongName));
    }
}
