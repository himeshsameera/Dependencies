using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.ComponentModel;
using System.Windows.Input;
using System.Diagnostics;
using System.Windows.Data;
using Microsoft.Win32;

using Mono.Cecil;
using Dependencies.ClrPh;

namespace Dependencies;

/// <summary>
/// ImportContext : Describe an import module parsed from a PE.
/// Only used during the dependency tree building phase
/// </summary>
public struct ImportContext
{
    public ImportContext(string moduleName, ModuleSearchStrategy location, PE module, ModuleFlag flags = ModuleFlag.NoFlag,
        string importerPath = null)
    {
        ModuleName = moduleName;
        ModuleLocation = location;
        PeProperties = module;
        PeFilePath = module?.Filepath;
        Flags = flags;
        if (module == null)
            Flags |= ModuleFlag.NotFound;

        // Keep the host name visible in the tree even when the host DLL is missing.
        ApiSetModuleName = location == ModuleSearchStrategy.ApiSetSchema || module == null
            ? BinaryCache.LookupApiSetLibrary(moduleName, importerPath)
            : null;
        IsApiSet = !string.IsNullOrEmpty(ApiSetModuleName);
        if (IsApiSet)
        {
            Flags |= ModuleFlag.ApiSet;
            if (moduleName.StartsWith("ext-", StringComparison.OrdinalIgnoreCase))
                Flags |= ModuleFlag.ApiSetExt;
        }
    }

    // Import "identifier"
    public string ModuleName;

    // Return how the module was found (NOT_FOUND otherwise)
    public ModuleSearchStrategy ModuleLocation;

    // If found, set the filepath and parsed PE, otherwise it's null
    public string PeFilePath;
    public PE PeProperties;

    // Some imports are from api sets
    public bool IsApiSet;
    public string ApiSetModuleName;

    // module flag attributes
    public ModuleFlag Flags;
}


/// <summary>
/// Dependency tree building behaviour.
/// A full recursive dependency tree can be memory intensive, therefore the
/// choice is left to the user to override the default behaviour.
/// </summary>
public class TreeBuildingBehaviour : IValueConverter
{
    public enum DependencyTreeBehaviour
    {
        ChildOnly,
        RecursiveOnlyOnDirectImports,
        Recursive,

    }

    public static DependencyTreeBehaviour GetGlobalBehaviour()
    {
        return (DependencyTreeBehaviour)(new TreeBuildingBehaviour()).Convert(
            Dependencies.Properties.Settings.Default.TreeBuildBehaviour,
            null,// targetType
            null,// parameter
            null // System.Globalization.CultureInfo
        );
    }

    #region TreeBuildingBehaviour.IValueConverter_contract
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        string StrBehaviour = (string)value;

        switch (StrBehaviour)
        {
            default:
            case "ChildOnly":
                return DependencyTreeBehaviour.ChildOnly;
            case "RecursiveOnlyOnDirectImports":
                return DependencyTreeBehaviour.RecursiveOnlyOnDirectImports;
            case "Recursive":
                return DependencyTreeBehaviour.Recursive;
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        DependencyTreeBehaviour Behaviour = (DependencyTreeBehaviour)value;

        switch (Behaviour)
        {
            default:
            case DependencyTreeBehaviour.ChildOnly:
                return "ChildOnly";
            case DependencyTreeBehaviour.RecursiveOnlyOnDirectImports:
                return "RecursiveOnlyOnDirectImports";
            case DependencyTreeBehaviour.Recursive:
                return "Recursive";
        }
    }
    #endregion TreeBuildingBehaviour.IValueConverter_contract
}

/// <summary>
/// Dependency tree building behaviour.
/// A full recursive dependency tree can be memory intensive, therefore the
/// choice is left to the user to override the default behaviour.
/// </summary>
public class BinaryCacheOption : IValueConverter
{
    [TypeConverter(typeof(EnumToStringUsingDescription))]
    public enum BinaryCacheOptionValue
    {
        [Description("No (faster, but locks dll until Dependencies is closed)")]
        No = 0,

        [Description("Yes (prevents file locking issues)")]
        Yes = 1
    }

    public static BinaryCacheOptionValue GetGlobalBehaviour()
    {
        return (BinaryCacheOptionValue)(new BinaryCacheOption()).Convert(
            Dependencies.Properties.Settings.Default.BinaryCacheOptionValue,
            null,// targetType
            null,// parameter
            null // System.Globalization.CultureInfo
        );
    }

    #region BinaryCacheOption.IValueConverter_contract
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        bool StrOption = (bool)value;

        switch (StrOption)
        {
            default:
            case true:
                return BinaryCacheOptionValue.Yes;
            case false:
                return BinaryCacheOptionValue.No;
        }

    }

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        BinaryCacheOptionValue Behaviour = (BinaryCacheOptionValue)(int)value;

        switch (Behaviour)
        {
            default:
            case BinaryCacheOptionValue.Yes:
                return true;
            case BinaryCacheOptionValue.No:
                return false;
        }
    }
    #endregion BinaryCacheOption.IValueConverter_contract
}

public class EnumToStringUsingDescription : TypeConverter
{
    public override bool CanConvertFrom(ITypeDescriptorContext context, Type sourceType)
    {
        return (sourceType.Equals(typeof(Enum)));
    }

    public override bool CanConvertTo(ITypeDescriptorContext context, Type destinationType)
    {
        return destinationType.Equals(typeof(string));
    }

    public override object ConvertFrom(ITypeDescriptorContext context, System.Globalization.CultureInfo culture, object value)
    {
        return base.ConvertFrom(context, culture, value);
    }

