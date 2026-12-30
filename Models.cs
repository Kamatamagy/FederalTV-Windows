using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace FederalTV;

public class TvChannel
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string StreamUrl { get; set; } = "";
    public List<string> BackupUrls { get; set; } = new();
    public string? LogoUrl { get; set; }
    public string? TvgId { get; set; }
    public string? Group { get; set; }
    public List<EpgProgram> Epg { get; set; } = new();

    public List<string> AllStreamUrls() =>
        new[] { StreamUrl }.Concat(BackupUrls).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct().ToList();

    public EpgProgram? CurrentProgram()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return Epg.FirstOrDefault(p => now >= p.Start && now < p.End);
    }

    public string DisplayNumberAndTitle { get; set; } = "";
    public string CurrentProgramTitle => CurrentProgram()?.Title ?? "Нет данных EPG";
}

public class EpgProgram
{
    public string Title { get; set; } = "";
    public long Start { get; set; }
    public long End { get; set; }

    public string TimeFormatted =>
        $"{DateTimeOffset.FromUnixTimeSeconds(Start).ToLocalTime():HH:mm} — {Title}";
}

public record TvRegion(string Id, string Name, string[] Keywords, string[] AllowedOffsets);

public static class RegionsData
{
    public static readonly List<TvRegion> All = new()
    {
        new("all", "Все регионы", Array.Empty<string>(), Array.Empty<string>()),
        new("tat", "Республика Татарстан (Казань)", new[] { "татарстан", "казан", "тнв", "эфир", "майдан", "челны" }, new[] { "+0", "+3" }),
        new("msk", "Москва и МО (МСК)", new[] { "москва", "московск", "подмосков", "360" }, new[] { "+0", "+3" }),
        new("spb", "Санкт-Петербург и ЛО", new[] { "петербург", "спб", "ленинград", "78" }, new[] { "+0", "+3" }),
        new("bash", "Башкортостан (Уфа)", new[] { "башкортостан", "уфа", "бст" }, new[] { "+2", "+5" }),
        new("ekb", "Свердловская обл. (Екатеринбург)", new[] { "екатеринбург", "свердлов", "урал", "отв" }, new[] { "+2", "+5" }),
        new("nsk", "Новосибирская обл. (+4 МСК)", new[] { "новосибирск", "сибирь", "отс" }, new[] { "+4", "+7" }),
        new("krd", "Краснодарский край (Сочи)", new[] { "краснодар", "кубань", "сочи" }, new[] { "+0", "+3" }),
        new("vld", "Приморский край (Владивосток)", new[] { "владивосток", "примор", "отв-прим" }, new[] { "+7", "+10" })
    };
}

public class AppSettings
{
    public string CustomM3uUrl { get; set; } = "";
    public string CustomEpgUrl { get; set; } = "";
    public string SelectedRegionId { get; set; } = "tat";
    public string LastChannelId { get; set; } = "";

    // Настройки HTTP-прокси
    public bool ProxyEnabled { get; set; } = false;
    public string ProxyHost { get; set; } = "";
    public int ProxyPort { get; set; } = 8080;
    public string ProxyUser { get; set; } = "";
    public string ProxyPassword { get; set; } = "";

    private static readonly string FilePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
        }
        catch { }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(FilePath, json);
        }
        catch { }
    }

    public string BuildVlcProxyUri()
    {
        if (!ProxyEnabled || string.IsNullOrWhiteSpace(ProxyHost)) return "";
        var host = ProxyHost.Trim();
        if (!string.IsNullOrWhiteSpace(ProxyUser))
        {
            var u = Uri.EscapeDataString(ProxyUser.Trim());
            var p = Uri.EscapeDataString(ProxyPassword);
            return $"http://{u}:{p}@{host}:{ProxyPort}";
        }
        return $"http://{host}:{ProxyPort}";
    }
}
