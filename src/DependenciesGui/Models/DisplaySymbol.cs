using System;
using System.ComponentModel;
using System.Diagnostics;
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
        decorated = ordinal.HasValue ? $"Ordinal_{ordinal}" : name;
        var result = ordinal.HasValue ? "" : SymbolDemangler.UndecorateName(name);
        undecorated = result.Length > 0 ? result : decorated;
        if (undecorated != decorated)
            PropertyChangedEventManager.AddHandler(Settings.Default, UndecorateChanged, nameof(Settings.Undecorate));
    }

    private void UndecorateChanged(object sender, PropertyChangedEventArgs e) => OnPropertyChanged(nameof(Name));

    public string Name => Settings.Default.Undecorate ? undecorated : decorated;
    public string Demangler => undecorated == decorated ? "None" : "LLVM";
    public virtual string FilterName => Name;

    [RelayCommand]
    private void QueryApi() => Process.Start("https://learn.microsoft.com/search/?terms=" + Uri.EscapeDataString(Name));

    [RelayCommand]
    private void CopyName() => ClipboardHelper.CopyText(Name);
}
