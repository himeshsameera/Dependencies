using Microsoft.Win32;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dependencies;

internal sealed class ManagedAssemblySearch
{
    private sealed record SearchPaths(string[] Directories, string TargetProcessor, Version FrameworkVersion = null,
        IReadOnlyList<(string Directory, string Prefix)> GacDirectories = null,
        IReadOnlyDictionary<string, string> RuntimeAssets = null);

    private readonly BinaryCache cache;
    private readonly string applicationDirectory;
    private readonly SearchPaths localOnly;
    private readonly Dictionary<PeSnapshot, SearchPaths> importerPaths = [];
    private readonly Lazy<SearchPaths> search;
    private readonly Lazy<List<BindingRedirect>> redirects;

    public string TargetProcessor { get; }

    public ManagedAssemblySearch(BinaryCache cache, PeSnapshot image)
    {
        this.cache = cache;
        var root = new FileInfo(image.Filepath);
        applicationDirectory = root.DirectoryName;
        // A missing runtime configuration does not erase a fixed PE architecture.
        localOnly = new([], image.IsAnyCpu ? null : image.Processor);
        TargetProcessor = FindPe.GetTargetProcessor(image);
        // Defer framework and binding-policy reads until a managed reference needs them.
        search = new(() => GetSearchPaths(root, image), isThreadSafe: false);
        redirects = new(() => BindingRedirect.Read(root.FullName + ".config"), isThreadSafe: false);
    }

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
            paths = GetFrameworkVersion(importer, TargetProcessor) is { } version
                ? GetFrameworkPaths(TargetProcessor, version) : localOnly;
            importerPaths.Add(importer, paths);
        }
        return Resolve(reference, paths);
    }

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

    // Only the target's own configuration or its SDK/shared-framework default applies.
    internal static (string Config, string Install) FindRuntimeConfig(FileInfo root)
    {
        var parent = root.Directory.Parent;
        string install = null;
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
        return (File.Exists(rootConfig) ? rootConfig : null, install);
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
        var (config, install) = FindRuntimeConfig(root);
        if (config != null)
        {
            var assets = ReadRuntimeAssets(config[..^RuntimeConfigSuffix.Length] + ".deps.json", TargetProcessor);

            // A generic DOTNET_ROOT or Program Files fallback can point to another architecture.
            install ??= GetDotNetRoot(TargetProcessor);
            var frameworks = NativeProcessor(Path.Combine(install, "dotnet.exe")) is { } host && host != TargetProcessor
                ? [] : GetSharedFrameworkDirectories(config, install);
            return new(frameworks, TargetProcessor, RuntimeAssets: assets);
        }

        if (GetFrameworkVersion(image, TargetProcessor) is { } version)
            return GetFrameworkPaths(TargetProcessor, version);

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

    private static string[] GetSharedFrameworkDirectories(string config, string install)
    {
        try
        {
            var shared = Path.GetFullPath(Path.Combine(install, "shared"));
            bool InInstallation(string path) =>
                string.Equals(Directory.GetParent(path)?.Parent?.FullName, shared, StringComparison.OrdinalIgnoreCase);

            var directories = HostFxr.GetFrameworks(config, install);
            if (directories.All(InInstallation))
                return directories;

            // Older target frameworks can roll forward into the analyzer's global installation,
            // even across architectures. Starting with net7.0 the host probes only dotnet_root.
            // Retry just that case without changing the requested versions or process environment.
            var document = ReadJsonObject(config);
            if (document?["runtimeOptions"] is not JsonObject options || options["includedFrameworks"] != null)
                return []; // Self-contained deployments are already covered by application-local probing.
            options["tfm"] = "net7.0";
            var isolatedConfig = Path.GetTempFileName();
            try
            {
                File.WriteAllText(isolatedConfig, document.ToJsonString());
                return HostFxr.GetFrameworks(isolatedConfig, install).Where(InInstallation).ToArray();
            }
            finally
            {
                File.Delete(isolatedConfig);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return [];
        }
    }

    private static string NativeProcessor(string path) =>
        File.Exists(path) && PeSnapshot.Read(path, PeReadOptions.Headers) is { IsClr: false, Processor: not "unknown" } host
            ? host.Processor : null;

    internal static string GetHostProcessor(FileInfo file)
    {
        var (config, install) = FindRuntimeConfig(file);
        if (config == null && install == null && !file.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            return null;

        // The SDK and shared frameworks use their installation's dotnet.exe.
        if (install != null && NativeProcessor(Path.Combine(install, "dotnet.exe")) is { } runtime)
            return runtime;

        // AnyCPU assemblies have an I386 header even when launched by a 64-bit apphost.
        if (file.Extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
            NativeProcessor(Path.ChangeExtension(file.FullName, ".exe")) is { } host)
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
