using Dependencies.ClrPh;
using Dependencies.Properties;
using System.ComponentModel;

namespace Dependencies;

public sealed class DisplayPeImport : DisplaySymbol
{
    private readonly PeImport import;
    private readonly string modulePath;

    public DisplayPeImport(PeImport import, string modulePath, bool found)
        : base(import.Name, import.ImportByOrdinal ? import.Ordinal : null)
    {
        this.import = import;
        this.modulePath = modulePath;
        StatusIcon = found ? IconKind.Found : IconKind.Missing;
        AdditionalStatusIcon = import.DelayImport ? IconKind.DelayLoad : null;
        if (!found)
            Type = 1;
        PropertyChangedEventManager.AddHandler(Settings.Default, FullPathChanged, nameof(Settings.FullPath));
    }

    private void FullPathChanged(object sender, PropertyChangedEventArgs e) => OnPropertyChanged(nameof(ModuleName));

    public ushort? Hint => import.ImportByOrdinal ? null : import.Hint;
    public ushort? Ordinal => import.ImportByOrdinal ? import.Ordinal : null;
    public string ModuleName => Settings.Default.FullPath && modulePath != null ? modulePath : import.ModuleName;
    public override string FilterName => $"{ModuleName}:{Name}";
    public bool DelayImport => import.DelayImport;

    public override string ToString() =>
        $"{Format(Ordinal)}, {Format(Hint)}, {Name}, {ModuleName}, {DelayImport}";

    private static string Format(ushort? value) => value.HasValue ? $"{value} (0x{value:x08})" : "N/A";
}
