using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace FederalTV;

public class PlaylistService
{
    public static readonly string DefaultM3uUrl = string.Join("/", "https:/", "ngrch.github.io", "iptv", "ru.m3u");
    public static readonly string DefaultXmltvUrl = string.Join("/", "https:/", "iptvx.one", "epg", "epg_lite.xml.gz");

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

        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FederalTvWindows/1.0");
        return client;
    }

    public async Task<List<TvChannel>> LoadChannelsAsync(AppSettings settings)
    {
        using var client = CreateHttpClient(settings);
        var url = string.IsNullOrWhiteSpace(settings.CustomM3uUrl) ? DefaultM3uUrl : settings.CustomM3uUrl.Trim();
        var m3uText = await client.GetStringAsync(url);

        var parsed = ParseM3u(m3uText);
        var filtered = FilterByRegion(parsed, settings.SelectedRegionId);
        var sorted = SortByFederalOrder(filtered, settings.SelectedRegionId);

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
                foreach (var ch in channels)
                {
                    if (!string.IsNullOrEmpty(ch.TvgId) && byId.TryGetValue(ch.TvgId, out var listById))
                        ch.Epg = listById.OrderBy(p => p.Start).ToList();
                    else if (byNormName.TryGetValue(XmltvService.NormalizeTitle(ch.Title), out var listByName))
                        ch.Epg = listByName.OrderBy(p => p.Start).ToList();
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

    private static List<TvChannel> FilterByRegion(List<TvChannel> channels, string regionId)
    {
        var region = RegionsData.All.FirstOrDefault(r => r.Id == regionId);
        if (region == null || region.Id == "all") return channels;

        var otherKeywords = RegionsData.All.Where(r => r.Id != "all" && r.Id != region.Id)
                                           .SelectMany(r => r.Keywords).ToArray();
        var offsetRegex = new Regex(@"([+-]\d{1,2})");

        return channels.Where(ch =>
        {
            var hay = $"{ch.Title} {ch.Group} {ch.TvgId}".ToLowerInvariant();
            if (region.Keywords.Any(k => hay.Contains(k))) return true;
            if (otherKeywords.Any(k => hay.Contains(k))) return false;

            var offsets = offsetRegex.Matches(hay).Select(m => m.Value).ToList();
            if (offsets.Count > 0) return offsets.Any(o => region.AllowedOffsets.Contains(o));
            return true;
        }).ToList();
    }

    private static List<TvChannel> SortByFederalOrder(List<TvChannel> channels, string regionId)
    {
        var region = RegionsData.All.FirstOrDefault(r => r.Id == regionId);
        var grouped = new Dictionary<string, List<TvChannel>>();

        foreach (var ch in channels)
        {
            var key = CanonicalKey(ch.Title);
            if (string.IsNullOrEmpty(key)) continue;
            if (!grouped.TryGetValue(key, out var list))
            {
                list = new List<TvChannel>();
                grouped[key] = list;
            }
            list.Add(ch);
        }

        var unique = grouped.Values.Select(variants =>
        {
            var sorted = variants.OrderByDescending(v => IsHd(v.Title)).ToList();
            var primary = sorted[0];
            primary.BackupUrls = sorted.Skip(1).Select(v => v.StreamUrl).Where(u => u != primary.StreamUrl).Distinct().ToList();
            primary.LogoUrl ??= sorted.Select(v => v.LogoUrl).FirstOrDefault(l => !string.IsNullOrEmpty(l));
            primary.TvgId ??= sorted.Select(v => v.TvgId).FirstOrDefault(t => !string.IsNullOrEmpty(t));
            return primary;
        }).ToList();

        return unique.OrderBy(ch => FederalRank(ch, region)).ToList();
    }

    private static bool IsHd(string title) => Regex.IsMatch(title, @"\b(hd|fhd|uhd|4k)\b", RegexOptions.IgnoreCase);

    private static string CanonicalKey(string raw)
    {
        var norm = Regex.Replace(raw.ToLowerInvariant(), @"\b(hd|fhd|uhd|4k|sd|hq|lq|резерв|backup|alt|orig|оригинал|\+0|\+3)\b", "");
        norm = Regex.Replace(norm, @"[^a-zа-я0-9]", "");
        return norm switch
        {
            "первый" or "первыйканал" or "1канал" => "первыйканал",
            "россия1" => "россия1",
            "матч" or "матчтв" => "матчтв",
            "пятый" or "пятыйканал" or "5канал" => "пятыйканал",
            "россияк" or "россиякультура" or "культура" => "россияк",
            "россия24" => "россия24",
            "твц" or "твцентр" => "твцентр",
            "рен" or "рентв" => "рентв",
            "тв3" => "тв3",
            "муз" or "музтв" => "музтв",
            _ => norm
        };
    }

    private static int FederalRank(TvChannel ch, TvRegion? region)
    {
        var key = CanonicalKey(ch.Title);
        var lower = ch.Title.ToLowerInvariant();
        return key switch
        {
            "первыйканал" => 1,
            "россия1" => 2,
            "матчтв" => 3,
            "нтв" => 4,
            "пятыйканал" => 5,
            "россияк" => 6,
            "россия24" => 7,
            "карусель" => 8,
            "отр" or "общественноетелевидениероссии" => 9,
            "твцентр" => 10,
            "рентв" => 11,
            "спас" => 12,
            "стс" => 13,
            "домашний" => 14,
            "тв3" => 15,
            "пятница" => 16,
            "звезда" => 17,
            "мир" => 18,
            "тнт" => 19,
            "музтв" => 20,
            _ when region != null && region.Id != "all" && region.Keywords.Any(k => lower.Contains(k)) => 21,
            _ => 100
        };
    }
}
