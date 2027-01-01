using System.Globalization;
using System.Net;
using System.Text.Json;

namespace WinShikiPlayer.Core;

public sealed record Anime365Playback(Dictionary<int, Uri> Streams, Uri? SubtitlesUri)
{
    public override string ToString() => $"Anime365 ({Streams.Count})";
}

public sealed partial class Anime365VideoClient(HttpClient http, ISecretStore secrets, Func<string, CancellationToken, Task>? validateMedia = null)
{
    private const string Key = "anime365-token";
    private const string Origin = "https://smotret-anime.org";
    private readonly Lock _sync = new();
    private long _revision;
    public bool Connected => !string.IsNullOrWhiteSpace(secrets.Read(Key));

    public void Disconnect()
    {
        lock (_sync)
        {
            _revision++;
            secrets.Delete(Key);
        }
    }

    public async Task ConnectAsync(string token, CancellationToken ct = default)
    {
        token = token.Trim();
        if (token.Length == 0) throw new ArgumentException("Введите токен Anime365.");
        long revision;
        lock (_sync) revision = ++_revision;
        if (!await PremiumAsync(token, ct)) throw new UnauthorizedAccessException("Нужна активная подписка Anime365.");
        lock (_sync)
        {
            ct.ThrowIfCancellationRequested();
            if (revision != _revision) throw new OperationCanceledException();
            secrets.Write(Key, token);
        }
    }

