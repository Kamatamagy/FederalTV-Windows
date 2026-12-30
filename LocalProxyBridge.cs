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

        _ = AcceptLoopAsync(_cts.Token);
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;
        LocalPort = 0;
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
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(5));
                await remoteClient.ConnectAsync(_remoteHost, _remotePort, connectCts.Token);

                var localStream = localClient.GetStream();
                var remoteStream = remoteClient.GetStream();

                var headerBytes = await ReadHttpHeadersAsync(localStream, connectCts.Token);
                if (headerBytes.Length == 0) return;

                var headerText = Encoding.ASCII.GetString(headerBytes);
                if (_authHeaderValue != null && !headerText.Contains("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase))
                {
                    var insertPos = headerText.IndexOf("\r\n", StringComparison.Ordinal);
                    if (insertPos > 0)
                    {
                        headerText = headerText.Insert(insertPos + 2, $"Proxy-Authorization: {_authHeaderValue}\r\n");
                    }
                }

                var modifiedHeaders = Encoding.ASCII.GetBytes(headerText);
                await remoteStream.WriteAsync(modifiedHeaders, connectCts.Token);
                await remoteStream.FlushAsync(connectCts.Token);

                var t1 = localStream.CopyToAsync(remoteStream, 32768, ct);
                var t2 = remoteStream.CopyToAsync(localStream, 32768, ct);
                await Task.WhenAny(t1, t2);
            }
            catch { }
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
