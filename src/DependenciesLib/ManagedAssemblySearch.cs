using Microsoft.Win32;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dependencies;

public sealed class ManagedAssemblySearch
{
    private sealed record SearchPaths(string[] Directories, string TargetProcessor, Version FrameworkVersion = null,
        IReadOnlyList<(string Directory, string Prefix)> GacDirectories = null,
        IReadOnlyDictionary<string, string> RuntimeAssets = null);

    private readonly BinaryCache cache;
    private readonly string applicationDirectory;
    private readonly SearchPaths localOnly;
    private readonly Lazy<string> targetProcessor;
    private readonly Lazy<SearchPaths> search;
    private readonly Lazy<List<BindingRedirect>> redirects;

    public ManagedAssemblySearch(BinaryCache cache, PeSnapshot image)
    {
        this.cache = cache;
        var root = new FileInfo(image.Filepath);
        applicationDirectory = root.DirectoryName;
        // A missing runtime configuration does not erase a fixed PE architecture.
        localOnly = new([], image.IsAnyCpu ? null : image.Processor);
        // Defer configuration reads until a managed reference needs them.
        targetProcessor = new(() => FindPe.GetTargetProcessor(image), isThreadSafe: false);
        search = new(() => GetSearchPaths(root, image), isThreadSafe: false);
        redirects = new(() => BindingRedirect.Read(root.FullName + ".config"), isThreadSafe: false);
    }

    public IEnumerable<(ManagedAssemblyReference Reference, PeSnapshot Assembly)> ResolveReferences(PeSnapshot importer)
    {
        // A native host may have no runtime information. Use the importer's Framework
        // version while keeping the host's architecture and application directory.
        var paths = search.Value;
        var processor = paths?.TargetProcessor ?? targetProcessor.Value;
        if (paths == null && GetFrameworkVersion(importer, processor) is { } version)
            paths = GetFrameworkPaths(processor, version);
        foreach (var reference in importer.GetAssemblyReferences(processor))
            yield return (reference, Resolve(reference, paths ?? localOnly));
    }

    public PeSnapshot Resolve(ManagedAssemblyReference reference) => Resolve(reference, search.Value ?? localOnly);

