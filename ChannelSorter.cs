using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace FederalTV;

public static class ChannelSorter
{
    public static List<TvChannel> FilterByRegion(List<TvChannel> channels, string regionId)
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

    public static List<TvChannel> DeduplicateAndSort(List<TvChannel> channels, string regionId)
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
            var sorted = variants
                .OrderBy(v => IsWinkBlocked(v.StreamUrl))
                .ThenByDescending(v => IsHd(v.Title))
                .ToList();

            var primary = sorted[0];
            primary.BackupUrls = sorted.Skip(1).Select(v => v.StreamUrl).Where(u => u != primary.StreamUrl).Distinct().ToList();
            primary.LogoUrl ??= sorted.Select(v => v.LogoUrl).FirstOrDefault(l => !string.IsNullOrEmpty(l));
            primary.TvgId ??= sorted.Select(v => v.TvgId).FirstOrDefault(t => !string.IsNullOrEmpty(t));
            return primary;
        }).ToList();

        return unique.OrderBy(ch => FederalRank(ch, region)).ToList();
    }

    public static bool IsWinkBlocked(string url) =>
        url.Contains("zabava", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("wink", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("rt.ru", StringComparison.OrdinalIgnoreCase);

    public static bool IsHd(string title) =>
        Regex.IsMatch(title, @"\b(hd|fhd|uhd|4k|1080p|720p)\b", RegexOptions.IgnoreCase);

    public static string CanonicalKey(string raw)
    {
        // Убираем всё в скобках [Geo-blocked], (1080p), (Москва) и технические метки
        var cleaned = Regex.Replace(raw.ToLowerInvariant(), @"[\(\[\{].*?[\)\]\}]", " ");
        cleaned = Regex.Replace(cleaned, @"\b(hd|fhd|uhd|4k|sd|hq|lq|1080p|720p|576p|резерв|backup|alt|orig|оригинал|\+0|\+3)\b", " ");
        var norm = Regex.Replace(cleaned, @"[^a-zа-я0-9]", "");

        return norm switch
        {
            "первый" or "первыйканал" or "1канал" or "channelone" or "channelonerussia" or "1tv" => "первыйканал",
            "россия1" or "russia1" => "россия1",
            "матч" or "матчтв" or "matchtv" => "матчтв",
            "нтв" or "ntv" => "нтв",
            "пятый" or "пятыйканал" or "5канал" or "5tv" or "channel5" => "пятыйканал",
            "россияк" or "россиякультура" or "культура" or "russiak" or "russiaculture" => "россияк",
            "россия24" or "russia24" => "россия24",
            "карусель" or "karusel" => "карусель",
            "отр" or "общественноетелевидениероссии" or "otr" => "отр",
            "твц" or "твцентр" or "tvc" or "tvcenter" => "твцентр",
            "рен" or "рентв" or "rentv" => "рентв",
            "спас" or "spas" => "спас",
            "стс" or "sts" or "ctc" => "стс",
            "домашний" or "domashny" or "domashniy" => "домашний",
            "тв3" or "tv3" => "тв3",
            "пятница" or "pyatnitsa" or "friday" => "пятница",
            "звезда" or "zvezda" => "звезда",
            "мир" or "mir" => "мир",
            "тнт" or "tnt" => "тнт",
            "муз" or "музтв" or "muztv" => "музтв",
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
            "отр" => 9,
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