    public async Task<bool> CheckAsync(CancellationToken ct = default)
    {
        var token = secrets.Read(Key);
        if (string.IsNullOrWhiteSpace(token)) return false;
        try { return await PremiumAsync(token, ct) && secrets.Read(Key) == token; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private async Task<bool> PremiumAsync(string token, CancellationToken ct)
    {
        var user = await RequestAsync("me", ct, token);
        return user.GetProperty("isLogined").GetBoolean() && user.GetProperty("isPremium").GetBoolean();
    }

    private async Task<JsonElement> RequestAsync(string path, CancellationToken ct, string? token = null)
    {
        // The service requires a query parameter. Never propagate request URLs or response text to diagnostics.
        var url = $"{Origin}/api/{path}";
        if (token != null) url += "?access_token=" + Uri.EscapeDataString(token);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.CacheControl = new() { NoStore = true };
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new UnauthorizedAccessException();
            if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException();
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            var root = document.RootElement;
            if (root.TryGetPropertySafe("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                if (Number(error, "code") is 401 or 403) throw new UnauthorizedAccessException();
                throw new HttpRequestException();
            }
            return root.GetProperty("data").Clone();
        }
        catch (UnauthorizedAccessException) { throw new UnauthorizedAccessException("Проверьте токен Anime365."); }
        catch (Exception)
        {
            ct.ThrowIfCancellationRequested();
            throw new HttpRequestException("Не удалось получить данные Anime365.");
        }
    }

    private static string Field(JsonElement row, string name) =>
        row.TryGetPropertySafe(name, out var value) ? value.ToString().Trim() : "";

    private static int Number(JsonElement row, string name) =>
        int.TryParse(Field(row, name), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var id) ? id : 0;

    private async Task<Dictionary<int, int>> SeriesAsync(int animeId, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(animeId);
        var series = await RequestAsync($"series/?myAnimeListId={animeId}&fields=id,myAnimeListId,episodes", ct);
        var match = series.EnumerateArray().FirstOrDefault(x => Number(x, "myAnimeListId") == animeId && Number(x, "id") > 0);
        if (match.ValueKind == JsonValueKind.Undefined) return [];
        // Prefer normal episodes to specials. Never choose between ambiguous IDs.
        return match.GetProperty("episodes").EnumerateArray()
            .Where(x => Number(x, "isActive") == 1)
            .Select(x => (Id: Number(x, "id"), Episode: Number(x, "episodeInt"), Type: Field(x, "episodeType")))
            .Where(x => x.Id > 0 && x.Episode is > 0 and <= 10000 && x.Type is "tv" or "movie" or "ova" or "ona" or "special" or "tv_special")
            .GroupBy(x => x.Episode)
            .Select(g => (g.Key, Ids: g.GroupBy(x => x.Type is "special" or "tv_special").OrderBy(x => x.Key)
                .First().Select(x => x.Id).Distinct().ToArray()))
            .Where(x => x.Ids.Length == 1).ToDictionary(x => x.Key, x => x.Ids[0]);
    }

    public async Task<int[]> EpisodesAsync(int animeId, CancellationToken ct = default) =>
        (await SeriesAsync(animeId, ct)).Keys.Order().ToArray();

    public async Task<List<VideoTranslation>> SearchAsync(int animeId, int episode, CancellationToken ct = default)
    {
        var series = await SeriesAsync(animeId, ct);
        if (!series.TryGetValue(episode, out var id)) return [];
        var detail = await RequestAsync($"episodes/{id}?fields=id,translations", ct);
        if (Number(detail, "id") != id) throw new InvalidDataException();
        List<VideoTranslation> result = [];
        foreach (var row in detail.GetProperty("translations").EnumerateArray())
        {
            var translation = Number(row, "id");
            if (translation <= 0 || Number(row, "isActive") != 1) continue;
            var kind = Field(row, "typeKind").ToLowerInvariant() switch
            {
                "voice" or "voiceoth" => "озвучка", "sub" or "suboth" => "субтитры", "raw" => "оригинал", _ => ""
            };
            if (kind.Length == 0) continue;
            var lang = Field(row, "typeLang").ToLowerInvariant();
            result.Add(new(translation, kind, lang is "" or "er" ? "unknown" : lang, Field(row, "authorsSummary"),
                Field(row, "qualityType").ToUpperInvariant(), new($"{Origin}/translations/embed/{translation}")));
        }
        return result;
    }

    public async Task<Anime365Playback> ResolveAsync(int translationId, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(translationId);
        var token = secrets.Read(Key);
        if (string.IsNullOrWhiteSpace(token) || !await PremiumAsync(token, ct))
            throw new UnauthorizedAccessException("Нужна активная подписка Anime365.");
        var data = await RequestAsync($"translations/embed/{translationId}", ct, token);
        if (secrets.Read(Key) != token) throw new OperationCanceledException();
        Dictionary<int, Uri> streams = [];
        if (data.TryGetPropertySafe("stream", out var qualities) && qualities.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in qualities.EnumerateArray().OrderByDescending(x => Number(x, "height")))
            {
                var height = Number(item, "height");
                if (height <= 0 || !item.TryGetPropertySafe("urls", out var urls) || urls.ValueKind != JsonValueKind.Array) continue;
                foreach (var url in urls.EnumerateArray())
                    if (MediaUri(url.ToString(), token) is { } uri) { streams.TryAdd(height, uri); break; }
            }
        }
        if (streams.Count == 0) throw new InvalidDataException("Нет доступных потоков Anime365.");
        return new(streams, MediaUri(Field(data, "subtitlesUrl"), token, true));
    }

    private static Uri? MediaUri(string value, string token, bool relative = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (relative && Uri.TryCreate(new Uri(Origin), value, out var absolute)) value = absolute.AbsoluteUri;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort ||
            uri.UserInfo.Length != 0 || uri.HostNameType != UriHostNameType.Dns || !uri.Host.Contains('.') ||
            uri.Host.Split('.')[^1] is "local" or "localhost" or "internal") return null;
        var suffix = uri.IdnHost.AsSpan(uri.IdnHost.LastIndexOf('.') + 1);
        if (suffix.Length is < 2 or > 63 || suffix.ContainsAnyExceptInRange('a', 'z')) return null;
        var decoded = Uri.UnescapeDataString(value);
        return decoded.Contains(token, StringComparison.Ordinal) || decoded.Contains("access_token", StringComparison.OrdinalIgnoreCase) ? null : uri;
    }
}
