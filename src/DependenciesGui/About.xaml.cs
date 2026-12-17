using System;
using System.Diagnostics;
using System.Net;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Dependencies;

[INotifyPropertyChanged]
public partial class About : Window
{
    private const string Repository = "https://github.com/himeshsameera/Dependencies";

    public About()
    {
        InitializeComponent();
        DataContext = this;
    }

    public string Version => typeof(App).Assembly.GetName().Version.ToString();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateText))]
    private Uri latestRelease;

    public string UpdateText => LatestRelease == null ? "Check for updates" : $"Latest release at {LatestRelease}";

    [RelayCommand]
    private static void ReportIssue() => Process.Start(Repository + "/issues");

    [RelayCommand]
    private async Task CheckUpdatesAsync()
    {
        if (LatestRelease != null)
        {
            Process.Start(LatestRelease.AbsoluteUri);
            return;
        }

        var releases = new Uri(Repository + "/releases/latest");
        var request = WebRequest.CreateHttp(releases);
        request.Method = "HEAD";
        request.AllowAutoRedirect = false;
        try
        {
            using var response = (HttpWebResponse)await request.GetResponseAsync();
            LatestRelease = Uri.TryCreate(releases, response.Headers[HttpResponseHeader.Location], out var link)
                && link.Scheme == releases.Scheme && link.Host == releases.Host ? link : releases;
        }
        catch (WebException)
        {
            // Keep the releases page available even when the version lookup fails.
            LatestRelease = releases;
        }
    }
}
