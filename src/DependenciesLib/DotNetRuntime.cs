using Dependencies.ClrPh;
using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dependencies;

// Share host and configuration discovery across lookups, but not across refreshes.
internal sealed class DotNetRuntime
{
    private static readonly HashSet<string> SharedFrameworks = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.NETCore.App", "Microsoft.WindowsDesktop.App", "Microsoft.AspNetCore.App"
    };

    private const string RuntimeConfigSuffix = ".runtimeconfig.json";
    private readonly Dictionary<PeSnapshot, (string Config, string Install)> configurations = [];
    private readonly BinaryCache hosts = new(PeReadOptions.Headers);

    internal (string Config, string Install) GetConfiguration(PeSnapshot image)
    {
        if (configurations.TryGetValue(image, out var location))
            return location;
        return configurations[image] = FindRuntimeConfig(new FileInfo(image.Filepath));
    }

    // Only the target's own configuration or its SDK/shared-framework default applies.
    internal static (string Config, string Install) FindRuntimeConfig(FileInfo root)
    {
        var parent = root.Directory.Parent;
        string install = null;
        string fallback = null;
        if (parent?.Parent != null && parent.Name.Equals("sdk", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(Path.Combine(parent.Parent.FullName, "dotnet.exe")))
        {
            // SDK libraries can target an older .NET than the SDK hosting them.
            install = parent.Parent.FullName;
            fallback = "dotnet";
        }
        else if (parent?.Parent is { Parent: not null } shared &&
            shared.Name.Equals("shared", StringComparison.OrdinalIgnoreCase) && SharedFrameworks.Contains(parent.Name))
        {
            // A library opened under shared\<framework>\<version> belongs to this installation.
            install = shared.Parent.FullName;
            fallback = parent.Name;
        }

        var config = Path.ChangeExtension(root.FullName, RuntimeConfigSuffix);
        if (File.Exists(config))
            return (config, install);
        var defaultConfig = fallback == null ? null : Path.Combine(root.DirectoryName, fallback + RuntimeConfigSuffix);
        return (File.Exists(defaultConfig) ? defaultConfig : null, install);
    }

    private string NativeProcessor(string path) =>
        hosts.GetBinary(path) is { IsClr: false, Processor: not "unknown" } host
            ? host.Processor : null;

    internal string GetHostProcessor(PeSnapshot image)
    {
        var (config, install) = GetConfiguration(image);
        var extension = Path.GetExtension(image.Filepath);
        if (config == null && install == null && !extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            return null;

        // The SDK and shared frameworks use their installation's dotnet.exe.
        if (install != null && NativeProcessor(Path.Combine(install, "dotnet.exe")) is { } runtime)
            return runtime;

        // AnyCPU assemblies have an I386 header even when launched by a 64-bit apphost.
        if (extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
            NativeProcessor(Path.ChangeExtension(image.Filepath, ".exe")) is { } host)
            return host;

        return RuntimeInformation.OSArchitecture == Architecture.X64
            ? "amd64" : RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
    }

    internal AssemblySearchPaths GetPaths(PeSnapshot image, string processor)
    {
        var (config, install) = GetConfiguration(image);
        if (config == null)
            return null;

        var assets = ReadRuntimeAssets(config[..^RuntimeConfigSuffix.Length] + ".deps.json", processor);
        // A generic DOTNET_ROOT or Program Files fallback can point to another architecture.
        install ??= GetDotNetRoot(processor);
        var frameworks = NativeProcessor(Path.Combine(install, "dotnet.exe")) is { } host && host != processor
            ? [] : GetSharedFrameworkDirectories(config, install);
        return new(frameworks, processor, RuntimeAssets: assets);
    }

    // A class library can be built with a .deps.json but no runtime configuration.
    internal static AssemblySearchPaths GetStandalonePaths(PeSnapshot image, AssemblySearchPaths localOnly) =>
        image.IsClr && ReadRuntimeAssets(Path.ChangeExtension(image.Filepath, ".deps.json"),
            localOnly.TargetProcessor) is { Count: > 0 } assets ? localOnly with { RuntimeAssets = assets } : null;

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
