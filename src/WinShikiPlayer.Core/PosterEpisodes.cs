namespace WinShikiPlayer.Core;

public static class PosterEpisodes
{
    public static string? Release(Anime anime) => anime.EpisodesAired <= 0 ? null
        : anime.Episodes > 0 ? $"{anime.EpisodesAired} / {anime.Episodes}" : anime.EpisodesAired.ToString();

    public static (string? Text, bool HasNew) Progress(LibraryEntry entry)
    {
        var anime = entry.Anime;
        var available = anime.Status == "released" ? Math.Max(anime.Episodes, anime.EpisodesAired) : anime.EpisodesAired;
        if (available <= 0) return (null, false);
        var following = entry.Status is "watching" or "rewatching";
        return ($"{entry.Episodes} / {Math.Max(entry.Episodes, available)}", following && entry.Episodes < available);
    }
}
