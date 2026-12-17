using System;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dependencies.ClrPh;
using Dependencies.Properties;

namespace Dependencies;

public abstract partial class DisplaySymbol : ObservableObject, IFilterable
{
    private readonly string decorated;
    private readonly string undecorated;

    protected DisplaySymbol(string name, ushort? ordinal)
    {
        // Type 1 groups missing imports and forwarded exports without losing their symbol kind.
        (Type, Icon) = ordinal.HasValue ? (2, IconKind.Ordinal) : name.StartsWith('?') ? (3, IconKind.Cpp) : (0, IconKind.C);
        decorated = ordinal.HasValue ? $"Ordinal_{ordinal}" : name;
        var result = ordinal.HasValue ? "" : SymbolDemangler.UndecorateName(name);
        undecorated = result.Length > 0 ? result : decorated;
        if (undecorated != decorated)
            PropertyChangedEventManager.AddHandler(Settings.Default, UndecorateChanged, nameof(Settings.Undecorate));
    }

    private void UndecorateChanged(object sender, PropertyChangedEventArgs e) => OnPropertyChanged(nameof(Name));

    public int Type { get; protected init; }
    public IconKind Icon { get; }
    public IconKind StatusIcon { get; protected init; }
    public string Name => Settings.Default.Undecorate ? undecorated : decorated;
    public string Demangler => undecorated == decorated ? "None" : "LLVM";
    public virtual string FilterName => Name;

    [RelayCommand]
    private void QueryApi() => App.OpenUrl("https://learn.microsoft.com/search/?terms=" + Uri.EscapeDataString(Name));

    [RelayCommand]
    private void CopyName() => ClipboardHelper.CopyText(Name);
}
