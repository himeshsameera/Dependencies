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

internal static class DependencyLabels
{
    public static string FormatLabel(this Dependency dependency, string name, bool delayLoad) => dependency.Resolution.Status switch
    {
        ResolutionStatus.ArchitectureMismatch => $"{name} (architecture mismatch)",
        ResolutionStatus.ApiSetWithoutHost => $"{name} (optional, no API set host)",
        ResolutionStatus.UnresolvedTypeForwarder => $"{name} (forwarded types only)",
        ResolutionStatus.Missing when delayLoad => $"{name} (missing, delay-loaded)",
        _ => name
    };
}

public sealed partial class DisplayModuleInfo : ObservableObject, IFilterable
{
    private const ModuleFlag ImportErrors = ModuleFlag.MissingImports | ModuleFlag.UnreadableImports;
    internal Dependency Data { get; }
    private PeProperties Image => Data.Image?.Properties;
    private PeTypes? ImageType => (PeTypes?)Image?.Characteristics & (PeTypes.Dll | PeTypes.Executable);

    internal DisplayModuleInfo(Dependency data)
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
    [NotifyPropertyChangedFor(nameof(Status), nameof(StatusIcon), nameof(TreeStatusIcon), nameof(AdditionalStatusIcon),
        nameof(HasErrors), nameof(ModuleLabel))]
    private ModuleFlag flags;

    internal void IncludeImport(Dependency import)
    {
        // The list shows errors from any importer. A required import takes precedence over a delayed one.
        Flags |= import.Flags & ImportErrors;
        if (!import.Flags.HasFlag(ModuleFlag.DelayLoad))
            Flags &= ~ModuleFlag.DelayLoad;
    }

    private bool IsUnresolvedDelayLoad => Data.Image == null && Flags.HasFlag(ModuleFlag.DelayLoad);
    public bool HasErrors => Data.Image == null
        ? !IsUnresolvedDelayLoad && Data.Resolution.Status != ResolutionStatus.UnresolvedTypeForwarder
        : (Flags & ImportErrors) != 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status), nameof(TreeStatusIcon))]
    private bool hasChildErrors;

    public IconKind? Icon => ImageType switch
    {
        null => null,
        _ when Filepath.EndsWith(".sys", StringComparison.OrdinalIgnoreCase) => IconKind.Driver,
        _ when Data.Image.IsClr => IconKind.Assembly,
        PeTypes.Dll or (PeTypes.Dll | PeTypes.Executable) => IconKind.Dll,
        PeTypes.Executable => IconKind.Executable,
        _ => IconKind.Binary
    };

    public IconKind? StatusIcon => Flags switch
    {
        _ when Data.Resolution.Status == ResolutionStatus.UnresolvedTypeForwarder => IconKind.Forwarded,
        _ when Data.Image == null || (Flags & (ImportErrors | ModuleFlag.SXSManifestError)) != 0 => IconKind.Missing,
        _ when Flags.HasFlag(ModuleFlag.DelayLoad) => IconKind.DelayLoad,
        _ => null
    };

    public IconKind? TreeStatusIcon => HasChildErrors && !HasErrors ? IconKind.Warning : StatusIcon;

    public IconKind? AdditionalStatusIcon => StatusIcon == IconKind.Missing && Flags.HasFlag(ModuleFlag.DelayLoad)
        ? IconKind.DelayLoad : null;

    public string ModuleName
    {
        get
        {
            var path = Settings.Default.FullPath ? Filepath : null;
            return string.IsNullOrEmpty(Data.Resolution.Host) ? path ?? Data.Name : $"{Data.Name} -> {path ?? Data.Resolution.Host}";
        }
    }

    public string ModuleLabel => Data.FormatLabel(ModuleName, Flags.HasFlag(ModuleFlag.DelayLoad));
    public string Filepath => Data.Filepath;
    public string Location => Data.Resolution.Strategy?.ToString() ?? Data.Resolution.Status.ToString();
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
        _ when Data.Resolution.Status == ResolutionStatus.ArchitectureMismatch =>
            $"{ModuleName} cannot be loaded due to an architecture mismatch.",
        _ when Data.Resolution.Status == ResolutionStatus.UnresolvedTypeForwarder =>
            $"The importing assembly only forwards types to {Data.Name}.\n" +
            $"Code that requests those types may fail because {Data.Name} could not be resolved.",
        _ when IsUnresolvedDelayLoad => $"{Data.Name} is delay-loaded and could not be found.\n" +
            "The importing module can load without it.\n" +
            $"Features that call functions from {Data.Name} may fail.",
        _ when Data.Resolution.Status == ResolutionStatus.Missing => $"{Data.Name} module could not be found on disk",
        _ when Flags.HasFlag(ModuleFlag.UnreadableImports) => $"Some imports from {Filepath} are unreadable in the importing module.",
        _ when Flags.HasFlag(ModuleFlag.MissingImports) => $"{Filepath} module has missing imports",
        _ when Flags.HasFlag(ModuleFlag.DelayLoad) => $"{Filepath} module is delay-load",
        _ when HasChildErrors => $"{Filepath} module has an erroneous child module",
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
