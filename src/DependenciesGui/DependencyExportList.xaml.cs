using Dependencies.ClrPh;

namespace Dependencies;

public sealed partial class DependencyExportList : DependencyCustomListView
{
    public DependencyExportList() => InitializeComponent();

    internal void SetExports(IEnumerable<PeExport> exports) =>
        ReplaceItems(exports.Select(export => new DisplayPeExport(export)));
}
