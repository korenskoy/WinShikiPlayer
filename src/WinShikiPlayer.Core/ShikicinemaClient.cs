using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WinShikiPlayer.Core;

public sealed record VideoTranslation(int Id, string Kind, string Language, string Author, string Edition, Uri Url)
{
    public string Host => Url.Host;
    public string Title => string.Join(" · ", new[] { Author, Kind, Language, Edition }.Where(x => x.Length > 0));
    public override string ToString() => Title;
}

public sealed class ShikicinemaClient(HttpClient http)
{
    private const string Api = "https://smarthard.net/api/shikivideos/";
    private static readonly Regex Players = new("""
        \Ahttps://(?:
            www\.anilibria\.tv/public/iframe\.php\?id=[1-9][0-9]*&e=[1-9][0-9]*
          | video\.sibnet\.ru/shell\.php\?videoid=[0-9]+
          | ok\.ru/videoembed/[0-9]+(?:\?nochat=[01])?
          | vk\.com/video_ext\.php\?oid=-?[0-9]+&id=[0-9]+&hash=[a-fA-F0-9]{16}(?:&hd=[0-9])?
          | ebd\.cda\.pl/620x395/[0-9]+[a-f0-9]*
          | my\.mail\.ru/video/embed/[0-9]+
          | smotret-anime\.org/translations/embed/[1-9][0-9]*
          | sovetromantica\.com/embed/episode_[0-9]+_[0-9]+-(?:subtitles|dubbed)
          | dzen\.ru/embed/[a-zA-Z0-9_-]+(?:\?from_block=[a-zA-Z0-9_-]+&from=[a-zA-Z0-9_-]+&mute=[01]&autoplay=[01]&tv=[01])?
        )\z
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.NonBacktracking);

    public async Task<int> LengthAsync(int animeId, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(animeId);
        var data = await http.GetFromJsonAsync<JsonElement>($"{Api}{animeId}/length", ct);
        return data.GetProperty("length").GetInt32() is >= 0 and var length ? length : throw new InvalidDataException();
    }

    public async Task<List<VideoTranslation>> SearchAsync(int animeId, int episode, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(animeId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(episode);
        HashSet<(int, string)> seen = [];
        List<VideoTranslation> result = [];
        for (int offset = 0; offset < 10000; offset += 100)
        {
            var rows = await http.GetFromJsonAsync<JsonElement[]>($"{Api}{animeId}?episode={episode}&limit=100&offset={offset}", ct)
                ?? throw new InvalidDataException();
            var before = seen.Count;
            foreach (var row in rows)
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                int Number(string key) => row.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var i) ? i : 0;
                string Field(string key) => row.TryGetProperty(key, out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : "";
                var id = Number("id");
                if (id <= 0 || (row.TryGetProperty("anime_id", out _) ? Number("anime_id") : Number("animeId")) != animeId || Number("episode") != episode) continue;
                var url = Field("url");
                if (url.StartsWith("http://smotret-anime.org/", StringComparison.Ordinal)) url = "https" + url[4..];
                if (url.Length > 1024 || !Players.IsMatch(url)) continue;
                var uri = new Uri(url);
                if (uri.Host == "www.anilibria.tv" && !url.EndsWith($"&e={episode}", StringComparison.Ordinal)) continue;
                if (!seen.Add((id, uri.Host))) continue;
                var kind = Field("kind").Trim().ToLowerInvariant();
                if (kind is not ("озвучка" or "оригинал" or "субтитры")) continue;
                var lang = Field("language").Trim().ToLowerInvariant() switch
                {
                    "russian" => "ru", "english" => "en", "ua" => "uk", "" => "unknown", var code => code
                };
                var quality = Field("quality").Trim().ToUpperInvariant();
                result.Add(new(id, kind, lang, Field("author").Trim(), quality is "WEB" or "TV" or "BD" or "DVD" or "VHS" ? quality : "", uri));
            }
            if (rows.Length != 100 || before == seen.Count) break;
        }
        return result;
    }
}
