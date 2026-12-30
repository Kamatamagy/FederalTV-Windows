using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace FederalTV;

public partial class MainWindow : Window
{
    private void FillSettingsUi()
    {
        RegionComboBox.SelectedValue = _settings.SelectedRegionId;
        ProxyEnabledCheck.IsChecked = _settings.ProxyEnabled;
        ProxyHostBox.Text = _settings.ProxyHost;
        ProxyPortBox.Text = _settings.ProxyPort.ToString();
        ProxyUserBox.Text = _settings.ProxyUser;
        ProxyPassBox.Password = _settings.ProxyPassword;
        M3uUrlBox.Text = _settings.CustomM3uUrl;
        EpgUrlBox.Text = _settings.CustomEpgUrl;
    }

    private async void SaveSettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.SelectedRegionId = RegionComboBox.SelectedValue?.ToString() ?? "tat";
        _settings.ProxyEnabled = ProxyEnabledCheck.IsChecked == true;
        _settings.ProxyHost = ProxyHostBox.Text.Trim();
        _settings.ProxyPort = int.TryParse(ProxyPortBox.Text.Trim(), out var p) && p > 0 ? p : 8080;
        _settings.ProxyUser = ProxyUserBox.Text.Trim();
        _settings.ProxyPassword = ProxyPassBox.Password;
        _settings.CustomM3uUrl = M3uUrlBox.Text.Trim();
        _settings.CustomEpgUrl = EpgUrlBox.Text.Trim();
        _settings.Save();

        ApplyAspectRatio();
        CloseAllPanels();
        InitVlcPlayer();
        await LoadPlaylistAsync();
    }

    private void ApplyAspectRatio()
    {
        if (_mediaPlayer == null) return;
        _mediaPlayer.AspectRatio = AspectComboBox.SelectedIndex switch
        {
            1 => "16:9",
            2 => "16:10",
            _ => null
        };
    }

    private void SourceBtn_Click(object sender, RoutedEventArgs e) => SwitchChannelSource();

    private void SwitchChannelSource()
    {
        if (_channels.Count == 0) return;
        var channel = _channels[_currentIndex];
        var urls = channel.AllStreamUrls();
        if (urls.Count <= 1)
        {
            ShowBanner($"У канала «{channel.Title}» только один источник в плейлисте");
            return;
        }

        _currentBackupAttempt = (_currentBackupAttempt + 1) % urls.Count;
        SourceBtn.Content = $"Источник {_currentBackupAttempt + 1}/{urls.Count}";
        ShowBanner($"«{channel.Title}»: источник {_currentBackupAttempt + 1} из {urls.Count}");
        StartStreamUrl(urls[_currentBackupAttempt]);
    }

    private void ProxyBadge_Click(object sender, MouseButtonEventArgs e) => SettingsBtn_Click(sender, e);

    private void ChannelsBtn_Click(object sender, RoutedEventArgs e)
    {
        EpgPanel.Visibility = Visibility.Collapsed;
        SettingsPanel.Visibility = Visibility.Collapsed;
        ChannelsPanel.Visibility = ChannelsPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private void EpgBtn_Click(object sender, RoutedEventArgs e)
    {
        ChannelsPanel.Visibility = Visibility.Collapsed;
        SettingsPanel.Visibility = Visibility.Collapsed;
        EpgPanel.Visibility = EpgPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        ChannelsPanel.Visibility = Visibility.Collapsed;
        EpgPanel.Visibility = Visibility.Collapsed;
        SettingsPanel.Visibility = SettingsPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ClosePanels_Click(object sender, RoutedEventArgs e) => CloseAllPanels();

    private void CloseAllPanels()
    {
        ChannelsPanel.Visibility = Visibility.Collapsed;
        EpgPanel.Visibility = Visibility.Collapsed;
        SettingsPanel.Visibility = Visibility.Collapsed;
    }

    private void TopmostBtn_Click(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        TopmostBtn.Content = Topmost ? "✓ Поверх окон" : "Поверх окон";
    }

    private async void RetryBtn_Click(object sender, RoutedEventArgs e) => await LoadPlaylistAsync();

    private void ChannelsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInternalSelection || ChannelsListBox.SelectedIndex < 0) return;
        _consecutiveFailures = 0;
        PlayChannel(ChannelsListBox.SelectedIndex);
        ChannelsPanel.Visibility = Visibility.Collapsed;
    }

    private void VideoPlayerView_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) ToggleFullScreen();
        else ShowBottomBar();
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_channels.Count == 0 || ChannelsPanel.IsMouseOver || EpgPanel.IsMouseOver || SettingsPanel.IsMouseOver) return;
        _consecutiveFailures = 0;
        if (e.Delta > 0)
        {
            _lastDirection = -1;
            PlayChannel((_currentIndex - 1 + _channels.Count) % _channels.Count);
        }
        else if (e.Delta < 0)
        {
            _lastDirection = 1;
            PlayChannel((_currentIndex + 1) % _channels.Count);
        }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (SettingsPanel.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape) CloseAllPanels();
            return;
        }

        switch (e.Key)
        {
            case Key.F11:
                ToggleFullScreen();
                break;
            case Key.R:
                SwitchChannelSource();
                break;
            case Key.Escape:
                if (ChannelsPanel.Visibility == Visibility.Visible || EpgPanel.Visibility == Visibility.Visible)
                    CloseAllPanels();
                else if (_isFullScreen)
                    ToggleFullScreen();
                break;
            case Key.Up:
                if (_channels.Count > 0 && ChannelsPanel.Visibility != Visibility.Visible)
                {
                    _consecutiveFailures = 0;
                    _lastDirection = -1;
                    PlayChannel((_currentIndex - 1 + _channels.Count) % _channels.Count);
                }
                break;
            case Key.Down:
                if (_channels.Count > 0 && ChannelsPanel.Visibility != Visibility.Visible)
                {
                    _consecutiveFailures = 0;
                    _lastDirection = 1;
                    PlayChannel((_currentIndex + 1) % _channels.Count);
                }
                break;
        }
    }

    private void ToggleFullScreen()
    {
        _isFullScreen = !_isFullScreen;
        if (_isFullScreen)
        {
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = WindowState.Normal;
        }
        ShowBottomBar();
    }
}