    public override object ConvertTo(ITypeDescriptorContext context, System.Globalization.CultureInfo culture, object value, Type destinationType)
    {
        if (!destinationType.Equals(typeof(string)))
        {
            throw new ArgumentException("Can only convert to string.", "destinationType");
        }

        if (!value.GetType().BaseType.Equals(typeof(Enum)))
        {
            throw new ArgumentException("Can only convert an instance of enum.", "value");
        }

        string name = value.ToString();
        object[] attrs =
            value.GetType().GetField(name).GetCustomAttributes(typeof(DescriptionAttribute), false);
        return (attrs.Length > 0) ? ((DescriptionAttribute)attrs[0]).Description : name;
    }
}

/// <summary>
/// User context of every dependency tree node.
/// </summary>
public struct DependencyNodeContext
{
    public DependencyNodeContext(DependencyNodeContext other)
    {
        ModuleInfo = other.ModuleInfo;
        IsDummy = other.IsDummy;
    }

    /// <summary>
    /// We use a WeakReference to point towars a DisplayInfoModule
    /// in order to reduce memory allocations.
    /// </summary>
    public WeakReference ModuleInfo;

    /// <summary>
    /// Depending on the dependency tree behaviour, we may have to
    /// set up "dummy" nodes in order for the parent to display the ">" button.
    /// Those dummy are usually destroyed when their parents is expandend and imports resolved.
    /// </summary>
    public bool IsDummy;
}

/// <summary>
/// Deprendency Tree custom node. It's DataContext is a DependencyNodeContext struct
/// </summary>
public class ModuleTreeViewItem : TreeViewItem, INotifyPropertyChanged
{
    public event PropertyChangedEventHandler PropertyChanged;

    public ModuleTreeViewItem()
    {
        _importsVerified = false;
        _Parent = null;
        Dependencies.Properties.Settings.Default.PropertyChanged += this.ModuleTreeViewItem_PropertyChanged;
    }

    public ModuleTreeViewItem(ModuleTreeViewItem Parent)
    {
        _importsVerified = false;
        _Parent = Parent;
        Dependencies.Properties.Settings.Default.PropertyChanged += this.ModuleTreeViewItem_PropertyChanged;
    }

    public ModuleTreeViewItem(ModuleTreeViewItem Other, ModuleTreeViewItem Parent)
    {
        _importsVerified = false;
        _Parent = Parent;
        this.DataContext = new DependencyNodeContext((DependencyNodeContext)Other.DataContext);
        Dependencies.Properties.Settings.Default.PropertyChanged += this.ModuleTreeViewItem_PropertyChanged;
    }

    #region PropertyEventHandlers
    public virtual void OnPropertyChanged(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private void ModuleTreeViewItem_PropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == "FullPath")
        {
            this.Header = (object)GetTreeNodeHeaderName(Dependencies.Properties.Settings.Default.FullPath);
        }
    }
    #endregion PropertyEventHandlers

    #region Getters

    public string GetTreeNodeHeaderName(bool FullPath)
    {
        return (((DependencyNodeContext)this.DataContext).ModuleInfo.Target as DisplayModuleInfo).ModuleName;
    }

    public string ModuleFilePath
    {
        get
        {
            return (((DependencyNodeContext)this.DataContext).ModuleInfo.Target as DisplayModuleInfo).Filepath;
        }
    }

    public ModuleTreeViewItem ParentModule
    {
        get
        {
            return _Parent;
        }
    }


    public ModuleFlag Flags
    {
        get
        {
            return ModuleInfo.Flags;
        }
    }

    private bool _has_error;

    public bool HasErrors
    {
        get
        {
            if (!_importsVerified)
            {
                _has_error = VerifyModuleImports();
                _importsVerified = true;

                // Update tooltip only once some basic checks are done
                this.ToolTip = ModuleInfo.Status;
            }

            // propagate error for parent
            if (_has_error)
            {
                ModuleTreeViewItem ParentModule = this.ParentModule;
                if (ParentModule != null)
                {
                    ParentModule.HasChildErrors = true;
                }
            }

            return _has_error;
        }

        set
        {
            if (value == _has_error) return;
            _has_error = value;
            OnPropertyChanged("HasErrors");
        }
    }


    public string Tooltip
    {
        get
        {
            return ModuleInfo.Status;
        }
    }

    public bool HasChildErrors
    {
        get
        {
            return _has_child_errors;
        }
        set
        {
            if (value)
            {
                ModuleInfo.Flags |= ModuleFlag.ChildrenError;
            }
            else
            {
                ModuleInfo.Flags &= ~ModuleFlag.ChildrenError;
            }

            ToolTip = ModuleInfo.Status;
            _has_child_errors = true;
            OnPropertyChanged("HasChildErrors");

            // propagate error for parent
            ModuleTreeViewItem ParentModule = this.ParentModule;
            if (ParentModule != null)
            {
                ParentModule.HasChildErrors = true;
            }
        }
    }

    public DisplayModuleInfo ModuleInfo
    {
        get
        {
            return (((DependencyNodeContext)this.DataContext).ModuleInfo.Target as DisplayModuleInfo);
        }
    }

    /// <summary>
    /// Same as one of parents, should not be expanded
    /// </summary>
    /// <returns>true, if same as one of parents</returns>
    public bool IsRecursive()
    {
        var node = this;
        while (node.ParentModule != null)
        {
            node = node.ParentModule;
            if (node == this || node.ModuleFilePath == this.ModuleFilePath)
            {
                return true;
            }
        }
        return false;
    }

    private bool VerifyModuleImports()
    {

        // current module has issues
        if ((Flags & (ModuleFlag.NotFound | ModuleFlag.MissingImports | ModuleFlag.ChildrenError)) != 0)
        {
            return true;
        }

        // no parent : it's probably the root item
        ModuleTreeViewItem ParentModule = this.ParentModule;
        if (ParentModule == null)
        {
            return false;
        }

        // Check we have any imports issues
        foreach (PeImportDll DllImport in ParentModule.ModuleInfo.Imports)
        {
            if (!string.Equals(DllImport.Name, ModuleInfo._Name, StringComparison.OrdinalIgnoreCase))
                continue;



            List<Tuple<PeImport, bool>> resolvedImports = BinaryCache.LookupImports(DllImport, ModuleInfo.Filepath);
            if (resolvedImports.Count == 0)
            {
                return true;
            }

            foreach (var Import in resolvedImports)
            {
                if (!Import.Item2)
                {
                    return true;
                }
            }
        }



        return false;
    }



    #endregion Getters

    private ModuleTreeViewItem _Parent;
    private bool _importsVerified;
    private bool _has_child_errors;


}


