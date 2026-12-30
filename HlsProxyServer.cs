using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FederalTV;

public sealed class HlsProxyServer : IDisposable
{
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private HttpClient? _httpClient;

    public int Port { get; private set; }
    public event Action<string>? OnStatusChanged;

    public void Start(AppSettings settings)
    {
        Stop();
        _httpClient = CreateClient(settings);

        var tempTcp = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        tempTcp.Start();
        Port = ((IPEndPoint)tempTcp.LocalEndpoint).Port;
        tempTcp.Stop();

        _cts = new CancellationTokenSource();
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();

        OnStatusChanged?.Invoke("HLS-ретранслятор готов");
        _ = ListenLoopAsync(_cts.Token);
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); _listener?.Close(); } catch { }
        try { _httpClient?.Dispose(); } catch { }
        _listener = null;
        _httpClient = null;
        Port = 0;
    }

    public string WrapUrl(string targetUrl)
    {
        if (Port == 0 || string.IsNullOrWhiteSpace(targetUrl)) return targetUrl;
        return $"http://127.0.0.1:{Port}/stream?url={Uri.EscapeDataString(targetUrl)}";
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null && _listener.IsListening)
        {
            try
            {
                var ctx = await _listener.GetContextAsync();
                _ = HandleRequestAsync(ctx, ct);
            }
            catch { break; }
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            var rawUrl = ctx.Request.QueryString["url"];
            if (string.IsNullOrWhiteSpace(rawUrl) || _httpClient == null)
            {
                ctx.Response.StatusCode = 400;
                ctx.Response.Close();
                return;
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, rawUrl);
            if (rawUrl.Contains("russia-tv", StringComparison.OrdinalIgnoreCase))
            {
                req.Headers.Referrer = new Uri("https://russia-tv.online");
            }

            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            OnStatusChanged?.Invoke($"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");

            ctx.Response.StatusCode = (int)resp.StatusCode;
            if (!resp.IsSuccessStatusCode)
            {
                ctx.Response.Close();
                return;
            }

            var contentType = resp.Content.Headers.ContentType?.MediaType ?? "";
            bool isM3u8 = rawUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                          contentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase);

            if (isM3u8)
            {
                var text = await resp.Content.ReadAsStringAsync(ct);
                var baseUri = new Uri(rawUrl);
                var rewritten = RewriteM3u8(text, baseUri);
                var bytes = Encoding.UTF8.GetBytes(rewritten);

                ctx.Response.ContentType = "application/vnd.apple.mpegurl";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes, ct);
            }
            else
            {
                ctx.Response.ContentType = string.IsNullOrEmpty(contentType) ? "video/mp2t" : contentType;
                if (resp.Content.Headers.ContentLength.HasValue)
                {
                    ctx.Response.ContentLength64 = resp.Content.Headers.ContentLength.Value;
                }
                await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
                await netStream.CopyToAsync(ctx.Response.OutputStream, 32768, ct);
            }

            ctx.Response.OutputStream.Close();
        }
        catch (Exception ex)
        {
            OnStatusChanged?.Invoke($"Ошибка сети: {ex.Message}");
            try { ctx.Response.StatusCode = 502; ctx.Response.Close(); } catch { }
        }
    }

    private string RewriteM3u8(string content, Uri baseUri)
    {
        var lines = content.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        var sb = new StringBuilder();

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                sb.AppendLine(line);
                continue;
            }

            if (trimmed.StartsWith("#"))
            {
                var updated = System.Text.RegularExpressions.Regex.Replace(
                    line,
                    @"URI=""([^""]+)""",
                    m =>
                    {
                        var abs = new Uri(baseUri, m.Groups[1].Value).ToString();
                        return $"URI=\"{WrapUrl(abs)}\"";
                    });
                sb.AppendLine(updated);
            }
            else
            {
                var absUrl = new Uri(baseUri, trimmed).ToString();
                sb.AppendLine(WrapUrl(absUrl));
            }
        }
        return sb.ToString();
    }

    private static HttpClient CreateClient(AppSettings settings)
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = true,
            PreAuthenticate = true,
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true
        };

        if (settings.ProxyEnabled && !string.IsNullOrWhiteSpace(settings.ProxyHost))
        {
            var proxy = new WebProxy(settings.ProxyHost.Trim(), settings.ProxyPort)
            {
                BypassProxyOnLocal = true
            };
            if (!string.IsNullOrWhiteSpace(settings.ProxyUser))
            {
                var creds = new NetworkCredential(settings.ProxyUser.Trim(), settings.ProxyPassword);
                proxy.Credentials = creds;
                handler.DefaultProxyCredentials = creds;
            }
            handler.Proxy = proxy;
            handler.UseProxy = true;
        }

        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
        );
        return client;
    }

    public void Dispose() => Stop();
}
