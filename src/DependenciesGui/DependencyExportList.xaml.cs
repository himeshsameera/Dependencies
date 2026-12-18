using Dependencies.ClrPh;

namespace Dependencies;

public sealed partial class DependencyExportList : DependencyCustomListView
{
    public DependencyExportList() => InitializeComponent();

    internal void SetExports(IEnumerable<PeExport> exports)
    {
        Items.Clear();
        ClearSort();
        foreach (var export in exports)
            Items.Add(new DisplayPeExport(export));
    }
}
