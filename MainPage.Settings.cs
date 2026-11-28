using IptvPlayer.Services;
using IptvPlayer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace IptvPlayer;


public sealed partial class MainPage : Page
{
    private async void PlaybackSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Dialogs.PlaybackSettingsDialog(
            ViewModel,
            _settingsService,
            _streamService);
        await dialog.ShowAsync(((MenuFlyoutItem)sender).XamlRoot);
        // Dialog may have flipped Frame Server — sync panel visibility, otherwise
        // the collapsed panel gets a 1x1 swapchain (black screen with sound)
        var frameServerOn = ViewModel.AppSettings.FrameServerRender;
        FrameServerPanel.Visibility = frameServerOn ? Visibility.Visible : Visibility.Collapsed;
        VideoOverlayFrameServerItem.IsChecked = frameServerOn;
        OverlayFrameServerItem.IsChecked = frameServerOn;
    }

    // Open diagnostics dialog
    private async void DiagnosticsMenu_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Dialogs.DiagnosticsDialog(
            show => SetStatsOverlayVisible(show),
            () =>
            {
                _settingsSaveDebounceTimer.Stop();
                _settingsSaveDebounceTimer.Start();
            });
        var settings = ViewModel.AppSettings;
        await dialog.ShowAsync(
            ((MenuFlyoutItem)sender).XamlRoot,
            statsVisible: StatsOverlay.Visibility == Visibility.Visible,
            new Dialogs.DiagnosticsDialog.AppSettingsSnapshot(
                settings.DiagnosticStreamProxy,
                settings.FileLoggingEnabled,
                settings.TempDiagnosticsEnabled));
    }

    // Open interface settings dialog
    private async void InterfaceSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Dialogs.InterfaceSettingsDialog(
            ViewModel,
            _settingsService,
            ApplyTheme);
        await dialog.ShowAsync(((MenuFlyoutItem)sender).XamlRoot);
    }

    // Open online cinema settings dialog
    private async void OnlineCinemaSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Dialogs.OnlineCinemaSettingsDialog(ViewModel, _settingsService);
        await dialog.ShowAsync(((MenuFlyoutItem)sender).XamlRoot);
        // The master toggle may have added/removed the cinema source
        UpdatePlaylistMenu();
    }

    // Open the downloads menu (progress, pause/stop, play file/show in folder)
    private async void DownloadsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Dialogs.DownloadsDialog(ViewModel.DownloadManager, ViewModel);
        await dialog.ShowAsync(((MenuFlyoutItem)sender).XamlRoot);
    }

    // Open EPG settings dialog
    private async void EpgSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Dialogs.EpgSettingsDialog(
            ViewModel,
            _settingsService);
        await dialog.ShowAsync(((MenuFlyoutItem)sender).XamlRoot);
    }

    // Open playlist settings dialog
    private async void PlaylistSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Dialogs.PlaylistSettingsDialog(
            ViewModel,
            _settingsService,
            _m3uParserService,
            _channelRepository,
            _playlistCacheService,
            App.Services.GetRequiredService<ILogger<Dialogs.PlaylistSettingsDialog>>(),
            SwitchPlaylistAsync,
            App.Services.GetRequiredService<Services.IXmlTvService>(),
            ReloadActivePlaylistAsync);
        await dialog.ShowAsync(((MenuFlyoutItem)sender).XamlRoot);


        UpdatePlaylistMenu();
    }

    // Open recording settings dialog
    private async void RecordingSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Dialogs.RecordingSettingsDialog(ViewModel, _settingsService);
        await dialog.ShowAsync(((MenuFlyoutItem)sender).XamlRoot);
    }

    // Open parental control dialog
    private async void ParentalSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Dialogs.ParentalControlDialog(
            ViewModel,
            _settingsService,
            App.Services.GetRequiredService<ILogger<Dialogs.ParentalControlDialog>>());
        await dialog.ShowAsync(((MenuFlyoutItem)sender).XamlRoot);
    }

    // Open license status dialog
    private async void LicenseMenu_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Dialogs.LicenseStatusDialog();
        await dialog.ShowAsync(((FrameworkElement)sender).XamlRoot);
    }

    // Open about dialog
    private async void AboutButton_Click(object sender, RoutedEventArgs e)
    {


        var dialog = new Dialogs.AboutDialog(_updateService, OfferUpdateInstallAsync);
        await dialog.ShowAsync(((FrameworkElement)sender).XamlRoot);
    }
}
