using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Xml;

namespace FederalTV;

public static class XmltvService
{
    public static string NormalizeTitle(string raw)
    {
        var s = Regex.Replace(raw.ToLowerInvariant(), @"\b(hd|fhd|uhd|4k|sd|\+0|\+2|\+4|\+7)\b", "");
        return Regex.Replace(s, @"[^a-zа-я0-9]", "");
    }

    public static (Dictionary<string, List<EpgProgram>> ById, Dictionary<string, List<EpgProgram>> ByNormName) Parse(Stream stream)
    {
        var byId = new Dictionary<string, List<EpgProgram>>();
        var namesById = new Dictionary<string, List<string>>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long minKeep = now - 86400, maxKeep = now + 86400 * 2;

        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
        string curChId = "", progChId = "", progTitle = "";
        long start = 0, stop = 0;

        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                if (reader.Name == "channel")
                {
                    curChId = reader.GetAttribute("id") ?? "";
                }
                else if (reader.Name == "display-name" && !string.IsNullOrEmpty(curChId))
                {
                    var dn = reader.ReadElementContentAsString().Trim();
                    if (!string.IsNullOrEmpty(dn))
                    {
                        if (!namesById.TryGetValue(curChId, out var list)) namesById[curChId] = list = new();
                        list.Add(dn);
                    }
                }
                else if (reader.Name == "programme")
                {
                    progChId = reader.GetAttribute("channel") ?? "";
                    start = ParseDate(reader.GetAttribute("start"));
                    stop = ParseDate(reader.GetAttribute("stop"));
                    progTitle = "";
                }
                else if (reader.Name == "title" && !string.IsNullOrEmpty(progChId))
                {
                    progTitle = reader.ReadElementContentAsString().Trim();
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.Name == "programme")
            {
                if (!string.IsNullOrEmpty(progChId) && !string.IsNullOrEmpty(progTitle) && stop > minKeep && start < maxKeep)
                {
                    if (!byId.TryGetValue(progChId, out var list)) byId[progChId] = list = new();
                    list.Add(new EpgProgram { Title = progTitle, Start = start, End = stop });
                }
                progChId = "";
            }
        }

        var byNormName = new Dictionary<string, List<EpgProgram>>();
        foreach (var (id, names) in namesById)
        {
            if (!byId.TryGetValue(id, out var progs)) continue;
            foreach (var n in names)
            {
                var norm = NormalizeTitle(n);
                if (!string.IsNullOrEmpty(norm) && !byNormName.ContainsKey(norm))
                    byNormName[norm] = progs;
            }
        }
        return (byId, byNormName);
    }

    private static long ParseDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        if (DateTimeOffset.TryParseExact(raw.Trim(), "yyyyMMddHHmmss zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
            return dto.ToUnixTimeSeconds();
        if (raw.Length >= 14 && DateTimeOffset.TryParseExact(raw[..14], "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto2))
            return dto2.ToUnixTimeSeconds();
        return 0;
    }
}
