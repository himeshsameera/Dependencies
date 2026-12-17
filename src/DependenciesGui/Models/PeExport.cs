using Dependencies.ClrPh;

namespace Dependencies;

public sealed class DisplayPeExport : DisplaySymbol
{
    public DisplayPeExport(PeExport export) : base(export.Name, export.ExportByOrdinal ? export.Ordinal : null)
    {
        Ordinal = export.Ordinal;
        bool forwarded = !string.IsNullOrEmpty(export.ForwardedName);
        VirtualAddress = forwarded ? export.ForwardedName : $"0x{export.VirtualAddress:x8}";
        Type = forwarded ? 1 : export.ExportByOrdinal ? 2 : export.Name.StartsWith("?") ? 3 : 0;
    }

    public string IconUri => Type switch
    {
        1 => "Images/export_forward.png",
        2 => "Images/export_ord.png",
        3 => "Images/export_cpp.png",
        _ => "Images/export_c.png"
    };

    public int Type { get; }
    public ushort Ordinal { get; }
    public string VirtualAddress { get; }

    public override string ToString() => $"{Ordinal} (0x{Ordinal:x04}), N/A, {Name}, {VirtualAddress}, {Demangler}";
}
