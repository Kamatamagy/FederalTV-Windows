using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using LibVLCSharp.Shared;

namespace FederalTV;

public partial class MainWindow : Window
{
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

        _playCts?.Cancel();
        _playCts = new CancellationTokenSource();
        var token = _playCts.Token;

        _ = ResolveAndPlayChannelAsync(channel, index, token);
    }

    private async Task ResolveAndPlayChannelAsync(TvChannel channel, int channelIndex, CancellationToken token)
    {
        var resolvedUrl = await RussiaTvResolver.ResolveStreamUrlAsync(channel, _settings, token);
        if (token.IsCancellationRequested || _currentIndex != channelIndex) return;

        if (!string.IsNullOrEmpty(resolvedUrl))
        {
            if (channel.StreamUrl != resolvedUrl)
            {
                var oldPrimary = channel.StreamUrl;
                channel.StreamUrl = resolvedUrl;
                if (!string.IsNullOrWhiteSpace(oldPrimary) && !channel.BackupUrls.Contains(oldPrimary))
                {
                    channel.BackupUrls.Insert(0, oldPrimary);
                }
            }
            var total = channel.AllStreamUrls().Count;
            Dispatcher.Invoke(() => SourceBtn.Content = $"Источник 1/{total}");
            StartStreamUrl(resolvedUrl, token);
        }
        else
        {
            StartStreamUrl(channel.StreamUrl, token);
        }
    }

    private void StartStreamUrl(string url, CancellationToken? externalToken = null)
    {
        if (_libVlc == null || _mediaPlayer == null) return;

        CancellationToken token;
        if (externalToken.HasValue)
        {
            token = externalToken.Value;
        }
        else
        {
            _playCts?.Cancel();
            _playCts = new CancellationTokenSource();
            token = _playCts.Token;
        }

        var vlc = _libVlc;
        var mp = _mediaPlayer;

        Task.Run(() =>
        {
            if (token.IsCancellationRequested) return;
            try
            {
                using var media = new Media(vlc, new Uri(url));
                if (_settings.ProxyEnabled && _proxyBridge.LocalPort > 0)
                {
                    media.AddOption($":http-proxy=http://127.0.0.1:{_proxyBridge.LocalPort}");
                }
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
