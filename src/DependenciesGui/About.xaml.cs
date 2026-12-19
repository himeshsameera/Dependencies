using CommunityToolkit.Mvvm.Input;
using System.Reflection;
using System.Windows;

namespace Dependencies;

public sealed partial class About : Window
{
    public About()
    {
        InitializeComponent();
        DataContext = this;
    }

    public string Version => typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>().InformationalVersion;
    public string RepositoryUrl => "https://github.com/himeshsameera/Dependencies";

    [RelayCommand]
    private void OpenRepository() => App.OpenUrl(RepositoryUrl);
}
