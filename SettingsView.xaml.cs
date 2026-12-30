using System;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace FederalTV;

public partial class SettingsView : UserControl
{
    public event Action<int>? OnSettingsSaved;
    public event Action? OnCloseRequested;

    public SettingsView()
    {
        InitializeComponent();
        RegionComboBox.ItemsSource = RegionsData.All;
    }

    public void LoadFrom(AppSettings settings)
    {
        RegionComboBox.SelectedValue = settings.SelectedRegionId;
        ProxyEnabledCheck.IsChecked = settings.ProxyEnabled;
        ProxyHostBox.Text = settings.ProxyHost;
        ProxyPortBox.Text = settings.ProxyPort.ToString();
        ProxyUserBox.Text = settings.ProxyUser;
        ProxyPassBox.Password = settings.ProxyPassword;
        M3uUrlBox.Text = settings.CustomM3uUrl;
        EpgUrlBox.Text = settings.CustomEpgUrl;
    }

    public void SaveTo(AppSettings settings)
    {
        settings.SelectedRegionId = RegionComboBox.SelectedValue?.ToString() ?? "tat";
        settings.ProxyEnabled = ProxyEnabledCheck.IsChecked == true;
        settings.ProxyHost = ProxyHostBox.Text.Trim();
        settings.ProxyPort = int.TryParse(ProxyPortBox.Text.Trim(), out var p) && p > 0 ? p : 8080;
        settings.ProxyUser = ProxyUserBox.Text.Trim();
        settings.ProxyPassword = ProxyPassBox.Password;
        settings.CustomM3uUrl = M3uUrlBox.Text.Trim();
        settings.CustomEpgUrl = EpgUrlBox.Text.Trim();
        settings.Save();
    }

    private void BrowseM3uBtn_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите файл плейлиста M3U",
            Filter = "Плейлисты M3U (*.m3u;*.m3u8)|*.m3u;*.m3u8|Все файлы (*.*)|*.*"
        };
        if (dialog.ShowDialog() == true)
        {
            M3uUrlBox.Text = dialog.FileName;
        }
    }

    private void SaveBtn_Click(object sender, RoutedEventArgs e) =>
        OnSettingsSaved?.Invoke(AspectComboBox.SelectedIndex);

    private void CloseBtn_Click(object sender, RoutedEventArgs e) =>
        OnCloseRequested?.Invoke();
}
