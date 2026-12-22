namespace Dependencies;

public sealed partial class DependencyImportList : DependencyCustomListView
{
    public DependencyImportList() => InitializeComponent();

    internal void SetImports(Dependency module, DependencyResult parent)
    {
        if (parent.NativeImports.GetValueOrDefault(module.Name) != module)
        {
            ReplaceItems([]);
            return;
        }

        // Descriptors for a DLL need not be consecutive. Keep missing imports at the top.
        var matches = parent.Image.Imports
            .Where(dll => string.Equals(dll.Name, module.Name, StringComparison.OrdinalIgnoreCase))
            .SelectMany(dll => dll.ImportList)
            .Select(import => (Import: import, Found: parent.IsFound(import)))
            .OrderBy(item => item.Found);

        ReplaceItems(matches.Select(item => new DisplayPeImport(item.Import, module, item.Found)));
    }

    internal void SetRootImports(DependencyResult result) => ReplaceItems(RootImports(result));

    internal static IEnumerable<DisplayPeImport> RootImports(DependencyResult result)
    {
        foreach (var dll in result.Image.Imports)
        {
            if (!result.NativeImports.TryGetValue(dll.Name, out var resolved))
                continue;

            foreach (var import in dll.ImportList)
                yield return new DisplayPeImport(import, resolved, result.IsFound(import));
        }
    }
}