/// <summary>
/// Dependemcy tree analysis window for a given PE.
/// </summary>
public partial class DependencyWindow : TabItem
{

    PE Pe;
    public string RootFolder;
    public string WorkingDirectory;
    string Filename;
    PhSymbolProvider SymPrv;
    SxsEntries SxsEntriesCache;
    ManagedAssemblySearch managedAssemblySearch;
    ModulesCache ProcessedModulesCache;
    bool _DisplayWarning;

    public List<string> CustomSearchFolders;

    #region PublicAPI
    public DependencyWindow(string Filename, List<string> CustomSearchFolders = null)
    {
        InitializeComponent();

        if (CustomSearchFolders != null)
        {
            this.CustomSearchFolders = CustomSearchFolders;
        }
        else
        {
            this.CustomSearchFolders = new List<string>();
        }

        this.Filename = Filename;
        this.WorkingDirectory = Path.GetDirectoryName(this.Filename);
        InitializeView();
    }

    public void InitializeView()
    {
        if (!NativeFile.Exists(this.Filename))
        {
            MessageBox.Show(
                string.Format("{0:s} is not present on the disk", this.Filename),
                "Invalid PE",
                MessageBoxButton.OK
            );

            return;
        }

        this.Pe = (Application.Current as App).LoadBinary(this.Filename);
        if (this.Pe == null || !this.Pe.LoadSuccessful)
        {
            MessageBox.Show(
                string.Format("{0:s} is not a valid PE-COFF file", this.Filename),
                "Invalid PE",
                MessageBoxButton.OK
            );

            return;
        }

        this.SymPrv = new PhSymbolProvider();
        this.RootFolder = Path.GetDirectoryName(this.Filename);
        FindPe.InvalidateTargetProcessor(Pe);
        this.SxsEntriesCache = SxsManifest.GetSxsEntries(this.Pe);
        managedAssemblySearch = new ManagedAssemblySearch(Pe.Filepath);
        this.ProcessedModulesCache = new ModulesCache();
        this._DisplayWarning = false;

        // TODO : Find a way to properly bind commands instead of using this hack
        this.ModulesList.Items.Clear();
        this.ModulesList.DoFindModuleInTreeCommand = DoFindModuleInTree;
        this.ModulesList.ConfigureSearchOrderCommand = ConfigureSearchOrderCommand;

        var RootFilename = Path.GetFileName(this.Filename);
        ModuleFlag flag = (ModuleFlag)0;
        if (SxsEntriesCache.HasError)
        {
            flag |= ModuleFlag.SXSManifestError;
        }
        var RootModule = new DisplayModuleInfo(RootFilename, this.Pe, ModuleSearchStrategy.ROOT, flag);
        this.ProcessedModulesCache.Add(new ModuleCacheKey(RootFilename, this.Filename), RootModule);
        this.ModulesList.AddModule(RootModule);

        ModuleTreeViewItem treeNode = new ModuleTreeViewItem();
        DependencyNodeContext childTreeInfoContext = new DependencyNodeContext()
        {
            ModuleInfo = new WeakReference(RootModule),
            IsDummy = false
        };

        treeNode.DataContext = childTreeInfoContext;
        treeNode.Header = treeNode.GetTreeNodeHeaderName(Dependencies.Properties.Settings.Default.FullPath);
        treeNode.IsExpanded = true;

        this.DllTreeView.Items.Clear();
        this.DllTreeView.Items.Add(treeNode);

        // Recursively construct tree of dll imports
        ConstructDependencyTree(treeNode, this.Pe);
    }
    #endregion PublicAPI



    #region TreeConstruction

    private ImportContext ResolveImport(IGrouping<string, PeImportDll> imports, string importerPath)
    {
        var delayLoad = imports.All(import => import.IsDelayLoad());
        var (strategy, module) = BinaryCache.ResolveImport(Pe, imports.Key, SxsEntriesCache,
            CustomSearchFolders, WorkingDirectory, isRequired: !delayLoad, importerPath: importerPath);
        var context = new ImportContext(imports.Key, strategy, module,
            delayLoad ? ModuleFlag.DelayLoad : ModuleFlag.NoFlag, importerPath);
        if (module == null)
            return context;

        var exports = module.GetExports();
        if (imports.Any(descriptor => BinaryCache.LookupImports(descriptor, exports).Any(import => !import.Item2)))
            context.Flags |= ModuleFlag.MissingImports;

        return context;
    }

