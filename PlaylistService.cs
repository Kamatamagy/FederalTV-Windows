using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace FederalTV;

public class PlaylistService
{
    private static string B64(string s) => Encoding.UTF8.GetString(Convert.FromBase64String(s));

    public static readonly string DefaultM3uUrl = B64("aHR0cHM6Ly9uZ3JjaC5naXRodWIuaW8vaXB0di9ydS5tM3U=");
    public static readonly string DefaultXmltvUrl = B64("aHR0cHM6Ly9pcHR2eC5vbmUvZXBnL2VwZ19saXRlLnhtbC5neg==");

    private static HttpClient CreateHttpClient(AppSettings settings)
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

        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FederalTvWindows/1.0");
        return client;
    }

    public async Task<List<TvChannel>> LoadChannelsAsync(AppSettings settings)
    {
        using var client = CreateHttpClient(settings);
        var url = string.IsNullOrWhiteSpace(settings.CustomM3uUrl) ? DefaultM3uUrl : settings.CustomM3uUrl.Trim();
        var m3uText = await client.GetStringAsync(url);

        var parsed = ParseM3u(m3uText);
        var filtered = ChannelSorter.FilterByRegion(parsed, settings.SelectedRegionId);
        var sorted = ChannelSorter.DeduplicateAndSort(filtered, settings.SelectedRegionId);

        for (int i = 0; i < sorted.Count; i++)
        {
            sorted[i].DisplayNumberAndTitle = $"{i + 1}. {sorted[i].Title}";
        }
        return sorted;
    }

    public async Task AttachEpgAsync(List<TvChannel> channels, AppSettings settings)
    {
        try
        {
            using var client = CreateHttpClient(settings);
            var url = string.IsNullOrWhiteSpace(settings.CustomEpgUrl) ? DefaultXmltvUrl : settings.CustomEpgUrl.Trim();
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode) return;

            await using var rawStream = await response.Content.ReadAsStreamAsync();
            Stream xmlStream = url.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
                ? new GZipStream(rawStream, CompressionMode.Decompress)
                : rawStream;

            await using (xmlStream)
            {
                var (byId, byNormName) = XmltvService.Parse(xmlStream);
                var byCanonical = new Dictionary<string, List<EpgProgram>>();
                foreach (var (normName, progs) in byNormName)
                {
                    var canon = ChannelSorter.CanonicalKey(normName);
                    if (!string.IsNullOrEmpty(canon) && !byCanonical.ContainsKey(canon))
                        byCanonical[canon] = progs;
                }

                foreach (var ch in channels)
                {
                    if (!string.IsNullOrEmpty(ch.TvgId) && byId.TryGetValue(ch.TvgId, out var listById))
                        ch.Epg = listById.OrderBy(p => p.Start).ToList();
                    else if (byNormName.TryGetValue(XmltvService.NormalizeTitle(ch.Title), out var listByName))
                        ch.Epg = listByName.OrderBy(p => p.Start).ToList();
                    else if (byCanonical.TryGetValue(ChannelSorter.CanonicalKey(ch.Title), out var listByCanon))
                        ch.Epg = listByCanon.OrderBy(p => p.Start).ToList();
                }
            }
        }
        catch { }
    }

    private static List<TvChannel> ParseM3u(string content)
    {
        var result = new List<TvChannel>();
        var lines = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                           .Select(l => l.Trim())
                           .Where(l => l.Length > 0);

        string title = "";
        string? logo = null, tvgId = null, group = null;

        foreach (var line in lines)
        {
            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                tvgId = ExtractAttr(line, "tvg-id");
                logo = ExtractAttr(line, "tvg-logo");
                group = ExtractAttr(line, "group-title");
                var commaIdx = line.LastIndexOf(',');
                title = commaIdx >= 0 ? line[(commaIdx + 1)..].Trim() : "";
            }
            else if (!line.StartsWith("#") && !string.IsNullOrEmpty(title))
            {
                var lowerT = title.ToLowerInvariant();
                var lowerU = line.ToLowerInvariant();
                bool isPromo = lowerT.Contains("поддержи") || lowerT.Contains("плейлист") ||
                               lowerT.Contains("dalink") || lowerT.Contains("donat") ||
                               lowerT.Contains("t.me") || lowerU.Contains("dalink") || lowerU.Contains("donat");

                if (!isPromo)
                {
                    result.Add(new TvChannel
                    {
                        Id = !string.IsNullOrWhiteSpace(tvgId) ? tvgId! : $"ch_{result.Count + 1}",
                        Title = title,
                        StreamUrl = line,
                        LogoUrl = logo,
                        TvgId = tvgId,
                        Group = group
                    });
                }
                title = ""; logo = null; tvgId = null; group = null;
            }
        }
        return result;
    }

    private static string? ExtractAttr(string line, string attr)
    {
        var m = Regex.Match(line, $@"{attr}=""([^""]*)""", RegexOptions.IgnoreCase);
        return m.Success && !string.IsNullOrWhiteSpace(m.Groups[1].Value) ? m.Groups[1].Value : null;
    }
}
