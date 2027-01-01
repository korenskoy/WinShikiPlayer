using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinShikiPlayer.Core;

public sealed record AppearanceSettings(string Theme, string Light, string Dark, bool Romaji);
public sealed record PlaybackSettings(bool AutoNext, bool AutoSkip, string Quality, string Sync, bool KeepEpisodeGaps = false);
public sealed record CaptionSettings(string Language, bool Studio, string Font, double Size, double Position, CaptionStyle? Style = null);
public sealed record CaptionStyle(string FontWeight, string TextColor, string OutlineColor, double OutlineWidth,
    bool ShadowEnabled, string BackgroundStyle, double BackgroundOpacity, int MaxLines)
{
    private static bool Color(string value) => value.Length == 7 && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit);

    internal bool IsValid() => FontWeight is "regular" or "medium" or "semibold" or "bold" or "heavy"
        && Color(TextColor) && Color(OutlineColor) && OutlineWidth is >= 0 and <= 8
        && BackgroundStyle is "none" or "shadow" or "box" && BackgroundOpacity is >= 0 and <= 1
        && MaxLines is >= 1 and <= 10;
}

// Deliberately separate from AppSettings. Connection and credential fields never enter the file.
public sealed record PortableSettings(int Version, AppearanceSettings? Appearance, PlaybackSettings? Playback, CaptionSettings? Captions)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false
    };

    public static PortableSettings Create(AppSettings s, bool appearance, bool playback, bool captions) => new(1,
        appearance ? new(s.Theme, s.LightTheme, s.DarkTheme, s.PreferRomaji) : null,
        playback ? new(s.AutoNext, s.AutoSkipChapters, s.PreferredQuality, s.ProgressSync, s.KeepEpisodeGaps) : null,
        captions ? new(s.SubtitleLanguage, s.SubtitleStudioStyle, s.SubtitleFont, s.SubtitleSize, s.SubtitleVerticalPosition,
            new(s.SubtitleFontWeight, s.SubtitleTextColor, s.SubtitleOutlineColor, s.SubtitleOutlineWidth,
                s.SubtitleShadowEnabled, s.SubtitleBackgroundStyle, s.SubtitleBackgroundOpacity, s.SubtitleMaxLines)) : null);

    public string Export()
    {
        Validate();
        return JsonSerializer.Serialize(this, Options);
    }

    public static PortableSettings Parse(string json)
    {
        var settings = JsonSerializer.Deserialize<PortableSettings>(json, Options) ?? throw new JsonException();
        settings.Validate();
        return settings;
    }

    private void Validate()
    {
        if (Version != 1 || (Appearance is null && Playback is null && Captions is null)
            || Appearance is { } a && (a.Theme is not ("Dark" or "Light" or "System" or "auto.custom" or "auto.otaku" or "auto.plum")
                && !AppPalette.All.Any(x => x.Id == a.Theme)
                || !AppPalette.All.Any(x => !x.Dark && x.Id == a.Light) || !AppPalette.All.Any(x => x.Dark && x.Id == a.Dark))
            || Playback is { } p && (p.Quality is not ("auto" or "1080" or "720" or "480" or "360")
                || p.Sync is not ("manual" or "listedOnly" or "addWhileWatching"))
            || Captions is { } c && (c.Language is not ("auto" or "subru" or "suben" or "off")
                || string.IsNullOrWhiteSpace(c.Font) || c.Font.Length > 100 || c.Font.Any(char.IsControl)
                || c.Style?.IsValid() == false
                || !double.IsFinite(c.Size) || c.Size is < 12 or > 72
                || !double.IsFinite(c.Position) || c.Position is < 0.1 or > 0.98))
            throw new JsonException("Недопустимые параметры.");
    }
}

public sealed class NetworkJournalHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    private static readonly Queue<string> Rows = new();
    private static bool _enabled;
    public static bool Enabled
    {
        get { lock (Rows) return _enabled; }
        set { lock (Rows) { _enabled = value; if (!value) Rows.Clear(); } }
    }

    public static string Snapshot() { lock (Rows) return string.Join(Environment.NewLine, Rows.Reverse()); }
    public static void Clear() { lock (Rows) Rows.Clear(); }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!Enabled) return await base.SendAsync(request, cancellationToken);
        var start = Stopwatch.GetTimestamp();
        var result = "ошибка";
        try
        {
            var response = await base.SendAsync(request, cancellationToken);
            result = ((int)response.StatusCode).ToString();
            return response;
        }
        catch (OperationCanceledException) { result = "отмена"; throw; }
        finally
        {
            var method = request.Method.Method is "GET" or "POST" or "PATCH" or "DELETE" or "PUT" or "HEAD" ? request.Method.Method : "HTTP";
            lock (Rows)
            {
                if (_enabled)
                {
                    if (Rows.Count >= 100) Rows.Dequeue();
                    Rows.Enqueue($"{DateTime.Now:HH:mm:ss}   {method}   {result}   {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} мс");
                }
            }
        }
    }
}
