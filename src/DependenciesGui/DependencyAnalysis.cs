using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Dependencies.ClrPh;
using Microsoft.Win32;
using Mono.Cecil;

namespace Dependencies;

// One analysis per refresh. Workers share search settings, but each owns its Cecil resolver.
internal sealed class DependencyAnalysis(BinaryCache cache, PE root, List<string> customFolders, string workingDirectory)
{
    private readonly ManagedAssemblySearch managed = new(root.Filepath);
    private readonly ModuleResolver resolver = new(cache, root, customFolders, workingDirectory);

    public bool HasManifestError => resolver.Manifest.HasError;

    public ModuleData ResolveImport(string name, bool delayLoad, string importerPath)
    {
        using var result = resolver.ResolveImport(name, !delayLoad, importerPath);
        return result.Strategy == ModuleSearchStrategy.ApiSetWithoutHost ? null :
            new ModuleData(name, result.Module, result.Strategy, delayLoad ? ModuleFlag.DelayLoad : 0, importerPath);
    }

    public void CollectDependencies(ModuleData image, Dictionary<string, ModuleData> modules)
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
            AddClrImports(modules, image.Filepath);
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

            using var result = resolver.ResolveImport(name);
            if (result.Strategy != ModuleSearchStrategy.ApiSetWithoutHost)
                modules.Add(name, new ModuleData(name, result.Module, ModuleSearchStrategy.AppInitDLL));
        }
    }

    private void AddClrImports(Dictionary<string, ModuleData> modules, string importerPath)
    {
        using var stream = File.OpenRead(importerPath);
        var main = ModuleDefinition.ReadModule(stream);
        using var owner = (IDisposable)main.Assembly ?? main;
        using var assemblies = managed.CreateResolver();
        foreach (var module in main.Assembly?.Modules ?? [main])
        {
            foreach (var reference in module.AssemblyReferences)
            {
                AssemblyDefinition definition;
                try
                {
                    definition = assemblies.Resolve(reference);
                }
                catch (AssemblyResolutionException)
                {
                    string missing = Path.GetFileName(reference.Name);
                    if (!modules.ContainsKey(missing))
                        modules.Add(missing, new ModuleData(missing, null, ModuleSearchStrategy.ClrAssembly, ModuleFlag.ClrReference));
                    continue;
                }

                foreach (var part in definition.Modules)
                {
                    string path = FindPe.GetClrAssemblyPath(resolver.Processor, part.FileName);
                    string name = Path.GetFileName(path);
                    if (modules.ContainsKey(name))
                        continue;

                    using var result = resolver.ResolvePath(path);
                    modules.Add(name, new ModuleData(name, result.Module, ModuleSearchStrategy.ClrAssembly, ModuleFlag.ClrReference));
                }
            }

            foreach (var reference in module.ModuleReferences)
            {
                string name = reference.Name;
                if (modules.ContainsKey(name) || !FindPe.IsExternalModuleReference(main.Assembly?.Name.Name, name))
                    continue;

                using var result = resolver.ResolveImport(name, importerPath: importerPath, isManaged: true);
                if (result.Strategy == ModuleSearchStrategy.ApiSetWithoutHost)
                    continue;

                var strategy = result.Strategy == ModuleSearchStrategy.ApiSetSchema
                    ? result.Strategy : ModuleSearchStrategy.ClrAssembly;
                modules.Add(name, new ModuleData(name, result.Module, strategy, ModuleFlag.ClrReference, importerPath));
            }
        }
    }
}