    private void TriggerWarningOnAppvIsvImports(string DllImportName)
    {
        if (string.Compare(DllImportName, "AppvIsvSubsystems32.dll", StringComparison.OrdinalIgnoreCase) == 0 ||
                string.Compare(DllImportName, "AppvIsvSubsystems64.dll", StringComparison.OrdinalIgnoreCase) == 0)
        {
            if (!this._DisplayWarning)
            {
                MessageBoxResult result = MessageBox.Show(
                "This binary use the App-V containerization technology which fiddle with search directories and PATH env in ways Dependencies can't handle.\n\nFollowing results are probably not quite exact.",
                "App-V ISV disclaimer"
                );

                this._DisplayWarning = true; // prevent the same warning window to popup several times
            }

        }
    }

    private void ProcessAppInitDlls(Dictionary<string, ImportContext> NewTreeContexts, PE AnalyzedPe, ImportContext ImportModule)
    {
        List<PeImportDll> PeImports = AnalyzedPe.GetImports();

        // only user32 triggers appinit dlls
        string User32Filepath = Path.Combine(FindPe.GetSystemPath(this.Pe), "user32.dll");
        if (ImportModule.PeFilePath != User32Filepath)
        {
            return;
        }

        string AppInitRegistryKey = FindPe.GetTargetProcessor(this.Pe) switch
        {
            "arm" => @"SOFTWARE\WowAA32Node\Microsoft\Windows NT\CurrentVersion\Windows",
            "x86" => @"SOFTWARE\Wow6432Node\Microsoft\Windows NT\CurrentVersion\Windows",
            _ => @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows"
        };

        // Opening registry values
        RegistryKey localKey = RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, RegistryView.Registry64);
        localKey = localKey.OpenSubKey(AppInitRegistryKey);
        int LoadAppInitDlls = (int)localKey.GetValue("LoadAppInit_DLLs", 0);
        string AppInitDlls = (string)localKey.GetValue("AppInit_DLLs", "");
        if (LoadAppInitDlls == 0 || string.IsNullOrEmpty(AppInitDlls))
        {
            return;
        }

