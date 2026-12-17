using System.Windows;
using CommunityToolkit.Mvvm.Input;

namespace Dependencies;

public partial class About : Window
{
    public About()
    {
        InitializeComponent();
        DataContext = this;
    }

    public string Version => typeof(App).Assembly.GetName().Version.ToString();
    public string RepositoryUrl => "https://github.com/himeshsameera/Dependencies";

    [RelayCommand]
    private void OpenRepository() => App.OpenUrl(RepositoryUrl);
}
