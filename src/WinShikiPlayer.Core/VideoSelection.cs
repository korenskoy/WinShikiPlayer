namespace WinShikiPlayer.Core;

public static class VideoSelection
{
    public const double WatchedThreshold = 0.85;
    public static bool ShouldSync(string mode, bool listed, bool manual) =>
        manual || mode == "addWhileWatching" || mode == "listedOnly" && listed;

    public static int Contiguous(int watched, IEnumerable<int> pending)
    {
        foreach (var episode in pending.Distinct().Order())
        {
            if (episode <= watched) continue;
            if (episode != watched + 1) break;
            watched = episode;
        }
        return watched;
    }

    public static string Key(VideoTranslation item) =>
        string.Join("|", item.Author.Trim(), item.Kind, item.Language).ToLowerInvariant();

    public static VideoTranslation? Match(IEnumerable<VideoTranslation> items, string source, WatchEntry entry)
    {
        if (entry.Source != source) return null;
        var candidates = items.Where(x => source != "shikicinema" || string.IsNullOrEmpty(entry.Host)
            || string.Equals(x.Host, entry.Host, StringComparison.OrdinalIgnoreCase)).ToList();
        return candidates.FirstOrDefault(x => x.Id == entry.TranslationId)
            ?? candidates.FirstOrDefault(x => Key(x) == entry.TranslationKey);
    }
}

public sealed record PendingEpisodes(int? RateId, int Watched, HashSet<int> Episodes)
{
    public PendingEpisodes Reconcile(UserRate? rate, bool mutation = false, bool explicitReset = false)
    {
        var watched = rate?.Episodes ?? 0;
        var reset = RateId.HasValue && RateId != rate?.Id || watched < Watched ||
            mutation && rate is null || explicitReset && watched == 0;
        return new(rate?.Id, watched, reset ? [] : Episodes.Where(x => x > watched).ToHashSet());
    }
}

public readonly record struct DownloadSelection(int AnimeId, int Season, int Episode, int TranslationId, int Height, long Revision);

public readonly record struct FavouriteRequest(int AnimeId, int UserId)
{
    public bool IsCurrent(int? animeId, int? userId, CancellationToken navigation) =>
        !navigation.IsCancellationRequested && AnimeId == animeId && UserId == userId;
}
