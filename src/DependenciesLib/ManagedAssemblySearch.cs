using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dependencies;

public sealed class ManagedAssemblySearch
{
    private sealed record SearchPaths(string[] Directories, bool UseClr2 = false, string[] GacDirectories = null);

    private readonly BinaryCache cache;
    private readonly Lazy<SearchPaths> search;

    public ManagedAssemblySearch(BinaryCache cache, PeSnapshot image)
    {
        this.cache = cache;
        var root = new FileInfo(image.Filepath);
        // Defer configuration reads to the first worker that needs CLR imports.
        search = new(() => GetSearchPaths(root, image));
    }

    // Probe only the target's files. The analyzer's working directory and runtime
    // can contain assemblies with the same names but different implementations.
    public PeSnapshot Resolve(ManagedAssemblyReference reference)
    {
        var name = reference.Name;
        if (!ManagedMetadata.IsFileName(name))
            return null;

        string[] filenames = reference.IsWindowsRuntime
            ? [name + ".winmd", name + ".dll"] : [name + ".dll", name + ".exe"];
        var (directories, useClr2, gacDirectories) = search.Value;
        // Framework 3.5 can reference both 2.0 and 3.5 of the same assembly.
        // CLR 4 can satisfy earlier Framework references from its own runtime.
        var requiredFullName = useClr2 ? reference.StrongName?.FullName : null;
        foreach (var directory in directories)
        {
            foreach (var filename in filenames)
            {
                var candidate = cache.GetBinary(Path.Combine(directory, filename));
                if (string.Equals(candidate?.AssemblyName, name, StringComparison.OrdinalIgnoreCase) &&
                    (requiredFullName == null || string.Equals(candidate.AssemblyFullName, requiredFullName, StringComparison.OrdinalIgnoreCase)))
                    return candidate;
            }
        }

        if (gacDirectories != null && reference.StrongName is { } identity)
        {
            var prefix = useClr2 ? "" : "v4.0_";
            var folder = $"{prefix}{reference.Version}_{identity.Culture}_{identity.PublicKeyToken}";
            foreach (var directory in gacDirectories)
            {
                var candidate = cache.GetBinary(Path.Combine(directory, name, folder, name + ".dll"));
                if (string.Equals(candidate?.AssemblyFullName, identity.FullName, StringComparison.OrdinalIgnoreCase))
                    return candidate;
            }
        }
        return null;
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
        if (parent?.Parent != null && parent.Name.Equals("sdk", StringComparison.OrdinalIgnoreCase))
        {
            // SDK libraries can target an older .NET than the SDK hosting them.
            install = parent.Parent.FullName;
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
        return JsonNode.Parse(stream) as JsonObject;
    }

    private static string GetString(JsonNode node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool ListsRuntimeAssembly(string deps, string fileName)
    {
        try
        {
            var manifest = ReadJsonObject(deps);
            if (manifest?["runtimeTarget"] is not JsonObject runtimeTarget ||
                GetString(runtimeTarget["name"]) is not { } name ||
                manifest["targets"] is not JsonObject targets || targets[name] is not JsonObject target)
                return false;

            // Package assets may be listed as lib/<tfm>/Library.dll.
            return target.Select(package => (package.Value as JsonObject)?["runtime"])
                .OfType<JsonObject>().SelectMany(runtime => runtime)
                .Any(asset => string.Equals(Path.GetFileName(asset.Key), fileName, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            // An unreadable manifest should not hide a different application's match.
            return false;
        }
    }

    private static SearchPaths GetSearchPaths(FileInfo root, PeSnapshot image)
    {
        var configs = FindRuntimeConfigs(root, out var install);
        if (configs.Length > 0)
        {
            // A library can be shared by several apps. Only probe frameworks that
            // all of their runtime configs select after version roll-forward.
            var common = GetSharedFrameworkDirectories(root, image, configs[0], install);
            for (var i = 1; i < configs.Length && common.Length > 0; i++)
            {
                var selected = GetSharedFrameworkDirectories(root, image, configs[i], install);
                common = common.Intersect(selected, StringComparer.OrdinalIgnoreCase).ToArray();
            }
            return new([root.DirectoryName, .. common]);
        }

        // Only .NET Framework assemblies should probe the Framework runtime and GAC.
        if (image.MscorlibVersion is not { } version)
            return new([root.DirectoryName]);

        var processor = FindPe.GetTargetProcessor(image);
        var useClr2 = version.Major == 2;
        var runtime = FindPe.GetFrameworkDirectory(processor, useClr2);
        string[] directories = [root.DirectoryName, runtime, Path.Combine(runtime, "WPF"), Path.Combine(runtime, "Facades")];
        var store = (version.Major, processor) switch
        {
            (2 or 4, "x86") => "GAC_32",
            (2 or 4, "amd64") => "GAC_64",
            (4, "arm64") => "GAC_ARM64",
            _ => null
        };
        if (store == null)
            return new(directories, useClr2);

        var gac = useClr2
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "assembly")
            : FindPe.FrameworkGac;
        return new(directories, useClr2, [Path.Combine(gac, store), Path.Combine(gac, "GAC_MSIL")]);
    }

    private static string[] GetSharedFrameworkDirectories(FileInfo root, PeSnapshot image, string rootConfig, string install)
    {
        // Process explicit requests before inherited ones. Each shared framework can
        // declare further dependencies with its own roll-forward settings.
        var pending = new Queue<string>();
        var requested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new List<string>();
        pending.Enqueue(rootConfig);
        while (pending.Count > 0)
        {
            try
            {
                var config = pending.Dequeue();
                if (ReadJsonObject(config)?["runtimeOptions"] is not JsonObject options)
                    continue;

                var frameworks = options["framework"] is JsonObject single
                    ? [single]
                    : (options["frameworks"] as JsonArray)?.OfType<JsonObject>() ?? [];
                foreach (var framework in frameworks)
                {
                    var name = GetString(framework["name"]);
                    if (!SharedFrameworks.Contains(name) || !requested.Add(name))
                        continue;

                    install ??= GetDotNetRoot(image.IsAnyCpu ? GetHostProcessor(root.FullName, rootConfig) : image.Processor);
                    var directory = GetFrameworkDirectory(install, name, framework, options);
                    if (directory == null)
                        continue;

                    // Search WindowsDesktop before the WindowsBase facade in Microsoft.NETCore.App.
                    if (name.Equals("Microsoft.WindowsDesktop.App", StringComparison.OrdinalIgnoreCase))
                        directories.Insert(0, directory);
                    else
                        directories.Add(directory);

                    var childConfig = Path.Combine(directory, name + RuntimeConfigSuffix);
                    if (File.Exists(childConfig))
                        pending.Enqueue(childConfig);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or BadImageFormatException)
            {
                // Keep the paths already selected if a nested config is unreadable.
            }
        }
        return directories.ToArray();
    }

    internal static string GetHostProcessor(string rootPath, string config)
    {
        // AnyCPU assemblies have an I386 header even when launched by a 64-bit apphost.
        var path = config == null
            ? Path.ChangeExtension(rootPath, ".exe")
            : config[..^RuntimeConfigSuffix.Length] + ".exe";
        if (Path.GetExtension(rootPath).Equals(".dll", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
        {
            if (PeSnapshot.Read(path, PeReadOptions.Headers) is { IsClr: false, Processor: not "unknown" } host)
                return host.Processor;
        }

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

    private static string GetFrameworkDirectory(string install, string name, JsonObject framework, JsonObject options)
    {
        if (GetString(framework["version"]) is not { } version)
            return null;

        var shared = new DirectoryInfo(Path.Combine(install, "shared", name));
        if (!shared.Exists)
            return null;

        var policy = GetString(framework["rollForward"] ?? options["rollForward"])?.ToLowerInvariant() ?? "minor";
        if (!Version.TryParse(version, out var minimum) || policy == "disable" ||
            (framework["applyPatches"] ?? options["applyPatches"])?.GetValueKind() == JsonValueKind.False)
            return shared.EnumerateDirectories().FirstOrDefault(d => d.Name == version)?.FullName;

        // Major and Minor prefer the closest compatible version, then its highest patch.
        var candidates = shared.EnumerateDirectories()
            .Select(d => Version.TryParse(d.Name, out var installed) ? installed : null)
            .Where(v => v != null && v >= minimum);
        candidates = policy switch
        {
            "major" or "latestmajor" => candidates,
            "minor" or "latestminor" => candidates.Where(v => v.Major == minimum.Major),
            "latestpatch" => candidates.Where(v => v.Major == minimum.Major && v.Minor == minimum.Minor),
            _ => []
        };

        var selected = policy is "major" or "minor"
            ? candidates.OrderBy(v => v.Major).ThenBy(v => v.Minor).ThenByDescending(v => v.Build).FirstOrDefault()
            : candidates.OrderByDescending(v => v).FirstOrDefault();
        return selected == null ? null : Path.Combine(shared.FullName, selected.ToString());
    }
}
