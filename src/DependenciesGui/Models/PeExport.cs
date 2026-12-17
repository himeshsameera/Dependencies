using Dependencies.ClrPh;

namespace Dependencies;

public sealed class DisplayPeExport : DisplaySymbol
{
    public DisplayPeExport(PeExport export) : base(export.Name, export.ExportByOrdinal ? export.Ordinal : null)
    {
        Ordinal = export.Ordinal;
        bool forwarded = !string.IsNullOrEmpty(export.ForwardedName);
        VirtualAddress = forwarded ? export.ForwardedName : $"0x{export.VirtualAddress:x8}";
        StatusIcon = forwarded ? IconKind.Forwarded : IconKind.Export;
        if (forwarded)
            Type = 1;
    }

    public ushort Ordinal { get; }
    public string VirtualAddress { get; }

    public override string ToString() => $"{Ordinal} (0x{Ordinal:x04}), N/A, {Name}, {VirtualAddress}, {Demangler}";
}
