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

internal readonly record struct ModuleListKey(ModuleCacheKey Module, bool IsAssemblyReference,
    ModuleSearchStrategy? UnresolvedStrategy, string FailedHost);

// Only managed data crosses from analysis to the UI. No PE mapping is retained.
internal sealed class ModuleData
{
    public ModuleData(string name, PeSnapshot image, ModuleSearchStrategy location, ModuleFlag flags = 0,
        string importerPath = null, bool isAssemblyReference = false)
    {
        Name = name;
        Location = image == null && location is not (ModuleSearchStrategy.ArchitectureMismatch
            or ModuleSearchStrategy.ApiSetWithoutHost or ModuleSearchStrategy.UnresolvedTypeForwarder)
            ? ModuleSearchStrategy.NOT_FOUND : location;
        Image = image;
        IsAssemblyReference = isAssemblyReference;
        Flags = Location == ModuleSearchStrategy.NOT_FOUND ? flags | ModuleFlag.NotFound : flags;

        // Show the host even when its DLL could not be found.
        if (!isAssemblyReference && (location == ModuleSearchStrategy.ApiSetSchema || image == null))
            Host = ModuleResolver.LookupApiSetLibrary(name, importerPath);
    }

    public string Name { get; }
    public string Host { get; }
    public PeSnapshot Image { get; }
    public string Filepath => Image?.Filepath;
    public PeProperties Properties => Image?.Properties;
    public IReadOnlyList<PeImportDll> Imports => Image?.Imports ?? [];
    public IReadOnlyList<PeExport> Exports => Image?.Exports ?? [];
    public bool IsClr => Image?.IsClr == true;
    public bool CanExpand => Imports.Count > 0 || IsClr;
    public bool IsAssemblyReference { get; }
    public ModuleSearchStrategy Location { get; }
    public ModuleFlag Flags { get; set; }

    // Keep managed bindings separate from native lookups, including when both fail.
    // Unresolved imports can have different causes or API set hosts even when their names match.
    public ModuleListKey ListKey => new(new ModuleCacheKey(Name, Filepath), IsAssemblyReference,
        Filepath == null ? Location : null, Filepath == null ? Host?.ToUpperInvariant() : null);

    public string FormatLabel(string name, bool delayLoad) => Location switch
    {
        ModuleSearchStrategy.ArchitectureMismatch => $"{name} (architecture mismatch)",
        ModuleSearchStrategy.ApiSetWithoutHost => $"{name} (optional, no API set host)",
        ModuleSearchStrategy.UnresolvedTypeForwarder => $"{name} (forwarded types only)",
        ModuleSearchStrategy.NOT_FOUND when delayLoad => $"{name} (missing, delay-loaded)",
        _ => name
    };
}

public sealed partial class DisplayModuleInfo : ObservableObject, IFilterable
{
    private const ModuleFlag ImportErrors = ModuleFlag.MissingImports | ModuleFlag.UnreadableImports;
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
    [NotifyPropertyChangedFor(nameof(Status), nameof(StatusIcon), nameof(TreeStatusIcon), nameof(AdditionalStatusIcon),
        nameof(HasErrors), nameof(ModuleLabel))]
    private ModuleFlag flags;

    internal void IncludeImport(ModuleData import)
    {
        // The list shows errors from any importer. A required import takes precedence over a delayed one.
        Flags |= import.Flags & ImportErrors;
        if (!import.Flags.HasFlag(ModuleFlag.DelayLoad))
            Flags &= ~ModuleFlag.DelayLoad;
    }

    private bool IsUnresolvedDelayLoad => Data.Image == null && Flags.HasFlag(ModuleFlag.DelayLoad);
    public bool HasErrors => Data.Image == null
        ? !IsUnresolvedDelayLoad && Location != ModuleSearchStrategy.UnresolvedTypeForwarder
        : (Flags & ImportErrors) != 0;
    internal bool HasChildErrors => Flags.HasFlag(ModuleFlag.ChildrenError);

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
        _ when Location == ModuleSearchStrategy.UnresolvedTypeForwarder => IconKind.Forwarded,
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
            return string.IsNullOrEmpty(Data.Host) ? path ?? Data.Name : $"{Data.Name} -> {path ?? Data.Host}";
        }
    }

    public string ModuleLabel => Data.FormatLabel(ModuleName, Flags.HasFlag(ModuleFlag.DelayLoad));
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
        _ when Location == ModuleSearchStrategy.ArchitectureMismatch =>
            $"{ModuleName} cannot be loaded due to an architecture mismatch.",
        _ when Location == ModuleSearchStrategy.UnresolvedTypeForwarder =>
            $"The importing assembly only forwards types to {Data.Name}.\n" +
            $"Code that requests those types may fail because {Data.Name} could not be resolved.",
        _ when IsUnresolvedDelayLoad => $"{Data.Name} is delay-loaded and could not be found.\n" +
            "The importing module can load without it.\n" +
            $"Features that call functions from {Data.Name} may fail.",
        _ when Flags.HasFlag(ModuleFlag.NotFound) => $"{Data.Name} module could not be found on disk",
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