        // Extremely crude parser. TODO : Add support for quotes wrapped paths with spaces
        foreach (var AppInitDll in AppInitDlls.Split(' '))
        {
            Debug.WriteLine("AppInit loading " + AppInitDll);

            // Do not process twice the same imported module
            if (PeImports.Exists(module => string.Equals(module.Name, AppInitDll, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (NewTreeContexts.ContainsKey(AppInitDll))
            {
                continue;
            }

            var (strategy, module) = BinaryCache.ResolveModule(
                this.Pe,
                AppInitDll,
                this.SxsEntriesCache,
                this.CustomSearchFolders,
                this.WorkingDirectory
            );
            if (strategy == ModuleSearchStrategy.ApiSetWithoutHost)
                continue;

            NewTreeContexts.Add(AppInitDll, new ImportContext(AppInitDll, ModuleSearchStrategy.AppInitDLL, module));
        }
    }

    private static ModuleDefinition ReadManagedModule(FileStream stream)
    {
        try
        {
            return ModuleDefinition.ReadModule(stream);
        }
        catch (BadImageFormatException)
        {
            MessageBox.Show($"Cecil could not parse {stream.Name}. CLR imports will be unavailable.",
                "CLR parsing failed");
            return null;
        }
    }

    private void ProcessClrImports(Dictionary<string, ImportContext> NewTreeContexts, PE AnalyzedPe)
    {
        using var stream = NativeFile.OpenRead(AnalyzedPe.Filepath);
        var mainModule = ReadManagedModule(stream);
        if (mainModule == null)
            return;
        using var owner = (IDisposable)mainModule.Assembly ?? mainModule;

        List<PeImportDll> PeImports = AnalyzedPe.GetImports();
        using var resolver = managedAssemblySearch.CreateResolver();

        foreach (var module in mainModule.Assembly?.Modules ?? [mainModule])
        {
            // Process CLR referenced assemblies
            foreach (var assembly in module.AssemblyReferences)
            {
                AssemblyDefinition definition;
                try
                {
                    definition = resolver.Resolve(assembly);
                }
                catch (AssemblyResolutionException)
                {
                    string name = Path.GetFileName(assembly.Name);
                    if (!NewTreeContexts.ContainsKey(name))
                        NewTreeContexts.Add(name, new ImportContext(name, ModuleSearchStrategy.ClrAssembly, null, ModuleFlag.ClrReference));

                    continue;
                }

                foreach (var AssemblyModule in definition.Modules)
                {
                    string path = FindPe.GetClrAssemblyPath(Pe, AssemblyModule.FileName);
                    string name = Path.GetFileName(path);
                    Debug.WriteLine("Referenced assembly loading " + AssemblyModule.Name + " : " + path);

                    // Do not process twice the same imported module
                    if (NewTreeContexts.ContainsKey(name) ||
                        PeImports.Exists(mod => string.Equals(mod.Name, name, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    var (_, resolved) = BinaryCache.ResolveModule(Pe, path, WorkingDirectory);
                    NewTreeContexts.Add(name, new ImportContext(name, ModuleSearchStrategy.ClrAssembly, resolved, ModuleFlag.ClrReference));
                }

            }

            // Process unmanaged dlls for native calls
            foreach (var UnmanagedModule in module.ModuleReferences)
            {
                if (!FindPe.IsExternalModuleReference(mainModule.Assembly?.Name.Name, UnmanagedModule.Name))
                {
                    continue;
                }

                Debug.WriteLine("Referenced module loading " + UnmanagedModule.Name);

                // Do not process twice the same imported module
                if (NewTreeContexts.ContainsKey(UnmanagedModule.Name) ||
                    PeImports.Exists(m => string.Equals(m.Name, UnmanagedModule.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var (strategy, resolved) = BinaryCache.ResolveImport(
                    this.Pe,
                    UnmanagedModule.Name,
                    this.SxsEntriesCache,
                    this.CustomSearchFolders,
                    this.WorkingDirectory,
                    isRequired: false,
                    declaringAssembly: AnalyzedPe
                );
                if (strategy == ModuleSearchStrategy.ApiSetWithoutHost)
                    continue;

                NewTreeContexts.Add(UnmanagedModule.Name, new ImportContext(UnmanagedModule.Name,
                    strategy == ModuleSearchStrategy.ApiSetSchema ? strategy : ModuleSearchStrategy.ClrAssembly,
                    resolved, ModuleFlag.ClrReference, AnalyzedPe.Filepath));
            }
        }
    }

    /// <summary>
    /// Background processing of a single PE file.
    /// It can be lengthy since there are disk access (and misses).
    /// </summary>
    /// <param name="NewTreeContexts"> This variable is passed as reference to be updated since this function is run in a separate thread. </param>
    /// <param name="newPe"> Current PE file analyzed </param>
    private void ProcessPe(Dictionary<string, ImportContext> NewTreeContexts, PE newPe)
    {
        List<PeImportDll> PeImports = newPe.GetImports();

        // A DLL can have multiple descriptors with different casing and distinct symbols.
        foreach (var imports in PeImports.GroupBy(import => import.Name, StringComparer.OrdinalIgnoreCase))
        {
            ImportContext ImportModule = ResolveImport(imports, newPe.Filepath);
            if (ImportModule.ModuleLocation == ModuleSearchStrategy.ApiSetWithoutHost)
                continue;

            // add warning for appv isv applications
            TriggerWarningOnAppvIsvImports(imports.Key);

            NewTreeContexts.Add(imports.Key, ImportModule);

            // AppInitDlls are triggered by user32.dll, so if the binary does not import user32.dll they are not loaded.
            ProcessAppInitDlls(NewTreeContexts, newPe, ImportModule);

        }

        // This should happen only if this is validated to be a C# assembly
        if (newPe.IsClrDll())
        {
            // We use Mono.Cecil to enumerate its references
            ProcessClrImports(NewTreeContexts, newPe);
        }
    }

    private void ConstructDependencyTree(ModuleTreeViewItem RootNode, int RecursionLevel = 0)
    {
        if (RootNode.IsRecursive())
        {
            return;
        }

        PE CurrentPE = (Application.Current as App).LoadBinary(RootNode.ModuleFilePath);

        if (null == CurrentPE)
        {
            return;
        }

        ConstructDependencyTree(RootNode, CurrentPE, RecursionLevel);
    }

    private void ConstructDependencyTree(ModuleTreeViewItem RootNode, PE CurrentPE, int RecursionLevel = 0)
    {
        // "Closured" variables (it 's a scope hack really).
        Dictionary<string, ImportContext> NewTreeContexts = new(StringComparer.OrdinalIgnoreCase);

        BackgroundWorker bw = new BackgroundWorker();
        bw.WorkerReportsProgress = true; // useless here for now

        (Application.Current as App).StatusBarMessage = "Analyzing PE File " + CurrentPE.Filepath;

        bw.DoWork += (sender, e) =>
        {

            ProcessPe(NewTreeContexts, CurrentPE);
        };


        bw.RunWorkerCompleted += (sender, e) =>
        {
            TreeBuildingBehaviour.DependencyTreeBehaviour SettingTreeBehaviour = Dependencies.TreeBuildingBehaviour.GetGlobalBehaviour();
            List<ModuleTreeViewItem> PEProcessingBacklog = [];

            // Important !
            //
            // This handler is executed in the STA (Single Thread Application)
            // which is authorized to manipulate UI elements. The BackgroundWorker is not.
            //

            foreach (ImportContext NewTreeContext in NewTreeContexts.Values)
            {
                ModuleTreeViewItem childTreeNode = new ModuleTreeViewItem(RootNode);
                DependencyNodeContext childTreeNodeContext = new DependencyNodeContext();
                childTreeNodeContext.IsDummy = false;

                string ModuleName = NewTreeContext.ModuleName;
                ModuleCacheKey ModuleKey = new ModuleCacheKey(NewTreeContext);

                // Newly seen modules
                if (!this.ProcessedModulesCache.TryGetValue(ModuleKey, out var module))
                {
                    // Missing module "found"
                    if ((NewTreeContext.PeFilePath == null) || !NativeFile.Exists(NewTreeContext.PeFilePath))
                    {
                        if (NewTreeContext.IsApiSet)
                        {
                            module = new ApiSetNotFoundModuleInfo(ModuleName, NewTreeContext.ApiSetModuleName);
                        }
                        else
                        {
                            module = new NotFoundModuleInfo(ModuleName);
                        }
                    }
                    else
                    {
                        if (NewTreeContext.IsApiSet)
                        {
                            var ApiSetContractModule = new DisplayModuleInfo(NewTreeContext.ApiSetModuleName, NewTreeContext.PeProperties, NewTreeContext.ModuleLocation, NewTreeContext.Flags);
                            module = new ApiSetModuleInfo(NewTreeContext.ModuleName, ref ApiSetContractModule);

                        }
                        else
                        {
                            module = new DisplayModuleInfo(NewTreeContext.ModuleName, NewTreeContext.PeProperties, NewTreeContext.ModuleLocation, NewTreeContext.Flags);
                        }

                        if (SettingTreeBehaviour == TreeBuildingBehaviour.DependencyTreeBehaviour.Recursive ||
                            (SettingTreeBehaviour == TreeBuildingBehaviour.DependencyTreeBehaviour.RecursiveOnlyOnDirectImports &&
                             !NewTreeContext.IsApiSet && (NewTreeContext.Flags & ModuleFlag.DelayLoad) == 0))
                        {
                            PEProcessingBacklog.Add(childTreeNode);
                        }
                    }

                    // add it to the module list
                    this.ProcessedModulesCache[ModuleKey] = module;
                    this.ModulesList.AddModule(module);
                }

                childTreeNodeContext.ModuleInfo = new WeakReference(module);
                childTreeNode.DataContext = childTreeNodeContext;
                childTreeNode.Header = childTreeNode.GetTreeNodeHeaderName(Dependencies.Properties.Settings.Default.FullPath);

                // Since we uniquely process PE, for thoses who have already been "seen",
                // we set a dummy entry in order to set the "[+]" icon next to the node.
                // The dll dependencies are actually resolved on user double-click action
                // We can't do the resolution in the same time as the tree construction since
                // it's asynchronous (we would have to wait for all the background to finish and
                // use another Async worker to resolve).

                // Some dot net dlls give 0 for GetImports() but they will always have imports
                // that can be detected using the special CLR dll processing we do.
                if (!childTreeNode.IsRecursive() && (NewTreeContext.PeProperties != null) &&
                (NewTreeContext.PeProperties.GetImports().Count > 0 || NewTreeContext.PeProperties.IsClrDll()))
                {
                    ModuleTreeViewItem DummyEntry = new ModuleTreeViewItem();
                    DependencyNodeContext DummyContext = new DependencyNodeContext()
                    {
                        ModuleInfo = new WeakReference(new NotFoundModuleInfo("Dummy")),
                        IsDummy = true
                    };

                    DummyEntry.DataContext = DummyContext;
                    DummyEntry.Header = "@Dummy : if you see this header, it's a bug.";
                    DummyEntry.IsExpanded = false;

                    childTreeNode.Items.Add(DummyEntry);
                    childTreeNode.Expanded += ResolveDummyEntries;
                }

                // Add to tree view
                RootNode.Items.Add(childTreeNode);
            }


            // Process next batch of dll imports only if :
            //  1. Recursive tree building has been activated
            //  2. Recursion is not hitting the max depth level
            bool doProcessNextLevel = (SettingTreeBehaviour != TreeBuildingBehaviour.DependencyTreeBehaviour.ChildOnly) &&
                                      (RecursionLevel < Dependencies.Properties.Settings.Default.TreeDepth);

            if (doProcessNextLevel)
            {
                foreach (var ImportNode in PEProcessingBacklog)
                {
                    ConstructDependencyTree(ImportNode, RecursionLevel + 1);
                }
            }


            (Application.Current as App).StatusBarMessage = e.Error == null
                ? CurrentPE.Filepath + " Loaded successfully."
                : $"Failed to analyze {CurrentPE.Filepath}. {e.Error.Message}";
        };

        bw.RunWorkerAsync();
    }

    /// <summary>
    /// Resolve imports when the user expand the node.
    /// </summary>
    private void ResolveDummyEntries(object sender, RoutedEventArgs e)
    {
        ModuleTreeViewItem NeedDummyPeNode = e.OriginalSource as ModuleTreeViewItem;

        if (NeedDummyPeNode.Items.Count == 0)
        {
            return;
        }
        ModuleTreeViewItem MaybeDummyNode = (ModuleTreeViewItem)NeedDummyPeNode.Items[0];
        DependencyNodeContext Context = (DependencyNodeContext)MaybeDummyNode.DataContext;

        //TODO: Improve resolution predicate
        if (!Context.IsDummy)
        {
            return;
        }

        NeedDummyPeNode.Items.Clear();
        ConstructDependencyTree(NeedDummyPeNode);
    }

    #endregion TreeConstruction

    #region Commands

    private void OnModuleViewSelectedItemChanged(object sender, RoutedEventArgs e)
    {
        DisplayModuleInfo SelectedModule = (sender as DependencyModuleList).SelectedItem as DisplayModuleInfo;

        // Selected Pe has not been found on disk
        if (SelectedModule == null)
            return;

        // Display module as root (since we can't know which parent it's attached to)
        UpdateImportExportLists(SelectedModule, null);
    }

    private void OnTreeViewSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (this.DllTreeView.SelectedItem == null)
        {
            UpdateImportExportLists(null, null);
            return;
        }

        DependencyNodeContext childTreeContext = ((DependencyNodeContext)(this.DllTreeView.SelectedItem as ModuleTreeViewItem).DataContext);
        DisplayModuleInfo SelectedModule = childTreeContext.ModuleInfo.Target as DisplayModuleInfo;
        if (SelectedModule == null)
        {
            return;
        }

        // Selected Pe has not been found on disk : unvalidate current module
        SelectedModule.HasErrors = !NativeFile.Exists(SelectedModule.Filepath);
        if (SelectedModule.HasErrors)
        {
            // TODO : do a proper refresh instead of asking the user to do it
            System.Windows.MessageBox.Show(string.Format("We could not find {0:s} file on the disk anymore, please fix this problem and refresh the window via F5", SelectedModule.Filepath));
        }

        // Root Item : no parent
        ModuleTreeViewItem TreeRootItem = this.DllTreeView.Items[0] as ModuleTreeViewItem;
        ModuleTreeViewItem SelectedItem = this.DllTreeView.SelectedItem as ModuleTreeViewItem;
        if (SelectedItem == TreeRootItem)
        {
            // Selected Pe has not been found on disk : unvalidate current module
            if (SelectedModule.HasErrors)
            {
                UpdateImportExportLists(null, null);
            }
            else
            {
                SelectedModule.HasErrors = false;
                UpdateImportExportLists(SelectedModule, null);
            }

            return;
        }

        // Tree Item
        DisplayModuleInfo parentModule = SelectedItem.ParentModule.ModuleInfo;
        UpdateImportExportLists(SelectedModule, parentModule);

    }

    private void UpdateImportExportLists(DisplayModuleInfo SelectedModule, DisplayModuleInfo Parent)
    {
        if (SelectedModule == null)
        {
            this.ImportList.Items.Clear();
            this.ExportList.Items.Clear();
        }
        else
        {
            if (Parent == null) // root module
            {
                this.ImportList.SetRootImports(SelectedModule, SymPrv, this);
            }
            else
            {
                // Imports from the same dll are not necessarly sequential (see: HDDGuru\RawCopy.exe)
                var matchingImports = Parent.Imports.FindAll(imp =>
                    string.Equals(imp.Name, SelectedModule._Name, StringComparison.OrdinalIgnoreCase));
                this.ImportList.SetImports(SelectedModule.Filepath, SelectedModule.Exports, matchingImports, SymPrv, this);
            }
            this.ImportList.ResetAutoSortProperty();

            this.ExportList.SetExports(SelectedModule.Exports, SymPrv);
            this.ExportList.ResetAutoSortProperty();
        }
    }

    public (ModuleSearchStrategy, PE) LoadImport(string ModuleName, DisplayModuleInfo CurrentModule = null, bool DelayLoad = false)
    {
        string importerPath = CurrentModule?.Filepath ?? Pe.Filepath;
        var ResolvedModule = BinaryCache.ResolveImport(
            this.Pe,
            ModuleName,
            this.SxsEntriesCache,
            this.CustomSearchFolders,
            this.WorkingDirectory,
            isRequired: !DelayLoad,
            importerPath: importerPath
        );

        string ModuleFilepath = ResolvedModule.Item2?.Filepath;

        // Let the import list distinguish a missing DLL from a contract with no host.
        if (ModuleFilepath == null)
        {
            return ResolvedModule;
        }

        ModuleFlag ModuleFlags = ModuleFlag.NoFlag;
        if (DelayLoad)
            ModuleFlags |= ModuleFlag.DelayLoad;
        if (ResolvedModule.Item1 == ModuleSearchStrategy.ApiSetSchema)
            ModuleFlags |= ModuleFlag.ApiSet;

        ModuleCacheKey ModuleKey = new ModuleCacheKey(ModuleName, ModuleFilepath);
        if (!this.ProcessedModulesCache.TryGetValue(ModuleKey, out var module))
        {
            // apiset resolution are a bit trickier
            if (ResolvedModule.Item1 == ModuleSearchStrategy.ApiSetSchema)
            {
                var ApiSetContractModule = new DisplayModuleInfo(
                    BinaryCache.LookupApiSetLibrary(ModuleName, importerPath),
                    ResolvedModule.Item2,
                    ResolvedModule.Item1,
                    ModuleFlags
                );
                module = new ApiSetModuleInfo(ModuleName, ref ApiSetContractModule);
            }
            else
            {
                module = new DisplayModuleInfo(
                    ModuleName,
                    ResolvedModule.Item2,
                    ResolvedModule.Item1,
                    ModuleFlags
                );

            }

            // add it to the module list
            this.ProcessedModulesCache[ModuleKey] = module;
            this.ModulesList.AddModule(module);
        }

        return ResolvedModule;
    }


    /// <summary>
    /// Reentrant version of Collapse/Expand Node
    /// </summary>
    /// <param name="Item"></param>
    /// <param name="ExpandNode"></param>
    private void CollapseOrExpandAllNodes(ModuleTreeViewItem Item, bool ExpandNode)
    {
        Item.IsExpanded = ExpandNode;
        foreach (ModuleTreeViewItem ChildItem in Item.Items)
        {
            CollapseOrExpandAllNodes(ChildItem, ExpandNode);
        }
    }

    private void ExpandAllNodes_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        // Expanding all nodes tends to slow down the application (massive allocations for node DataContext)
        // TODO : Reduce memory pressure by storing tree nodes data context in a HashSet and find an async trick
        // to improve the command responsiveness.
        System.Windows.Controls.TreeView TreeNode = sender as System.Windows.Controls.TreeView;
        CollapseOrExpandAllNodes((TreeNode.Items[0] as ModuleTreeViewItem), true);
    }

    private void CollapseAllNodes_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        System.Windows.Controls.TreeView TreeNode = sender as System.Windows.Controls.TreeView;
        CollapseOrExpandAllNodes((TreeNode.Items[0] as ModuleTreeViewItem), false);
    }

    private void DoFindModuleInList_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        ModuleTreeViewItem Source = e.Source as ModuleTreeViewItem;
        var SelectedModuleName = Source.GetTreeNodeHeaderName(Dependencies.Properties.Settings.Default.FullPath);

        foreach (DisplayModuleInfo item in this.ModulesList.Items)
        {
            if (item.ModuleName == SelectedModuleName)
            {

                this.ModulesList.SelectedItem = item;
                this.ModulesList.ScrollIntoView(item);
                return;
            }
        }
    }

    private string CheckModuleFilePath(ExecutedRoutedEventArgs e)
    {
        ModuleTreeViewItem source = e.Source as ModuleTreeViewItem;
        if (source == null)
        {
            return null;
        }
        return source.ModuleFilePath;
    }

    private void CopyFilePath_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        string selectedModuleFilePath = CheckModuleFilePath(e);
        if (string.IsNullOrEmpty(selectedModuleFilePath))
        {
            MessageBox.Show("No item is selected. Please select a valid item to copy.");
            return;
        }

        Clipboard.SetText(selectedModuleFilePath);
    }

    private void CopyFile_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        string selectedModuleFilePath = CheckModuleFilePath(e);
        if (string.IsNullOrEmpty(selectedModuleFilePath))
        {
            MessageBox.Show("No item is selected. Please select a valid item to copy.");
            return;
        }

        System.Collections.Specialized.StringCollection paths = new System.Collections.Specialized.StringCollection();
        paths.Add(selectedModuleFilePath);
        Clipboard.SetFileDropList(paths);
    }

    private void OpenInExplorer_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        string selectedModuleFilePath = CheckModuleFilePath(e);
        if (string.IsNullOrEmpty(selectedModuleFilePath))
        {
            MessageBox.Show("No item is selected. Please select a valid item to open in explorer.");
            return;
        }

        string commandParameter = "/select,\"" + selectedModuleFilePath + "\"";
        Process.Start("explorer.exe", commandParameter);
    }

    private void OpenPeviewer_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        string selectedModuleFilePath = CheckModuleFilePath(e);
        if (string.IsNullOrEmpty(selectedModuleFilePath))
        {
            MessageBox.Show("No item is selected. Please select a valid item to view in Peviewer.");
            return;
        }

        string programPath = Dependencies.Properties.Settings.Default.PeViewerPath;
        if (!string.IsNullOrEmpty(programPath) && !Path.IsPathRooted(programPath))
        {
            programPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, programPath);
        }

