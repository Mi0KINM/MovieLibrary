using System.Globalization;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Color = SixLabors.ImageSharp.Color;
using Rectangle = SixLabors.ImageSharp.Rectangle;
using Size = SixLabors.ImageSharp.Size;

namespace MovieLibrary;

internal static class GfriendsIndex
{
    private static Dictionary<string, string>? _index;
    private static readonly object _lock = new();
    private const string CdnBase = "https://raw.githubusercontent.com/gfriends/gfriends/master/Content/";
    private const string FiletreeUrl = "https://raw.githubusercontent.com/gfriends/gfriends/master/Filetree.json";

    private static string CachePath =>
        Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "gfriends-filetree.json");

    public static bool CacheExists => File.Exists(CachePath);

    private static readonly TimeSpan CacheTtl = TimeSpan.FromDays(7);

    // 惰性 TTL：缓存不存在或距上次写入超过 7 天即视为过期，由后台调用方触发刷新
    public static bool IsStale
    {
        get
        {
            try
            {
                if (!File.Exists(CachePath)) return true;
                return DateTime.UtcNow - File.GetLastWriteTimeUtc(CachePath) > CacheTtl;
            }
            catch { return false; }
        }
    }

    public static string? Lookup(string actorName)
    {
        var idx = _index;
        if (idx is null)
        {
            lock (_lock)
            {
                _index ??= LoadFromCache();
                idx = _index;
            }
        }
        if (idx is null || idx.Count == 0) return null;
        return idx.TryGetValue(actorName, out var url) ? url : null;
    }

    public static async Task<(int count, string? error)> RefreshAsync()
    {
        try
        {
            using var handler = new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.Add("User-Agent", "MovieLibrary/1.0");
            var json = await http.GetStringAsync(FiletreeUrl);
            // 原子写：先写临时文件再 Move 覆盖，避免写入中断留下半截缓存（LoadFromCache 会退化但缓存丢失）
            var tmp = CachePath + ".tmp";
            await File.WriteAllTextAsync(tmp, json, Encoding.UTF8);
            File.Move(tmp, CachePath, true);
            var idx = Parse(json);
            lock (_lock) { _index = idx; }
            return (idx.Count, null);
        }
        catch (Exception ex)
        {
            return (0, ex.Message);
        }
    }

    private static Dictionary<string, string>? LoadFromCache()
    {
        if (!File.Exists(CachePath)) return null;
        try
        {
            var json = File.ReadAllText(CachePath, Encoding.UTF8);
            return Parse(json);
        }
        catch { return null; }
    }

    private static Dictionary<string, string> Parse(string json)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("Content", out var content)) return result;
        foreach (var company in content.EnumerateObject())
        {
            foreach (var file in company.Value.EnumerateObject())
            {
                var key = file.Name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                    ? file.Name[..^4] : file.Name;
                var value = file.Value.GetString() ?? file.Name;
                var qIdx = value.IndexOf('?');
                var path = qIdx >= 0 ? value[..qIdx] : value;
                var query = qIdx >= 0 ? value[qIdx..] : "";
                var url = CdnBase + Uri.EscapeDataString(company.Name) + "/" + Uri.EscapeDataString(path) + query;
                result[key] = url;
            }
        }
        return result;
    }
}