    // Probe only the target's files. The analyzer's working directory and runtime
    // can contain assemblies with the same names but different implementations.
    private PeSnapshot Resolve(ManagedAssemblyReference reference, SearchPaths paths)
    {
        var name = reference.Name;
        if (!ManagedMetadata.IsFileName(name))
            return null;

        string[] filenames = reference.IsWindowsRuntime
            ? [name + ".winmd", name + ".dll"] : [name + ".dll", name + ".exe"];
        var (directories, processor, version, gacDirectories, assets) = paths;
        var identity = version == null ? null : reference.StrongName;
        // A package can ship a portable stub beside the app and its Windows implementation under runtimes/.
        if (assets != null)
        {
            foreach (var filename in filenames)
            {
                if (assets.TryGetValue(filename, out var path) && LoadCandidate(path) is { } implementation)
                    return implementation;
            }
        }
        if (identity == null && Probe(applicationDirectory) is { } local)
            return local;

        // The application's binding policy also governs transitive Framework references.
        // Keep the requested identity intact for metadata output.
        var redirect = identity == null ? null : redirects.Value.Find(rule => rule.Matches(name, identity, version));
        if (redirect != null)
            identity = AssemblyIdentity.From(new AssemblyName(identity.FullName) { Version = redirect.Target });

        // Apply CLR 4 unification only to runtime assemblies without explicit redirects.
        foreach (var directory in directories)
        {
            if (Probe(directory, unify: version?.Major == 4 && redirect == null) is { } runtime)
                return runtime;
        }

        if (gacDirectories != null && identity != null)
        {
            var folder = $"{identity.Version}_{identity.Culture}_{identity.PublicKeyToken}";
            foreach (var (directory, prefix) in gacDirectories)
            {
                if (Probe(Path.Combine(directory, name, prefix + folder)) is { } candidate)
                    return candidate;
            }
        }
        // Strong-named Framework references probe private files after the GAC.
        return identity == null ? null : Probe(applicationDirectory);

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
            if (!string.Equals(candidate?.AssemblyName, name, StringComparison.OrdinalIgnoreCase) ||
                (processor != null && !candidate.SupportsProcessor(processor, allowAnyCpu: true)))
                return null;

            // Modern .NET can satisfy an AssemblyRef with a newer version, but cannot downgrade it.
            if (version == null && candidate.AssemblyVersion < reference.Version)
                return null;

            return identity == null || string.Equals(candidate.AssemblyFullName, identity.FullName, StringComparison.OrdinalIgnoreCase) ||
                (unify && identity.CanUnifyWith(candidate.StrongName)) ? candidate : null;
        }
    }

    private static readonly HashSet<string> SharedFrameworks = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.NETCore.App", "Microsoft.WindowsDesktop.App", "Microsoft.AspNetCore.App"
    };

    private const string RuntimeConfigSuffix = ".runtimeconfig.json";

    internal static string[] FindRuntimeConfigs(FileInfo root, out string install)
    {
        var parent = root.Directory.Parent;
        install = null;
        var rootConfig = Path.ChangeExtension(root.FullName, RuntimeConfigSuffix);
        if (parent?.Parent != null && parent.Name.Equals("sdk", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(Path.Combine(parent.Parent.FullName, "dotnet.exe")))
        {
            // SDK libraries can target an older .NET than the SDK hosting them.
            install = parent.Parent.FullName;
            if (!File.Exists(rootConfig))
                rootConfig = Path.Combine(root.DirectoryName, "dotnet" + RuntimeConfigSuffix);
        }
        else if (parent?.Parent is { Parent: not null } shared &&
            shared.Name.Equals("shared", StringComparison.OrdinalIgnoreCase) && SharedFrameworks.Contains(parent.Name))
        {
            // A library opened under shared\<framework>\<version> belongs to this installation.
            install = shared.Parent.FullName;
            if (!File.Exists(rootConfig))
                rootConfig = Path.Combine(root.DirectoryName, parent.Name + RuntimeConfigSuffix);
        }
        if (File.Exists(rootConfig))
            return [rootConfig];
        return install == null && root.Extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
            ? FindLibraryConfigs(root) : [];
    }

    private static string[] FindLibraryConfigs(FileInfo root)
    {
        const string depsSuffix = ".deps.json";
        var matches = new List<string>();
        try
        {
            foreach (var deps in Directory.EnumerateFiles(root.DirectoryName, "*" + depsSuffix))
            {
                var config = deps[..^depsSuffix.Length] + RuntimeConfigSuffix;
                if (File.Exists(config) && ListsRuntimeAssembly(deps, root.Name))
                    matches.Add(config);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        return matches.ToArray();
    }

    private static JsonObject ReadJsonObject(string path)
    {
        using var stream = File.OpenRead(path);
        return JsonNode.Parse(stream, documentOptions: new() { CommentHandling = JsonCommentHandling.Skip }) as JsonObject;
    }

    private static string GetString(JsonNode node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static JsonObject ReadRuntimeTarget(string deps)
    {
        var manifest = ReadJsonObject(deps);
        return manifest?["runtimeTarget"] is JsonObject runtimeTarget && GetString(runtimeTarget["name"]) is { } name &&
            manifest["targets"] is JsonObject targets ? targets[name] as JsonObject : null;
    }

    private static bool ListsRuntimeAssembly(string deps, string fileName)
    {
        try
        {
            // Package assets may be listed as lib/<tfm>/Library.dll.
            return ReadRuntimeTarget(deps)?.Select(package => (package.Value as JsonObject)?["runtime"])
                .OfType<JsonObject>().SelectMany(runtime => runtime)
                .Any(asset => string.Equals(Path.GetFileName(asset.Key), fileName, StringComparison.OrdinalIgnoreCase)) == true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            // An unreadable manifest should not hide a different application's match.
            return false;
        }
    }

    private static Dictionary<string, string> ReadRuntimeAssets(string deps, string processor)
    {
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(deps))
            return paths;

        var directory = Path.GetDirectoryName(deps);
        var rid = processor == "amd64" ? "win-x64" : "win-" + processor;
        try
        {
            if (ReadRuntimeTarget(deps) is not { } target)
                return paths;

            var assets = target.Select(package => (package.Value as JsonObject)?["runtimeTargets"])
                .OfType<JsonObject>().SelectMany(entries => entries)
                .Where(asset => asset.Value is JsonObject info && GetString(info["assetType"]) == "runtime")
                .ToLookup(asset => GetString(asset.Value["rid"]), StringComparer.OrdinalIgnoreCase);

            // A standalone AnyCPU library may have no known host architecture.
            string[] platforms = processor == null ? ["win", "any"] : [rid, "win", "any"];
            foreach (var platform in platforms)
            {
                foreach (var asset in assets[platform])
                {
                    var relative = GetString(asset.Value["localPath"]) ?? asset.Key;
                    // A deps file can only select a path inside its deployment.
                    if (Path.IsPathRooted(relative) || !relative.Split(['/', '\\']).All(ManagedMetadata.IsFileName))
                        continue;
                    paths.TryAdd(Path.GetFileName(asset.Key), Path.GetFullPath(relative, directory));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            // An unusable .deps.json must not prevent ordinary application and framework probing.
            paths.Clear();
        }
        return paths;
    }

    private SearchPaths GetSearchPaths(FileInfo root, PeSnapshot image)
    {
        static string DepsFile(string config) => config[..^RuntimeConfigSuffix.Length] + ".deps.json";

        var configs = FindRuntimeConfigs(root, out var install);
        if (configs.Length > 0)
        {
            var processor = image.IsAnyCpu ? GetCommonHostProcessor(root, configs, install) : image.Processor;
            if (processor == null)
                return localOnly;

            // Only use an override when every app hosting this library selects the same asset.
            var assets = ReadRuntimeAssets(DepsFile(configs[0]), processor);
            for (var i = 1; i < configs.Length && assets.Count > 0; i++)
            {
                var other = ReadRuntimeAssets(DepsFile(configs[i]), processor);
                foreach (var (name, path) in assets)
                {
                    if (!string.Equals(other.GetValueOrDefault(name), path, StringComparison.OrdinalIgnoreCase))
                        assets.Remove(name);
                }
            }

            // A generic DOTNET_ROOT or Program Files fallback can point to another architecture.
            install ??= GetDotNetRoot(processor);
            if (NativeProcessor(Path.Combine(install, "dotnet.exe")) is { } host && host != processor)
                return new([], processor, RuntimeAssets: assets);

            // A library can be shared by several apps. Only probe frameworks that
            // all of their runtime configs select after version roll-forward.
            var common = GetSharedFrameworkDirectories(configs[0], install);
            for (var i = 1; i < configs.Length && common.Length > 0; i++)
            {
                var selected = GetSharedFrameworkDirectories(configs[i], install);
                common = common.Intersect(selected, StringComparer.OrdinalIgnoreCase).ToArray();
            }
            return new(common, processor, RuntimeAssets: assets);
        }

        if (GetFrameworkVersion(image, targetProcessor.Value) is { } version)
            return GetFrameworkPaths(targetProcessor.Value, version);

        // A class library can be built with a .deps.json but no runtime configuration.
        if (image.IsClr && ReadRuntimeAssets(Path.ChangeExtension(root.FullName, ".deps.json"),
            localOnly.TargetProcessor) is { Count: > 0 } standalone)
            return localOnly with { RuntimeAssets = standalone };
        return null;
    }

    // Framework facades and portable libraries can reference System.Runtime without mscorlib.
    private static Version GetFrameworkVersion(PeSnapshot image, string processor) =>
        image.GetMscorlibVersion(processor) ?? (image.IsClr ? FindPe.GetInstalledFramework(image.Filepath).Version : null);

    private static SearchPaths GetFrameworkPaths(string processor, Version version)
    {
        var useClr2 = version.Major == 2;
        var runtime = FindPe.GetFrameworkDirectory(processor, useClr2);
        string[] directories = [runtime, Path.Combine(runtime, "WPF"), Path.Combine(runtime, "Facades")];
        var store = FindPe.GetGacStore(processor);
        if (store == null || version.Major is not (2 or 4))
            return new(directories, processor, version);

        // CLR 4 searches its own GAC before the legacy stores. Only its folders use the v4.0_ prefix.
        List<(string Directory, string Prefix)> gac = [];
        if (!useClr2)
        {
            gac.Add((Path.Combine(FindPe.FrameworkGac, store), "v4.0_"));
            gac.Add((Path.Combine(FindPe.FrameworkGac, "GAC_MSIL"), "v4.0_"));
        }
        gac.Add((Path.Combine(FindPe.LegacyGac, store), ""));
        gac.Add((Path.Combine(FindPe.LegacyGac, "GAC_MSIL"), ""));
        gac.Add((Path.Combine(FindPe.LegacyGac, "GAC"), ""));
        return new(directories, processor, version, gac);
    }

    private sealed record FrameworkRequest(string Name, string VersionText, string Policy)
    {
        private readonly Version minimum = Version.TryParse(VersionText, out var version) ? version : null;

        public bool Accepts(string directory, Version installed)
        {
            if (minimum == null || Policy == "disable")
                return directory == VersionText;
            if (installed == null || installed < minimum)
                return false;

            return Policy switch
            {
                "major" or "latestmajor" => true,
                "minor" or "latestminor" => installed.Major == minimum.Major,
                "latestpatch" => installed.Major == minimum.Major && installed.Minor == minimum.Minor,
                _ => false
            };
        }
    }

    private static List<FrameworkRequest> ReadFrameworkRequests(string config)
    {
        var requests = new List<FrameworkRequest>();
        try
        {
            if (!File.Exists(config) || ReadJsonObject(config)?["runtimeOptions"] is not JsonObject options)
                return requests;

            var frameworks = options["framework"] is JsonObject single
                ? [single]
                : (options["frameworks"] as JsonArray)?.OfType<JsonObject>() ?? [];
            foreach (var framework in frameworks)
            {
                var name = GetString(framework["name"]);
                if (!SharedFrameworks.Contains(name) || GetString(framework["version"]) is not { } version)
                    continue;

                var policy = GetString(framework["rollForward"] ?? options["rollForward"])?.ToLowerInvariant() ?? "minor";
                if ((framework["applyPatches"] ?? options["applyPatches"])?.GetValueKind() == JsonValueKind.False)
                    policy = "disable";
                requests.Add(new(name, version, policy));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            // Keep the other frameworks available if a nested config is unreadable.
        }
        return requests;
    }

    private static string[] GetSharedFrameworkDirectories(string rootConfig, string install)
    {
        var root = ReadFrameworkRequests(rootConfig);
        var configs = new Dictionary<string, List<FrameworkRequest>>(StringComparer.OrdinalIgnoreCase);
        var selected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // A selected framework can raise another framework's minimum version. Rebuild the
        // constraints from the current selections so superseded versions leave no stale requests.
        // An acyclic chain can introduce at most one level per supported framework.
        for (var level = 0; level <= SharedFrameworks.Count; level++)
        {
            var requests = new List<FrameworkRequest>(root);
            foreach (var (name, directory) in selected)
            {
                if (!configs.TryGetValue(directory, out var nested))
                    configs[directory] = nested = ReadFrameworkRequests(Path.Combine(directory, name + RuntimeConfigSuffix));
                requests.AddRange(nested);
            }

            var next = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in requests.GroupBy(request => request.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (GetFrameworkDirectory(install, group) is { } path)
                    next.Add(group.Key, path);
            }

            if (next.Count == selected.Count && next.All(item => selected.GetValueOrDefault(item.Key) == item.Value))
                break;
            selected = next;
        }

        // Search WindowsDesktop before the WindowsBase facade in Microsoft.NETCore.App.
        return selected.OrderByDescending(item => item.Key.Equals("Microsoft.WindowsDesktop.App", StringComparison.OrdinalIgnoreCase))
            .Select(item => item.Value).ToArray();
    }

    private static string GetFrameworkDirectory(string install, IGrouping<string, FrameworkRequest> requests)
    {
        var shared = new DirectoryInfo(Path.Combine(install, "shared", requests.Key));
        try
        {
            if (!shared.Exists)
                return null;

            var candidates = shared.EnumerateDirectories()
                .Select(d => (Directory: d, Version: Version.TryParse(d.Name, out var v) ? v : null))
                .Where(d => requests.All(request => request.Accepts(d.Directory.Name, d.Version)));

            // Major and Minor prefer the closest compatible version, then its highest patch.
            var latest = requests.Any(request => request.Policy is "latestmajor" or "latestminor");
            var ordered = latest ? candidates.OrderByDescending(d => d.Version)
                : candidates.OrderBy(d => d.Version?.Major).ThenBy(d => d.Version?.Minor).ThenByDescending(d => d.Version);
            return ordered.FirstOrDefault().Directory?.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string NativeProcessor(string path) =>
        File.Exists(path) && PeSnapshot.Read(path, PeReadOptions.Headers) is { IsClr: false, Processor: not "unknown" } host
            ? host.Processor : null;

    // Multiple applications can share an AnyCPU library and still agree on the target architecture.
    internal static string GetCommonHostProcessor(FileInfo file, string[] configs, string install)
    {
        var processor = GetHostProcessor(file.FullName, configs.FirstOrDefault(), install);
        return configs.Skip(1).All(config => GetHostProcessor(file.FullName, config, install) == processor)
            ? processor : null;
    }

    private static string GetHostProcessor(string rootPath, string config, string install)
    {
        // The SDK and shared frameworks use their installation's dotnet.exe.
        if (install != null && NativeProcessor(Path.Combine(install, "dotnet.exe")) is { } runtime)
            return runtime;

        // AnyCPU assemblies have an I386 header even when launched by a 64-bit apphost.
        var path = config == null
            ? Path.ChangeExtension(rootPath, ".exe")
            : config[..^RuntimeConfigSuffix.Length] + ".exe";
        if (Path.GetExtension(rootPath).Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
            NativeProcessor(path) is { } host)
            return host;

        return RuntimeInformation.OSArchitecture == Architecture.X64
            ? "amd64" : RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
    }

    private static string GetDotNetRoot(string processor)
    {
        var arch = processor == "amd64" ? "x64" : processor;
        var location = Environment.GetEnvironmentVariable($"DOTNET_ROOT_{arch.ToUpperInvariant()}") ??
            (arch == "x86" ? Environment.GetEnvironmentVariable("DOTNET_ROOT(x86)") : null) ??
            Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrEmpty(location))
            return location;

        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
        using var key = machine.OpenSubKey($@"SOFTWARE\dotnet\Setup\InstalledVersions\{arch}");
        if (key?.GetValue("InstallLocation") is string registered)
            return registered;

        var programFiles = arch == "x86"
            ? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return arch == "x64" && RuntimeInformation.OSArchitecture == Architecture.Arm64
            ? Path.Combine(programFiles, "dotnet", "x64")
            : Path.Combine(programFiles, "dotnet");
    }
}
