using System;
using System.Linq;

namespace Dependencies;

public partial class DependencyImportList : DependencyCustomListView
{
    public DependencyImportList() => InitializeComponent();

    internal void SetImports(ModuleData module, ModuleData parent)
    {
        Items.Clear();
        ClearSort();
        // Descriptors for a DLL need not be consecutive. Keep missing imports at the top.
        var matches = parent.Imports
            .Where(dll => string.Equals(dll.Name, module.Name, StringComparison.OrdinalIgnoreCase))
            .SelectMany(dll => BinaryCache.LookupImports(dll, module.Exports))
            .OrderBy(item => item.Found);

        foreach (var (import, found) in matches)
            Items.Add(new DisplayPeImport(import, module.Filepath, found));
    }

    internal void SetRootImports(ModuleData module, DependencyWindow window)
    {
        Items.Clear();
        ClearSort();
        foreach (var dll in module.Imports)
        {
            var resolved = window.LoadImport(dll, module);
            if (resolved == null)
                continue;

            foreach (var (import, found) in BinaryCache.LookupImports(dll, resolved.Exports))
                Items.Add(new DisplayPeImport(import, resolved.Filepath, found));
        }
    }
}
