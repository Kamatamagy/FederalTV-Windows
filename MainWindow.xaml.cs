using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using LibVLCSharp.Shared;

namespace FederalTV;

public partial class MainWindow : Window
{
    private LibVLC? _libVlc;
    private LibVLCSharp.Shared.MediaPlayer? _mediaPlayer;
    private AppSettings _settings = new();
    private readonly PlaylistService _playlistService = new();
    private readonly LocalProxyBridge _proxyBridge = new();
    private List<TvChannel> _channels = new();

    private int _currentIndex = 0;
    private int _currentBackupAttempt = 0;
    private int _consecutiveFailures = 0;
    private int _lastDirection = 1;
    private bool _isFullScreen = false;
    private bool _isInternalSelection = false;
    private CancellationTokenSource? _playCts;

    private readonly DispatcherTimer _hideBarTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _bannerTimer = new() { Interval = TimeSpan.FromSeconds(4) };

    private bool IsExpandedFullScreen => _isFullScreen || WindowState == WindowState.Maximized;

    public MainWindow()
    {
        InitializeComponent();
        Core.Initialize();

        _settings = AppSettings.Load();
        FillSettingsUi();

        _proxyBridge.OnStatusChanged += status => Dispatcher.Invoke(() =>
        {
            if (!_settings.ProxyEnabled || string.IsNullOrWhiteSpace(_settings.ProxyHost)) return;
            bool isError = status.Contains("403") || status.Contains("407") ||
                           status.Contains("Ошибка") || status.Contains("Таймаут") || status.Contains("разорвал");
            ProxyStatusBadge.Background = new SolidColorBrush(isError ? Color.FromRgb(183, 28, 28) : Color.FromRgb(27, 94, 32));
            ProxyStatusText.Foreground = Brushes.White;
            ProxyStatusText.Text = $"● {_settings.ProxyHost.Trim()}:{_settings.ProxyPort} ({status})";
        });

        _hideBarTimer.Tick += (_, _) =>
        {
            if (IsExpandedFullScreen &&
                ChannelsPanel.Visibility != Visibility.Visible &&
                EpgPanel.Visibility != Visibility.Visible &&
                SettingsPanel.Visibility != Visibility.Visible)
            {
                BottomBar.Visibility = Visibility.Collapsed;
            }
            _hideBarTimer.Stop();
        };

        _bannerTimer.Tick += (_, _) =>
        {
            StatusBanner.Visibility = Visibility.Collapsed;
            _bannerTimer.Stop();
        };

        StateChanged += (_, _) =>
        {
            if (IsExpandedFullScreen) ShowBottomBar();
            else
            {
                _hideBarTimer.Stop();
                BottomBar.Visibility = Visibility.Visible;
            }
        };

        Loaded += async (_, _) =>
        {
            InitVlcPlayer();
            await LoadPlaylistAsync();
        };

        Closed += (_, _) =>
        {
            _playCts?.Cancel();
            var mp = _mediaPlayer;
            var vlc = _libVlc;
            _mediaPlayer = null;
            _libVlc = null;
            Task.Run(() =>
            {
                try { mp?.Stop(); mp?.Dispose(); vlc?.Dispose(); } catch { }
            });
            _proxyBridge.Dispose();
        };
    }

    private void InitVlcPlayer()
    {
        _playCts?.Cancel();
        var oldMp = _mediaPlayer;
        var oldVlc = _libVlc;
        _mediaPlayer = null;
        _libVlc = null;
        _proxyBridge.Stop();

        if (oldMp != null || oldVlc != null)
        {
            Task.Run(() =>
            {
                try { oldMp?.Stop(); oldMp?.Dispose(); oldVlc?.Dispose(); } catch { }
            });
        }

        var vlcOptions = new List<string>
        {
            "--network-caching=1500",
            "--http-reconnect",
            "--http-user-agent=Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
        };

        if (_settings.ProxyEnabled && !string.IsNullOrWhiteSpace(_settings.ProxyHost))
        {
            _proxyBridge.Start(_settings.ProxyHost, _settings.ProxyPort, _settings.ProxyUser, _settings.ProxyPassword);
            var localProxyUrl = $"http://127.0.0.1:{_proxyBridge.LocalPort}";
            Environment.SetEnvironmentVariable("http_proxy", localProxyUrl);
            Environment.SetEnvironmentVariable("https_proxy", localProxyUrl);
            vlcOptions.Add($"--http-proxy={localProxyUrl}");
        }
        else
        {
            Environment.SetEnvironmentVariable("http_proxy", null);
            Environment.SetEnvironmentVariable("https_proxy", null);
        }

        UpdateProxyIndicator();

        _libVlc = new LibVLC(vlcOptions.ToArray());
        _mediaPlayer = new LibVLCSharp.Shared.MediaPlayer(_libVlc);
        _mediaPlayer.EncounteredError += (_, _) => Dispatcher.Invoke(HandleStreamError);
        _mediaPlayer.Playing += (_, _) => Dispatcher.Invoke(() => _consecutiveFailures = 0);

        VideoPlayerView.MediaPlayer = _mediaPlayer;
    }

    private void UpdateProxyIndicator()
    {
        if (_settings.ProxyEnabled && !string.IsNullOrWhiteSpace(_settings.ProxyHost) && _proxyBridge.LocalPort > 0)
        {
            ProxyStatusBadge.Background = new SolidColorBrush(Color.FromRgb(27, 94, 32));
            ProxyStatusText.Foreground = Brushes.White;
            ProxyStatusText.Text = $"● Прокси: {_settings.ProxyHost.Trim()}:{_settings.ProxyPort} ({_proxyBridge.LastStatus})";
        }
        else
        {
            ProxyStatusBadge.Background = new SolidColorBrush(Color.FromRgb(38, 50, 56));
            ProxyStatusText.Foreground = new SolidColorBrush(Color.FromRgb(176, 190, 197));
            ProxyStatusText.Text = "○ Прямое";
        }
    }

    private async Task LoadPlaylistAsync()
    {
        CenterOverlay.Visibility = Visibility.Visible;
        CenterStatusText.Text = "Загрузка каналов...";
        ErrorButtonsPanel.Visibility = Visibility.Collapsed;

        try
        {
            _channels = await _playlistService.LoadChannelsAsync(_settings);
            if (_channels.Count == 0)
            {
                CenterStatusText.Text = "Для выбранного региона каналов не найдено";
                ErrorButtonsPanel.Visibility = Visibility.Visible;
                return;
            }

            CenterOverlay.Visibility = Visibility.Collapsed;
            ChannelsListBox.ItemsSource = _channels;

            var savedIdx = _channels.FindIndex(c => c.Id == _settings.LastChannelId);
            _currentIndex = savedIdx >= 0 ? savedIdx : 0;
            _consecutiveFailures = 0;

            PlayChannel(_currentIndex);

            _ = Task.Run(async () =>
            {
                await _playlistService.AttachEpgAsync(_channels, _settings);
                Dispatcher.Invoke(() =>
                {
                    ChannelsListBox.Items.Refresh();
                    UpdateInfoBar();
                });
            });
        }
        catch (Exception ex)
        {
            CenterStatusText.Text = $"Ошибка загрузки: {ex.Message}";
            ErrorButtonsPanel.Visibility = Visibility.Visible;
        }
    }
}
