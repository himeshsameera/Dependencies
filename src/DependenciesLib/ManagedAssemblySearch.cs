using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Dependencies.ClrPh;
using Microsoft.Win32;
using Mono.Cecil;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Dependencies;

public sealed class ManagedAssemblySearch
{
    private readonly string rootDirectory;
    private readonly Lazy<string[]> runtimeDirectories;

    public ManagedAssemblySearch(string rootPath)
    {
        var root = new FileInfo(rootPath);
        rootDirectory = root.DirectoryName;
        // Defer configuration and metadata reads to the first worker that needs CLR imports.
        runtimeDirectories = new(() => GetRuntimeDirectories(root));
    }

    // Share the root's search paths across the tree. Each worker owns its Cecil cache.
    public DefaultAssemblyResolver CreateResolver()
    {
        var resolver = new DefaultAssemblyResolver();
        if (runtimeDirectories.Value.Length > 0)
        {
            // Cecil's default "." and "bin" are relative to the analyzer's working directory.
            foreach (string path in resolver.GetSearchDirectories())
                resolver.RemoveSearchDirectory(path);
        }

        resolver.AddSearchDirectory(rootDirectory);
        foreach (string directory in runtimeDirectories.Value)
            resolver.AddSearchDirectory(directory);
        return resolver;
    }

