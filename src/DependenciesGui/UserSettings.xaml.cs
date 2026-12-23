using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dependencies.Properties;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Dependencies;

public sealed partial class UserSettingsViewModel : ObservableObject
{
    [ObservableProperty]
    private bool recursiveAnalysisByDefault = Settings.Default.RecursiveAnalysisByDefault;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditDepth))]
    private bool infiniteDepth = Settings.Default.InfiniteDepth;

    [ObservableProperty]
    private int treeDepth = Math.Max(1, Settings.Default.TreeDepth);

    public bool CanEditDepth => !InfiniteDepth;

    public void Save()
    {
        var settings = Settings.Default;
        settings.RecursiveAnalysisByDefault = RecursiveAnalysisByDefault;
        settings.InfiniteDepth = InfiniteDepth;
        if (TreeDepth > 0)
            settings.TreeDepth = TreeDepth;
    }
}

public sealed partial class UserSettings : Window
{
    public UserSettingsViewModel Preferences { get; } = new();

    public UserSettings()
    {
        InitializeComponent();
        DataContext = this;
    }

    [RelayCommand]
    private void Cancel() => Close();

    [RelayCommand]
    private void Save()
    {
        if (Preferences.CanEditDepth && (Validation.GetHasError(TreeDepthValue) || Preferences.TreeDepth < 1))
        {
            MessageBox.Show(this, "Enter a whole number of at least 1 for the recursive analysis depth.", Title);
            TreeDepthValue.Focus();
            return;
        }

        Preferences.Save();
        Close();
    }

    private void NumericOnly(object sender, TextCompositionEventArgs e) =>
        e.Handled = e.Text.Any(c => c is < '0' or > '9');
}
