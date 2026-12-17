using System.ComponentModel;
using Dependencies.ClrPh;
using Dependencies.Properties;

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
        string kind = import.ImportByOrdinal ? "ord" : import.Name.StartsWith("?") ? "cpp" : "c";
        IconUri = $"Images/import_{kind}_{(found ? "found" : "not_found")}.png";
        Type = !found ? 1 : import.ImportByOrdinal ? 2 : kind == "cpp" ? 3 : 0;
        PropertyChangedEventManager.AddHandler(Settings.Default, FullPathChanged, nameof(Settings.FullPath));
    }

    private void FullPathChanged(object sender, PropertyChangedEventArgs e) => OnPropertyChanged(nameof(ModuleName));

    public string IconUri { get; }
    public int Type { get; }
    public ushort? Hint => import.ImportByOrdinal ? null : import.Hint;
    public ushort? Ordinal => import.ImportByOrdinal ? import.Ordinal : null;
    public string ModuleName => Settings.Default.FullPath && modulePath != null ? modulePath : import.ModuleName;
    public override string FilterName => $"{ModuleName}:{Name}";
    public bool DelayImport => import.DelayImport;

    public override string ToString() =>
        $"{Format(Ordinal)}, {Format(Hint)}, {Name}, {ModuleName}, {DelayImport}, {Demangler}";

    private static string Format(ushort? value) => value.HasValue ? $"{value} (0x{value:x08})" : "N/A";
}
