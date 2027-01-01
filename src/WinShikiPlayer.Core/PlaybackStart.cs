namespace WinShikiPlayer.Core;

public sealed record PlaybackStart(int Episode, int Season = 1, double PositionSeconds = 0, int TranslationId = 0)
{
    public bool CanResume => PositionSeconds > 1;
    public KodikEpisode? FindEpisode(IEnumerable<KodikEpisode> episodes) =>
        episodes.FirstOrDefault(x => x.Number == Episode && x.Season == Season)
        ?? episodes.FirstOrDefault(x => x.Number == Episode);

    // Only the primary action may skip gaps. Explicit episode selection stays exact.
    public PlaybackStart? ForTranslation(KodikTranslation translation)
    {
        var episodes = translation.Episodes;
        var selected = FindEpisode(episodes)
            ?? episodes.Where(x => x.Number > Episode).MinBy(x => (x.Number, x.Season))
            ?? episodes.MinBy(x => (x.Number, x.Season));
        if (selected is null) return null;
        var sameEpisode = selected.Number == Episode && selected.Season == Season;
        return new(selected.Number, selected.Season, sameEpisode ? PositionSeconds : 0, translation.Id);
    }

    public KodikTranslation? PreferredTranslation(List<KodikTranslation> translations) =>
        translations.FirstOrDefault(x => x.Id == TranslationId && x.Episodes.Count > 0)
        ?? translations.FirstOrDefault(x => FindEpisode(x.Episodes) is not null)
        ?? translations.FirstOrDefault(x => x.Episodes.Count > 0);

    public WatchEntry ToWatchEntry(Anime anime, KodikTranslation? translation = null)
    {
        var available = translation is null ? null : FindEpisode(translation.Episodes);
        if (translation is not null && available is null)
            throw new InvalidOperationException($"Эпизод {Episode} недоступен в озвучке «{translation.Title}». Выберите другую озвучку.");
        var season = available?.Season ?? Season;
        return new(anime, Episode, season == Season ? PositionSeconds : 0, 0, DateTimeOffset.UtcNow,
            translation?.Id ?? TranslationId, season);
    }

    public static PlaybackStart Select(Anime anime, WatchEntry? saved, KodikTranslation? translation = null)
    {
        if (saved?.Anime.Id != anime.Id) saved = null;
        var watched = Math.Max(0, anime.UserRate?.Episodes ?? 0);
        var next = watched < int.MaxValue ? watched + 1 : watched;
        // Shikimori's progress determines the next episode. Local progress only
        // resumes that episode; an old replay must not override the user's list.
        if (anime.UserRate is null && saved is { Episode: > 0 })
            next = IsComplete(saved) && saved.Episode < int.MaxValue ? saved.Episode + 1 : saved.Episode;
        // The schedule can lag behind a newly published episode in the selected studio.
        var available = Math.Max(anime.AvailableEpisodes, translation?.Episodes.Max(x => (int?)x.Number) ?? 0);
        var episode = available > 0 ? Math.Clamp(next, 1, available) : Math.Max(1, next);
        var season = saved?.Episode == episode ? saved.Season : 1;
        var start = new PlaybackStart(episode, season, TranslationId: saved?.TranslationId ?? 0);
        if (translation is not null) start = start.ForTranslation(translation) ?? start;
        var canResume = saved is not null && saved.Episode == start.Episode && saved.Season == start.Season && saved.Episode > watched &&
            double.IsFinite(saved.PositionSeconds) && saved.PositionSeconds > 1 && !IsComplete(saved);
        return canResume ? start with { PositionSeconds = saved!.PositionSeconds } : start;
    }

    private static bool IsComplete(WatchEntry saved) => double.IsFinite(saved.DurationSeconds) && saved.DurationSeconds > 0 &&
        saved.PositionSeconds / saved.DurationSeconds >= VideoSelection.WatchedThreshold;
}
