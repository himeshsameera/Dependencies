namespace Dependencies;

public sealed partial class DependencyImportList : DependencyGrid
{
    public DependencyImportList() => InitializeComponent();

    internal void SetImports(DependencyResult result, Dependency module = null) =>
        ReplaceItems(ImportRows(result, module));

    internal static IEnumerable<DisplayPeImport> ImportRows(DependencyResult result, Dependency module = null)
    {
        var matches = result.GetNativeImports(module);
        // Only a selected tree edge puts missing symbols first.
        if (module != null)
            matches = matches.OrderBy(item => item.Found);
        return matches.Select(item => new DisplayPeImport(item.Import, item.Module, item.Found));
    }
}
