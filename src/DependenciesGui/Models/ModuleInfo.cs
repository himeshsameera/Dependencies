using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dependencies.ClrPh;
using Dependencies.Properties;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection.PortableExecutable;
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
    private Characteristics? ImageType => (Characteristics?)Image?.Characteristics &
        (Characteristics.Dll | Characteristics.ExecutableImage);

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
        Characteristics.Dll or (Characteristics.Dll | Characteristics.ExecutableImage) => IconKind.Dll,
        Characteristics.ExecutableImage => IconKind.Executable,
        _ => IconKind.Binary
    };

    public IconKind? StatusIcon => Data.Resolution.Status switch
    {
        ResolutionStatus.UnresolvedTypeForwarder => IconKind.Forwarded,
        not ResolutionStatus.Resolved => IconKind.Missing,
        _ when (Flags & (ImportErrors | ModuleFlag.SXSManifestError)) != 0 => IconKind.Missing,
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

    public string Cpu => Data.Image?.Machine switch
    {
        null => null,
        Machine.I386 => "i386",
        Machine.Amd64 => "AMD64",
        Machine.IA64 => "IA64",
        Machine.ArmThumb2 => "ARM Thumb-2",
        Machine.Arm64 => "ARM64",
        _ => "Unknown"
    };

    public string Type => ImageType switch
    {
        null => null,
        Characteristics.Dll => "Dll",
        Characteristics.ExecutableImage => "Executable",
        Characteristics.Dll | Characteristics.ExecutableImage => "Dll; Executable",
        _ => ""
    };

    public ulong? FileSize => Image?.FileSize;
    public ulong? ImageBase => (ulong?)Image?.ImageBase;
    public int? VirtualSize => Image?.SizeOfImage;
    public ulong? EntryPoint => (ulong?)Image?.EntryPoint;
    public int? Subsystem => Image?.Subsystem;
    public string SubsystemVersion => Image?.SubsystemVersion is { } version ? $"{version.Item1}.{version.Item2}" : null;
    public int? Checksum => Image?.Checksum;
    public string ChecksumText => Image switch
    {
        null => "N/A",
        { ChecksumVerified: false } => $"0x{Checksum:x08}",
        { CorrectChecksum: true } => $"0x{Checksum:x08} (correct)",
        _ => $"0x{Checksum:x08} (incorrect)"
    };

    public string Status => Data.Resolution.Status switch
    {
        ResolutionStatus.ArchitectureMismatch =>
            $"{ModuleName} cannot be loaded due to an architecture mismatch.",
        ResolutionStatus.UnresolvedTypeForwarder =>
            $"The importing assembly only forwards types to {Data.Name}.\n" +
            $"Code that requests those types may fail because {Data.Name} could not be resolved.",
        _ when IsUnresolvedDelayLoad => $"{Data.Name} is delay-loaded and could not be found.\n" +
            "The importing module can load without it.\n" +
            $"Features that call functions from {Data.Name} may fail.",
        ResolutionStatus.Missing => $"{Data.Name} module could not be found on disk",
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
