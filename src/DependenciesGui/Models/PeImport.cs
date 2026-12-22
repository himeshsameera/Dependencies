using Dependencies.ClrPh;
using Dependencies.Properties;
using System.ComponentModel;

namespace Dependencies;

public sealed class DisplayPeImport : DisplaySymbol
{
    private readonly PeImport import;
    private readonly Dependency module;

    internal DisplayPeImport(PeImport import, Dependency module, bool found)
        : base(import.Name, import.ImportByOrdinal ? import.Ordinal : null)
    {
        this.import = import;
        this.module = module;
        if (module.Resolution.Status == ResolutionStatus.ApiSetWithoutHost)
            StatusIcon = IconKind.DelayLoad;
        else
        {
            StatusIcon = found ? IconKind.Found : IconKind.Missing;
            AdditionalStatusIcon = import.DelayImport ? IconKind.DelayLoad : null;
            if (!found)
                Type = 1;
        }
        PropertyChangedEventManager.AddHandler(Settings.Default, FullPathChanged, nameof(Settings.FullPath));
    }

    private void FullPathChanged(object sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(ModuleName));
        OnPropertyChanged(nameof(ModuleLabel));
    }

    public ushort? Hint => import.ImportByOrdinal ? null : import.Hint;
    public ushort? Ordinal => import.ImportByOrdinal ? import.Ordinal : null;
    public string ModuleName => Settings.Default.FullPath ? module.Filepath ?? import.ModuleName : import.ModuleName;
    public string ModuleLabel => module.FormatLabel(ModuleName, DelayImport);
    public override string FilterName => $"{ModuleName}:{Name}";
    public bool DelayImport => import.DelayImport;

    public override string ToString() =>
        $"{Format(Ordinal)}, {Format(Hint)}, {Name}, {ModuleName}, {DelayImport}";

    private static string Format(ushort? value) => value.HasValue ? $"{value} (0x{value:x08})" : "N/A";
}
