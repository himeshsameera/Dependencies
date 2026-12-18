using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dependencies.ClrPh;
using Dependencies.Properties;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;

namespace Dependencies;

// Only managed data crosses from the analysis worker to the UI. No PE mapping is retained.
internal sealed class ModuleData
{
    public ModuleData(string name, PeSnapshot image, ModuleSearchStrategy location, ModuleFlag flags = 0, string importerPath = null)
    {
        Name = name;
        Location = image == null ? ModuleSearchStrategy.NOT_FOUND : location;
        Image = image;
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
    public PeSnapshot Image { get; }
    public string Filepath => Image?.Filepath;
    public PeProperties Properties => Image?.Properties;
    public IReadOnlyList<PeImportDll> Imports => Image?.Imports ?? [];
    public IReadOnlyList<PeExport> Exports => Image?.Exports ?? [];
    public bool IsClr => Image?.IsClr == true;
    public ModuleSearchStrategy Location { get; }
    public ModuleFlag Flags { get; set; }
}

public sealed partial class DisplayModuleInfo : ObservableObject, IFilterable
{
    internal ModuleData Data { get; }
    internal DependencyResult Dependencies { get; set; }
    private PeProperties Image => Data.Properties;
    private PeTypes? ImageType => (PeTypes?)Image?.Characteristics & (PeTypes.Dll | PeTypes.Executable);

    internal DisplayModuleInfo(ModuleData data)
    {
        Data = data;
        Flags = data.Flags;
        PropertyChangedEventManager.AddHandler(Settings.Default, FullPathChanged, nameof(Settings.FullPath));
    }

    private void FullPathChanged(object sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(ModuleName));
        OnPropertyChanged(nameof(ModuleLabel));
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status), nameof(StatusIcon), nameof(AdditionalStatusIcon), nameof(HasErrors), nameof(ModuleLabel))]
    private ModuleFlag flags;

    private bool IsMissingDelayLoad => Flags.HasFlag(ModuleFlag.DelayLoad | ModuleFlag.NotFound);
    public bool HasErrors => !IsMissingDelayLoad && (Flags & (ModuleFlag.NotFound | ModuleFlag.MissingImports)) != 0;

    public IconKind? Icon => ImageType switch
    {
        null => null,
        _ when Filepath.EndsWith(".sys", StringComparison.OrdinalIgnoreCase) => IconKind.Driver,
        _ when Data.IsClr => IconKind.Assembly,
        PeTypes.Dll or (PeTypes.Dll | PeTypes.Executable) => IconKind.Dll,
        PeTypes.Executable => IconKind.Executable,
        _ => IconKind.Binary
    };

    public IconKind? StatusIcon => Flags switch
    {
        _ when Flags.HasFlag(ModuleFlag.NotFound) => IconKind.Missing,
        _ when Flags.HasFlag(ModuleFlag.DelayLoad) => IconKind.DelayLoad,
        _ when (Flags & (ModuleFlag.MissingImports | ModuleFlag.SXSManifestError)) != 0 => IconKind.Missing,
        _ => null
    };

    public IconKind? AdditionalStatusIcon => IsMissingDelayLoad ? IconKind.DelayLoad : null;

    public string ModuleName
    {
        get
        {
            var path = Settings.Default.FullPath ? Filepath : null;
            return string.IsNullOrEmpty(Data.Host) ? path ?? Data.Name : $"{Data.Name} -> {path ?? Data.Host}";
        }
    }

    public string ModuleLabel => IsMissingDelayLoad ? $"{ModuleName} (missing, delay-loaded)" : ModuleName;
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

    public string Type => ImageType switch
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
        _ when IsMissingDelayLoad => $"{Data.Name} is delay-loaded and could not be found.\n" +
            "The importing module can load without it.\n" +
            $"Features that call functions from {Data.Name} may fail.",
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
    private void OpenNewApp() => Process.Start(Environment.ProcessPath, $"\"{Filepath}\"");

    [RelayCommand(CanExecute = nameof(HasFile))]
    private void OpenPeviewer()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "peview.exe");
        if (File.Exists(path))
            Process.Start(path, $"\"{Filepath}\"");
        else
            MessageBox.Show($"Could not find the PE viewer at {path}.");
    }
}
