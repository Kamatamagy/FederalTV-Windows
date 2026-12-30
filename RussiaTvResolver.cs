using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FederalTV;

public static class RussiaTvResolver
{
    private static readonly string BaseUrl = Encoding.UTF8.GetString(
        Convert.FromBase64String("aHR0cHM6Ly9ydXNzaWEtdHYub25saW5l")
    );

    // Сопоставление канонических ключей каналов со слагами страниц на russia-tv.online
    private static readonly Dictionary<string, string[]> ChannelSlugs = new()
    {
        ["первыйканал"] = new[] { "pervyj-kanal", "pervyi-kanal", "1tv" },
        ["россия1"] = new[] { "rossiya-1", "russia-1" },
        ["матчтв"] = new[] { "match-tv" },
        ["нтв"] = new[] { "ntv" },
        ["пятыйканал"] = new[] { "pyatyj-kanal", "5-kanal" },
        ["россияк"] = new[] { "rossiya-k", "kultura" },
        ["россия24"] = new[] { "rossiya-24", "russia-24" },
        ["карусель"] = new[] { "karusel" },
        ["отр"] = new[] { "otr" },
        ["твцентр"] = new[] { "tv-centr", "tvc" },
        ["рентв"] = new[] { "ren-tv" },
        ["спас"] = new[] { "spas" },
        ["стс"] = new[] { "sts" },
        ["домашний"] = new[] { "domashnij", "domashniy" },
        ["тв3"] = new[] { "tv-3", "tv3" },
        ["пятница"] = new[] { "pyatnica", "pyatnitsa" },
        ["звезда"] = new[] { "zvezda" },
        ["мир"] = new[] { "mir" },
        ["тнт"] = new[] { "tnt" },
        ["музтв"] = new[] { "muz-tv" },
        ["че"] = new[] { "che" },
        ["ю"] = new[] { "yu", "u" },
        ["солнце"] = new[] { "solnce", "solntse" },
        ["суббота"] = new[] { "subbota" },
        ["тнт4"] = new[] { "tnt4" },
        ["стслайв"] = new[] { "sts-love" }
    };

    private static Dictionary<string, string>? _discoveredRoutes;

    public static async Task<string?> ResolveStreamUrlAsync(
        TvChannel channel,
        AppSettings settings,
        CancellationToken ct)
    {
        var canonKey = ChannelSorter.CanonicalKey(channel.Title);
        if (string.IsNullOrEmpty(canonKey)) return null;

        try
        {
            using var client = CreateClient(settings);

            // 1. Пробуем сначала динамически найденный URL страницы канала с главной
            var routes = await GetDiscoveredRoutesAsync(client, ct);
            if (routes.TryGetValue(canonKey, out var discoveredUrl))
            {
                var stream = await ExtractM3u8FromPageAsync(client, discoveredUrl, ct);
                if (!string.IsNullOrEmpty(stream)) return stream;
            }

            // 2. Пробуем известные слаги страниц /channel/<slug>
            if (ChannelSlugs.TryGetValue(canonKey, out var slugs))
            {
                foreach (var slug in slugs)
                {
                    if (ct.IsCancellationRequested) return null;
                    var pageUrl = $"{BaseUrl}/channel/{slug}";
                    var stream = await ExtractM3u8FromPageAsync(client, pageUrl, ct);
                    if (!string.IsNullOrEmpty(stream)) return stream;
                }
            }
        }
        catch { }

        return null;
    }

    private static async Task<Dictionary<string, string>> GetDiscoveredRoutesAsync(HttpClient client, CancellationToken ct)
    {
        if (_discoveredRoutes != null) return _discoveredRoutes;

        var map = new Dictionary<string, string>();
        try
        {
            var html = await client.GetStringAsync(BaseUrl, ct);
            var matches = Regex.Matches(
                html,
                @"<a[^>]+href=""([^""]*?/channel/[^""]+)""[^>]*>(.*?)</a>",
                RegexOptions.Singleline | RegexOptions.IgnoreCase
            );

            foreach (Match m in matches)
            {
                var href = m.Groups[1].Value.Trim();
                var innerText = Regex.Replace(m.Groups[2].Value, "<.*?>", " ").Trim();
                var key = ChannelSorter.CanonicalKey(innerText);
                if (string.IsNullOrEmpty(key) || map.ContainsKey(key)) continue;

                var fullUrl = href.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? href
                    : $"{BaseUrl}{(href.StartsWith("/") ? "" : "/")}{href}";
                map[key] = fullUrl;
            }
        }
        catch { }

        if (map.Count > 0) _discoveredRoutes = map;
        return map;
    }

    private static async Task<string?> ExtractM3u8FromPageAsync(HttpClient client, string pageUrl, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, pageUrl);
            req.Headers.Referrer = new Uri(BaseUrl + "/");
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var html = await resp.Content.ReadAsStringAsync(ct);
            var unescaped = html.Replace(@"\/", "/").Replace(@"\u002F", "/");

            // Ищем прямую ссылку на .m3u8 поток в конфигурации плеера
            var m3u8Matches = Regex.Matches(
                unescaped,
                @"https?://[^\s""'<>\\]+\.m3u8(?:\?[^\s""'<>\\]*)?",
                RegexOptions.IgnoreCase
            );

            foreach (Match match in m3u8Matches)
            {
                var candidate = WebUtility.HtmlDecode(match.Value);
                if (!ChannelSorter.IsWinkBlocked(candidate))
                    return candidate;
            }

            // Если плеер подключён через iframe (Витрина ТВ / ЦТВ), заглядываем внутрь iframe
            var iframeMatch = Regex.Match(
                unescaped,
                @"<iframe[^>]+src=""(https?://[^""]+)""",
                RegexOptions.IgnoreCase
            );
            if (iframeMatch.Success)
            {
                var iframeUrl = WebUtility.HtmlDecode(iframeMatch.Groups[1].Value);
                using var iframeReq = new HttpRequestMessage(HttpMethod.Get, iframeUrl);
                iframeReq.Headers.Referrer = new Uri(pageUrl);
                using var iframeResp = await client.SendAsync(iframeReq, ct);
                if (iframeResp.IsSuccessStatusCode)
                {
                    var iframeHtml = (await iframeResp.Content.ReadAsStringAsync(ct)).Replace(@"\/", "/");
                    var innerMatch = Regex.Match(
                        iframeHtml,
                        @"https?://[^\s""'<>\\]+\.m3u8(?:\?[^\s""'<>\\]*)?",
                        RegexOptions.IgnoreCase
                    );
                    if (innerMatch.Success)
                        return WebUtility.HtmlDecode(innerMatch.Value);
                }
            }
        }
        catch { }

        return null;
    }

    private static HttpClient CreateClient(AppSettings settings)
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = true,
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true
        };

        if (settings.ProxyEnabled && !string.IsNullOrWhiteSpace(settings.ProxyHost))
        {
            var proxy = new WebProxy(settings.ProxyHost.Trim(), settings.ProxyPort);
            if (!string.IsNullOrWhiteSpace(settings.ProxyUser))
            {
                proxy.Credentials = new NetworkCredential(settings.ProxyUser.Trim(), settings.ProxyPassword);
            }
            handler.Proxy = proxy;
            handler.UseProxy = true;
        }

        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
        );
        return client;
    }
}