        if (!File.Exists(programPath))
        {
            MessageBox.Show($"{programPath} file could not be found !");
            return;
        }

        Process PeviewerProcess = new Process();
        PeviewerProcess.StartInfo.FileName = programPath;
        PeviewerProcess.StartInfo.Arguments = $"\"{selectedModuleFilePath}\"";
        PeviewerProcess.Start();
    }

    private void OpenNewApp_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        string selectedModuleFilePath = CheckModuleFilePath(e);
        if (string.IsNullOrEmpty(selectedModuleFilePath))
        {
            MessageBox.Show("No item is selected. Please select a valid item to view in separate application.");
            return;
        }

        Process OtherDependenciesProcess = new Process();
        OtherDependenciesProcess.StartInfo.FileName = System.Windows.Forms.Application.ExecutablePath;
        OtherDependenciesProcess.StartInfo.Arguments = string.Format("\"{0:s}\"", selectedModuleFilePath);
        OtherDependenciesProcess.Start();
    }

    private void ExpandAllParentNode(ModuleTreeViewItem Item)
    {
        if (Item != null)
        {
            ExpandAllParentNode(Item.Parent as ModuleTreeViewItem);
            Item.IsExpanded = true;
        }
    }

    /// <summary>
    /// Reentrant version of Collapse/Expand Node
    /// </summary>
    /// <param name="Item"></param>
    /// <param name="ExpandNode"></param>
    private ModuleTreeViewItem FindModuleInTree(ModuleTreeViewItem Item, DisplayModuleInfo Module, bool Highlight = false)
    {

        if (Item.GetTreeNodeHeaderName(Dependencies.Properties.Settings.Default.FullPath) == Module.ModuleName)
        {
            if (Highlight)
            {
                ExpandAllParentNode(Item.Parent as ModuleTreeViewItem);
                Item.IsSelected = true;
                Item.BringIntoView();
                Item.Focus();
            }

            return Item;
        }

        // BFS style search -> return the first matching node with the lowest "depth"
        foreach (ModuleTreeViewItem ChildItem in Item.Items)
        {
            if (ChildItem.GetTreeNodeHeaderName(Dependencies.Properties.Settings.Default.FullPath) == Module.ModuleName)
            {
                if (Highlight)
                {
                    ExpandAllParentNode(Item);
                    ChildItem.IsSelected = true;
                    ChildItem.BringIntoView();
                    ChildItem.Focus();
                }

                return Item;
            }
        }

        foreach (ModuleTreeViewItem ChildItem in Item.Items)
        {
            ModuleTreeViewItem matchingItem = FindModuleInTree(ChildItem, Module, Highlight);

            // early exit as soon as we find a matching node
            if (matchingItem != null)
                return matchingItem;
        }

        return null;
    }


    public RelayCommand DoFindModuleInTree
    {
        get
        {
            return new RelayCommand((param) =>
            {
                DisplayModuleInfo SelectedModule = (param as DisplayModuleInfo);
                ModuleTreeViewItem TreeRootItem = this.DllTreeView.Items[0] as ModuleTreeViewItem;

                FindModuleInTree(TreeRootItem, SelectedModule, true);
            });
        }
    }

    public RelayCommand ConfigureSearchOrderCommand
    {
        get
        {
            return new RelayCommand((param) =>
            {
                ModuleSearchOrder modalWindow = new ModuleSearchOrder(ProcessedModulesCache);
                modalWindow.ShowDialog();
            });
        }
    }
    #endregion // Commands

}