    private static readonly HashSet<string> SharedFrameworks = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.NETCore.App", "Microsoft.WindowsDesktop.App", "Microsoft.AspNetCore.App"
    };

    private const string RuntimeConfigSuffix = ".runtimeconfig.json";

    internal static string FindRuntimeConfig(FileInfo root, out string install)
    {
        var parent = root.Directory.Parent;
        install = null;
        string rootConfig = Path.ChangeExtension(root.FullName, RuntimeConfigSuffix);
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
            return rootConfig;
        return install == null && root.Extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
            ? FindLibraryConfig(root) : null;
    }

    // Only infer a library's host when a single application in this directory
    // lists it as a runtime asset. Directory enumeration order is arbitrary.
    private static string FindLibraryConfig(FileInfo root)
    {
        const string depsSuffix = ".deps.json";
        string match = null;
        try
        {
            foreach (string deps in Directory.EnumerateFiles(root.DirectoryName, "*" + depsSuffix))
            {
                string config = deps[..^depsSuffix.Length] + RuntimeConfigSuffix;
                if (!File.Exists(config) || !ListsRuntimeAssembly(deps, root.Name))
                    continue;

                if (match != null)
                    return null;
                match = config;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        return match;
    }

    private static bool ListsRuntimeAssembly(string deps, string fileName)
    {
        try
        {
            var manifest = JObject.Parse(File.ReadAllText(deps));
            if (manifest["runtimeTarget"] is not JObject runtimeTarget ||
                runtimeTarget["name"] is not JValue { Value: string name } ||
                manifest["targets"] is not JObject targets || targets[name] is not JObject target)
                return false;

            // Package assets may be listed as lib/<tfm>/Library.dll.
            return target.Values().OfType<JObject>()
                .Select(package => package["runtime"]).OfType<JObject>()
                .SelectMany(runtime => runtime.Properties())
                .Any(asset => string.Equals(Path.GetFileName(asset.Name), fileName, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            // An unreadable manifest should not hide a different application's match.
            return false;
        }
    }

    private static string[] GetRuntimeDirectories(FileInfo root)
    {
        string rootConfig = FindRuntimeConfig(root, out string install);
        if (rootConfig == null)
            return [];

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
                string config = pending.Dequeue();
                if (JObject.Parse(File.ReadAllText(config))["runtimeOptions"] is not JObject options)
                    continue;

                IEnumerable<JObject> frameworks = options["framework"] is JObject single
                    ? [single]
                    : (options["frameworks"] as JArray)?.OfType<JObject>() ?? [];
                foreach (var framework in frameworks)
                {
                    string name = framework["name"]?.ToString();
                    if (!SharedFrameworks.Contains(name) || !requested.Add(name))
                        continue;

                    install ??= GetDotNetRoot(GetAppProcessor(root.FullName, rootConfig));
                    string directory = GetFrameworkDirectory(install, name, framework, options);
                    if (directory == null)
                        continue;

                    // Search WindowsDesktop before the WindowsBase facade in Microsoft.NETCore.App.
                    if (name.Equals("Microsoft.WindowsDesktop.App", StringComparison.OrdinalIgnoreCase))
                        directories.Insert(0, directory);
                    else
                        directories.Add(directory);

                    string childConfig = Path.Combine(directory, name + RuntimeConfigSuffix);
                    if (File.Exists(childConfig))
                        pending.Enqueue(childConfig);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or BadImageFormatException)
            {
                // Keep the paths already selected if a nested config is unreadable.
            }
        }
        return directories.ToArray();
    }

    private static bool IsAnyCpu(ModuleDefinition module) =>
        module.Architecture == TargetArchitecture.I386 && module.Attributes.HasFlag(ModuleAttributes.ILOnly) &&
        (module.Attributes & (ModuleAttributes.Required32Bit | ModuleAttributes.Preferred32Bit)) == 0;

    internal static bool IsAnyCpuNetmodule(PE candidate)
    {
        if (!candidate.IsWow64Dll() || !candidate.IsClrDll())
            return false;

        try
        {
            using var stream = NativeFile.OpenRead(candidate.Filepath);
            using var module = ModuleDefinition.ReadModule(stream);
            return module.Kind == ModuleKind.NetModule && IsAnyCpu(module);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return false;
        }
    }

    internal static string GetAppProcessor(string rootPath, string config, string frameworkProcessor = null)
    {
        using var stream = NativeFile.OpenRead(rootPath);
        using var module = ModuleDefinition.ReadModule(stream);
        return module.Architecture switch
        {
            TargetArchitecture.AMD64 => "amd64",
            TargetArchitecture.ARM64 => "arm64",
            TargetArchitecture.ARMv7 => "arm",
            TargetArchitecture.I386 when IsAnyCpu(module) => frameworkProcessor ?? GetHostProcessor(rootPath, config),
            TargetArchitecture.I386 => "x86",
            _ => "unknown"
        };
    }

    private static string GetHostProcessor(string rootPath, string config)
    {
        // AnyCPU assemblies have an I386 header even when launched by a 64-bit apphost.
        string path = config == null
            ? Path.ChangeExtension(rootPath, ".exe")
            : config[..^RuntimeConfigSuffix.Length] + ".exe";
        if (Path.GetExtension(rootPath).Equals(".dll", StringComparison.OrdinalIgnoreCase) && NativeFile.Exists(path))
        {
            using var host = new PE(path);
            if (host.Load(verifyChecksum: BinaryCache.Instance?.VerifyChecksums ?? true) && !host.IsClrDll())
            {
                string processor = host.GetProcessor();
                if (processor != "unknown")
                    return processor;
            }
        }

        return RuntimeInformation.OSArchitecture == Architecture.X64
            ? "amd64" : RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
    }

    private static string GetDotNetRoot(string processor)
    {
        string arch = processor == "amd64" ? "x64" : processor;
        string location = Environment.GetEnvironmentVariable($"DOTNET_ROOT_{arch.ToUpperInvariant()}") ??
            (arch == "x86" ? Environment.GetEnvironmentVariable("DOTNET_ROOT(x86)") : null) ??
            Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrEmpty(location))
            return location;

        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
        using var key = machine.OpenSubKey($@"SOFTWARE\dotnet\Setup\InstalledVersions\{arch}");
        if (key?.GetValue("InstallLocation") is string registered)
            return registered;

        string programFiles = arch == "x86" && Environment.Is64BitOperatingSystem
            ? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            : Environment.GetEnvironmentVariable("ProgramW6432") ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return arch == "x64" && RuntimeInformation.OSArchitecture == Architecture.Arm64
            ? Path.Combine(programFiles, "dotnet", "x64")
            : Path.Combine(programFiles, "dotnet");
    }

    private static string GetFrameworkDirectory(string install, string name, JObject framework, JObject options)
    {
        if (framework["version"] is not JValue { Value: string version })
            return null;

        var shared = new DirectoryInfo(Path.Combine(install, "shared", name));
        if (!shared.Exists)
            return null;

        string policy = (framework["rollForward"] ?? options["rollForward"])?.ToString().ToLowerInvariant() ?? "minor";
        if (!Version.TryParse(version, out var minimum) || policy == "disable" ||
            (framework["applyPatches"] ?? options["applyPatches"]) is JValue { Value: false })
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
