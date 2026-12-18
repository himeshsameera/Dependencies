namespace Dependencies;

public sealed partial class DependencyImportList : DependencyCustomListView
{
    public DependencyImportList() => InitializeComponent();

    internal void SetImports(ModuleData module, DependencyResult parent)
    {
        Items.Clear();
        ClearSort();
        // Descriptors for a DLL need not be consecutive. Keep missing imports at the top.
        var matches = parent.Image.Imports
            .Where(dll => string.Equals(dll.Name, module.Name, StringComparison.OrdinalIgnoreCase))
            .SelectMany(dll => dll.ImportList)
            .Select(import => (Import: import, Found: parent.IsFound(import)))
            .OrderBy(item => item.Found);

        foreach (var (import, found) in matches)
            Items.Add(new DisplayPeImport(import, module.Filepath, found));
    }

    internal void SetRootImports(DependencyResult result)
    {
        Items.Clear();
        ClearSort();
        foreach (var dll in result.Image.Imports)
        {
            if (!result.Imports.TryGetValue(dll.Name, out var resolved))
                continue;

            foreach (var import in dll.ImportList)
                Items.Add(new DisplayPeImport(import, resolved.Filepath, result.IsFound(import)));
        }
    }
}
