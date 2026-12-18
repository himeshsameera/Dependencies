using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace Dependencies;

// One analysis per refresh. Workers share search settings and parsed images.
internal sealed class DependencyAnalysis(BinaryCache cache, PeSnapshot root, List<string> customFolders, string workingDirectory)
{
    private readonly ManagedAssemblySearch managed = new(cache, root);
    private readonly ModuleResolver resolver = new(cache, root, customFolders, workingDirectory);

    public bool HasManifestError => resolver.Manifest.HasError;

    public ModuleData ResolveImport(string name, bool delayLoad, string importerPath)
    {
        var result = resolver.ResolveImport(name, !delayLoad, importerPath);
        return result.Strategy == ModuleSearchStrategy.ApiSetWithoutHost ? null :
            new ModuleData(name, result.Module, result.Strategy, delayLoad ? ModuleFlag.DelayLoad : 0, importerPath);
    }

    public void CollectDependencies(PeSnapshot image, Dictionary<string, ModuleData> modules)
    {
        // A DLL can have several descriptors with different casing and distinct symbols.
        foreach (var group in image.Imports.GroupBy(dll => dll.Name, StringComparer.OrdinalIgnoreCase))
        {
            var module = ResolveImport(group.Key, group.All(dll => dll.IsDelayLoad()), image.Filepath);
            if (module == null)
                continue;

            if (module.Filepath != null && group.Any(dll =>
                BinaryCache.LookupImports(dll, module.Exports).Any(import => !import.Found)))
                module.Flags |= ModuleFlag.MissingImports;

            modules.Add(group.Key, module);
        }

        string user32 = Path.Combine(resolver.SystemDirectory, "user32.dll");
        if (modules.Values.Any(module => string.Equals(module.Filepath, user32, StringComparison.OrdinalIgnoreCase)))
            AddAppInitDlls(modules);

        if (image.IsClr)
            AddClrImports(modules, image);
    }

    private void AddAppInitDlls(Dictionary<string, ModuleData> modules)
    {
        string path = resolver.Processor switch
        {
            "arm" => @"SOFTWARE\WowAA32Node\Microsoft\Windows NT\CurrentVersion\Windows",
            "x86" => @"SOFTWARE\Wow6432Node\Microsoft\Windows NT\CurrentVersion\Windows",
            _ => @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows"
        };
        using var key = Registry.LocalMachine.OpenSubKey(path);
        if (key?.GetValue("LoadAppInit_DLLs") is not int enabled || enabled == 0 ||
            key.GetValue("AppInit_DLLs") is not string names)
            return;

        foreach (var name in names.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries))
        {
            if (modules.ContainsKey(name))
                continue;

            var result = resolver.ResolveImport(name);
            if (result.Strategy != ModuleSearchStrategy.ApiSetWithoutHost)
                modules.Add(name, new ModuleData(name, result.Module, ModuleSearchStrategy.AppInitDLL));
        }
    }

    private void AddClrImports(Dictionary<string, ModuleData> modules, PeSnapshot image)
    {
        foreach (var reference in image.AssemblyReferences)
        {
            var assembly = managed.Resolve(reference);
            AddAssemblyFile(assembly?.Filepath ?? reference.Name, assembly);
            if (assembly == null)
                continue;

            foreach (var (path, module) in assembly.AssemblyFiles)
                AddAssemblyFile(path, module);
        }

        void AddAssemblyFile(string path, PeSnapshot module)
        {
            string name = Path.GetFileName(path);
            if (!modules.ContainsKey(name))
                modules.Add(name, new ModuleData(name, module, ModuleSearchStrategy.ClrAssembly, ModuleFlag.ClrReference));
        }

        foreach (string name in image.ExternalModules)
        {
            if (modules.ContainsKey(name))
                continue;

            var result = resolver.ResolveImport(name, importerPath: image.Filepath, isManaged: true);
            if (result.Strategy == ModuleSearchStrategy.ApiSetWithoutHost)
                continue;

            var strategy = result.Strategy == ModuleSearchStrategy.ApiSetSchema
                ? result.Strategy : ModuleSearchStrategy.ClrAssembly;
            modules.Add(name, new ModuleData(name, result.Module, strategy, ModuleFlag.ClrReference, image.Filepath));
        }
    }
}
