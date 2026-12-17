using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dependencies.ClrPh;
using Dependencies.Properties;

namespace Dependencies;

// Only managed data crosses from the analysis worker to the UI. No PE mapping is retained.
internal sealed class ModuleData
{
    public ModuleData(string name, PE image, ModuleSearchStrategy location, ModuleFlag flags = 0, string importerPath = null)
    {
        Name = name;
        Location = image == null ? ModuleSearchStrategy.NOT_FOUND : location;
        Filepath = image?.Filepath;
        Properties = image?.Properties;
        Imports = image?.GetImports() ?? [];
        Exports = image?.GetExports() ?? [];
        IsClr = image?.IsClrDll() == true;
        Flags = image == null ? flags | ModuleFlag.NotFound : flags;

        // Show the host even when its DLL could not be found.
        if (location == ModuleSearchStrategy.ApiSetSchema || image == null)
            Host = ModuleResolver.LookupApiSetLibrary(name, importerPath);

        if (!string.IsNullOrEmpty(Host))
        {
            Flags |= ModuleFlag.ApiSet;
            if (name.StartsWith("ext-", StringComparison.OrdinalIgnoreCase))
                Flags |= ModuleFlag.ApiSetExt;
        }
    }

    public string Name { get; }
    public string Host { get; }
    public string Filepath { get; }
    public PeProperties Properties { get; }
    public List<PeImportDll> Imports { get; }
    public List<PeExport> Exports { get; }
    public bool IsClr { get; }
    public ModuleSearchStrategy Location { get; }
    public ModuleFlag Flags { get; set; }
}

public sealed partial class DisplayModuleInfo : ObservableObject, IFilterable
{
    internal ModuleData Data { get; }
    private PeProperties Image => Data.Properties;

    internal DisplayModuleInfo(ModuleData data)
    {
        Data = data;
        Flags = data.Flags;
        PropertyChangedEventManager.AddHandler(Settings.Default, FullPathChanged, nameof(Settings.FullPath));
    }

    private void FullPathChanged(object sender, PropertyChangedEventArgs e) => OnPropertyChanged(nameof(ModuleName));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status), nameof(Overlay), nameof(HasErrors))]
    private ModuleFlag flags;

    private BitmapSource icon;
    public BitmapSource Icon => icon ??= ShellIcon.GetSmallIcon(Filepath);
    public bool HasErrors => (Flags & (ModuleFlag.NotFound | ModuleFlag.MissingImports)) != 0;

    public BitmapSource Overlay => Flags switch
    {
        _ when (Flags & (ModuleFlag.NotFound | ModuleFlag.ApiSetExt)) == ModuleFlag.NotFound => ShellIcon.Invalid,
        _ when Flags.HasFlag(ModuleFlag.DelayLoad) => ShellIcon.DelayLoad,
        _ when (Flags & (ModuleFlag.MissingImports | ModuleFlag.SXSManifestError)) != 0 => ShellIcon.Invalid,
        _ when Flags.HasFlag(ModuleFlag.ClrReference) => ShellIcon.ClrReference,
        _ => null
    };

    public string ModuleName
    {
        get
        {
            string path = Settings.Default.FullPath ? Filepath : null;
            return string.IsNullOrEmpty(Data.Host) ? path ?? Data.Name : $"{Data.Name} -> {path ?? Data.Host}";
        }
    }

    public string Filepath => Data.Filepath;
    public ModuleSearchStrategy Location => Data.Location;
    public override string ToString() => ModuleName;
    public string FilterName => ModuleName;

    public string Cpu => (ushort?)Image?.Machine switch
    {
        null => null,
        0x014c => "i386",
        0x8664 => "AMD64",
        0x0200 => "IA64",
        0x01c4 => "ARM Thumb-2",
        0xAA64 => "ARM64",
        _ => "Unknown"
    };

    public string Type => ((PeTypes?)Image?.Characteristics & (PeTypes.Dll | PeTypes.Executable)) switch
    {
        null => null,
        PeTypes.Dll => "Dll",
        PeTypes.Executable => "Executable",
        PeTypes.Dll | PeTypes.Executable => "Dll; Executable",
        _ => ""
    };

    public ulong? FileSize => Image?.FileSize;
    public ulong? ImageBase => (ulong?)Image?.ImageBase;
    public int? VirtualSize => Image?.SizeOfImage;
    public ulong? EntryPoint => (ulong?)Image?.EntryPoint;
    public int? Subsystem => Image?.Subsystem;
    public string SubsystemVersion => Image?.SubsystemVersion is { } version ? $"{version.Item1}.{version.Item2}" : null;
    public int? Checksum => Image?.Checksum;
    public bool? CorrectChecksum => Image?.ChecksumVerified == true ? Image.CorrectChecksum : null;

    public string Status => Flags switch
    {
        _ when Flags.HasFlag(ModuleFlag.NotFound) => $"{Data.Name} module could not be found on disk",
        _ when Flags.HasFlag(ModuleFlag.MissingImports) => $"{Filepath} module has missing imports",
        _ when Flags.HasFlag(ModuleFlag.DelayLoad) => $"{Filepath} module is delay-load",
        _ when Flags.HasFlag(ModuleFlag.ChildrenError) => $"{Filepath} module has an erroneous child module",
        _ when Flags.HasFlag(ModuleFlag.SXSManifestError) => $"{Filepath} module has an erroneous manifest file",
        _ => $"{Filepath} module loaded correctly"
    };

    private bool HasFile => Filepath != null;

    [RelayCommand(CanExecute = nameof(HasFile))]
    private void CopyFilePath() => ClipboardHelper.CopyText(Filepath);

    [RelayCommand(CanExecute = nameof(HasFile))]
    private void CopyFile() => Clipboard.SetFileDropList(new StringCollection { Filepath });

    [RelayCommand(CanExecute = nameof(HasFile))]
    private void OpenInExplorer() => Process.Start("explorer.exe", $"/select,\"{Filepath}\"");

    [RelayCommand(CanExecute = nameof(HasFile))]
    private void OpenNewApp() => Process.Start(System.Windows.Forms.Application.ExecutablePath, $"\"{Filepath}\"");

    [RelayCommand(CanExecute = nameof(HasFile))]
    private void OpenPeviewer()
    {
        string path = Settings.Default.PeViewerPath;
        if (!string.IsNullOrEmpty(path) && !Path.IsPathRooted(path))
            path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, path);

        if (File.Exists(path))
            Process.Start(path, $"\"{Filepath}\"");
        else
            MessageBox.Show($"Could not find the PE viewer at {path}.");
    }
}
