using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FederalTV;

public sealed class LocalProxyBridge : IDisposable
{
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private string _remoteHost = "";
    private int _remotePort;
    private string? _authHeaderValue;

    public int LocalPort { get; private set; }
    public string LastStatus { get; private set; } = "Ожидание запросов...";
    public event Action<string>? OnStatusChanged;

    public void Start(string remoteHost, int remotePort, string? user, string? password)
    {
        Stop();
        _remoteHost = remoteHost.Trim();
        _remotePort = remotePort;

        if (!string.IsNullOrWhiteSpace(user))
        {
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user.Trim()}:{password ?? ""}"));
            _authHeaderValue = $"Basic {token}";
        }
        else
        {
            _authHeaderValue = null;
        }

        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        LocalPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        UpdateStatus("Мост запущен");

        _ = AcceptLoopAsync(_cts.Token);
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;
        LocalPort = 0;
    }

    private void UpdateStatus(string status)
    {
        if (LastStatus == status) return;
        LastStatus = status;
        OnStatusChanged?.Invoke(status);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                client.NoDelay = true;
                _ = HandleClientAsync(client, ct);
            }
            catch { break; }
        }
    }

    private async Task HandleClientAsync(TcpClient localClient, CancellationToken ct)
    {
        using (localClient)
        using (var remoteClient = new TcpClient { NoDelay = true })
        {
            try
            {
                using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stepCts.CancelAfter(TimeSpan.FromSeconds(7));

                await remoteClient.ConnectAsync(_remoteHost, _remotePort, stepCts.Token);

                var localStream = localClient.GetStream();
                var remoteStream = remoteClient.GetStream();

                var reqHeaderBytes = await ReadHttpHeadersAsync(localStream, stepCts.Token);
                if (reqHeaderBytes.Length == 0) return;

                var reqHeaderText = Encoding.ASCII.GetString(reqHeaderBytes);
                bool isConnect = reqHeaderText.StartsWith("CONNECT ", StringComparison.OrdinalIgnoreCase);

                if (_authHeaderValue != null && !reqHeaderText.Contains("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase))
                {
                    var insertPos = reqHeaderText.IndexOf("\r\n", StringComparison.Ordinal);
                    if (insertPos > 0)
                    {
                        reqHeaderText = reqHeaderText.Insert(insertPos + 2, $"Proxy-Authorization: {_authHeaderValue}\r\n");
                    }
                }

                var modifiedReq = Encoding.ASCII.GetBytes(reqHeaderText);
                await remoteStream.WriteAsync(modifiedReq, stepCts.Token);
                await remoteStream.FlushAsync(stepCts.Token);

                // Читаем заголовки ответа от внешнего прокси, чтобы убедиться, что соединение разрешено
                var respHeaderBytes = await ReadHttpHeadersAsync(remoteStream, stepCts.Token);
                if (respHeaderBytes.Length == 0)
                {
                    UpdateStatus("Прокси разорвал соединение");
                    return;
                }

                var respHeaderText = Encoding.ASCII.GetString(respHeaderBytes);
                var firstLine = respHeaderText.Split(new[] { "\r\n" }, StringSplitOptions.None)[0];

                if (firstLine.Contains(" 200 "))
                {
                    UpdateStatus(isConnect ? "HTTPS-туннель 200 OK" : "HTTP 200 OK");
                }
                else
                {
                    UpdateStatus($"Ответ прокси: {firstLine}");
                }

                // Пересылаем заголовок ответа прокси обратно в LibVLC
                await localStream.WriteAsync(respHeaderBytes, stepCts.Token);
                await localStream.FlushAsync(stepCts.Token);

                // Если прокси отклонил запрос (403, 407, 502), дочитываем тело ошибки и закрываем
                if (!firstLine.Contains(" 200 ") && isConnect)
                {
                    return;
                }

                var t1 = localStream.CopyToAsync(remoteStream, 32768, ct);
                var t2 = remoteStream.CopyToAsync(localStream, 32768, ct);
                await Task.WhenAny(t1, t2);
            }
            catch (OperationCanceledException)
            {
                UpdateStatus("Таймаут ответа прокси");
            }
            catch (Exception ex)
            {
                UpdateStatus($"Ошибка моста: {ex.Message}");
            }
        }
    }

    private static async Task<byte[]> ReadHttpHeadersAsync(NetworkStream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[1];
        int state = 0;
        while (ms.Length < 16384)
        {
            int n = await stream.ReadAsync(buf, ct);
            if (n <= 0) break;
            ms.WriteByte(buf[0]);
            state = (state, buf[0]) switch
            {
                (0, (byte)'\r') => 1,
                (1, (byte)'\n') => 2,
                (2, (byte)'\r') => 3,
                (3, (byte)'\n') => 4,
                (_, (byte)'\r') => 1,
                _ => 0
            };
            if (state == 4) break;
        }
        return ms.ToArray();
    }

    public void Dispose() => Stop();
}
