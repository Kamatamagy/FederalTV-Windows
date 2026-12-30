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
        RegionComboBox.ItemsSource = RegionsData.All;
        FillSettingsUi();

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
            "--http-user-agent=Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
            "--http-referrer=https://wink.ru"
        };

        if (_settings.ProxyEnabled && !string.IsNullOrWhiteSpace(_settings.ProxyHost))
        {
            _proxyBridge.Start(_settings.ProxyHost, _settings.ProxyPort, _settings.ProxyUser, _settings.ProxyPassword);
            vlcOptions.Add($"--http-proxy=http://127.0.0.1:{_proxyBridge.LocalPort}");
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
            ProxyStatusText.Text = $"● Прокси: {_settings.ProxyHost.Trim()}:{_settings.ProxyPort}";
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

    private void PlayChannel(int index)
    {
        if (index < 0 || index >= _channels.Count || _libVlc == null || _mediaPlayer == null) return;

        _currentIndex = index;
        _currentBackupAttempt = 0;
        var channel = _channels[index];

        var totalSources = channel.AllStreamUrls().Count;
        SourceBtn.Content = totalSources > 1 ? $"Источник 1/{totalSources}" : "Источник 1/1";

        _settings.LastChannelId = channel.Id;
        _settings.Save();

        _isInternalSelection = true;
        ChannelsListBox.SelectedIndex = index;
        ChannelsListBox.ScrollIntoView(channel);
        _isInternalSelection = false;

        UpdateInfoBar();
        ShowBottomBar();
        StartStreamUrl(channel.StreamUrl);
    }

    private void StartStreamUrl(string url)
    {
        if (_libVlc == null || _mediaPlayer == null) return;

        _playCts?.Cancel();
        _playCts = new CancellationTokenSource();
        var token = _playCts.Token;
        var vlc = _libVlc;
        var mp = _mediaPlayer;

        Task.Run(() =>
        {
            if (token.IsCancellationRequested) return;
            try
            {
                using var media = new Media(vlc, new Uri(url));
                if (!token.IsCancellationRequested)
                {
                    mp.Play(media);
                }
            }
            catch { }
        }, token);
    }

    private void HandleStreamError()
    {
        if (_channels.Count == 0) return;

        var channel = _channels[_currentIndex];
        var urls = channel.AllStreamUrls();
        _currentBackupAttempt++;

        if (_currentBackupAttempt < urls.Count)
        {
            SourceBtn.Content = $"Источник {_currentBackupAttempt + 1}/{urls.Count}";
            ShowBanner($"«{channel.Title}»: резервный поток ({_currentBackupAttempt + 1}/{urls.Count})...");
            StartStreamUrl(urls[_currentBackupAttempt]);
            return;
        }

        _consecutiveFailures++;
        if (_consecutiveFailures >= _channels.Count)
        {
            ShowBanner("Нет доступных рабочих потоков в плейлисте");
            return;
        }

        var nextIdx = (_currentIndex + _lastDirection + _channels.Count) % _channels.Count;
        ShowBanner($"Канал «{channel.Title}» недоступен — переключение...");
        PlayChannel(nextIdx);
    }

    private void UpdateInfoBar()
    {
        if (_currentIndex < 0 || _currentIndex >= _channels.Count) return;
        var ch = _channels[_currentIndex];
        ChannelTitleText.Text = ch.DisplayNumberAndTitle;
        ProgramTitleText.Text = ch.CurrentProgramTitle;
        EpgListBox.ItemsSource = ch.Epg;
    }

    private void ShowBottomBar()
    {
        BottomBar.Visibility = Visibility.Visible;
        _hideBarTimer.Stop();
        if (IsExpandedFullScreen)
        {
            _hideBarTimer.Start();
        }
    }

    private void ShowBanner(string text)
    {
        StatusBannerText.Text = text;
        StatusBanner.Visibility = Visibility.Visible;
        _bannerTimer.Stop();
        _bannerTimer.Start();
    }
}
