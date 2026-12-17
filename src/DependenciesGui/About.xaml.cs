using System;
using System.Net.Http;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Dependencies;

[INotifyPropertyChanged]
public partial class About : Window
{
    private const string Repository = "https://github.com/himeshsameera/Dependencies";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false });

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
    private static void ReportIssue() => App.OpenUrl(Repository + "/issues");

    [RelayCommand]
    private async Task CheckUpdatesAsync()
    {
        if (LatestRelease != null)
        {
            App.OpenUrl(LatestRelease.AbsoluteUri);
            return;
        }

        var releases = new Uri(Repository + "/releases/latest");
        using var request = new HttpRequestMessage(HttpMethod.Head, releases);
        try
        {
            using var response = await Client.SendAsync(request);
            LatestRelease = Uri.TryCreate(releases, response.Headers.Location, out var link)
                && link.Scheme == releases.Scheme && link.Host == releases.Host ? link : releases;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Keep the releases page available even when the version lookup fails.
            LatestRelease = releases;
        }
    }
}
