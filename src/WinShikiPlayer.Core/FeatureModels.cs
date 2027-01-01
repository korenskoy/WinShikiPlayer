using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinShikiPlayer.Core;

public sealed record AnimeScreenshot(string? Original, string? Preview);
public sealed record AnimeVideo(int Id, string? Url, string? PlayerUrl, string? ImageUrl, string? Name, string? Kind);
public sealed record RelatedAnime(string? Relation, string? RelationRussian, Anime? Anime, DirectoryItem? Manga = null);
public sealed record AnimeStudio(int Id, string Name);
public sealed record HistoryEvent(int Id, DateTimeOffset? CreatedAt, string? Description, Anime? Target);
public sealed record FriendActivity(User User, HistoryEvent Event);
public sealed record TopicComment(int Id, string? Body, string? HtmlBody, User? User, DateTimeOffset? CreatedAt);
public sealed record StatBucket(string? Name, int? Size, int? Value, string? GroupedId)
{
    [JsonIgnore] public int Count => Size ?? Value ?? 0;
}
public sealed record StatGroup(List<StatBucket>? Anime);
public sealed record ProfileStats(StatGroup? Statuses, StatGroup? Scores, StatGroup? Types);
public sealed record UserProfile(int Id, string Nickname, string? Avatar, string? Name, string? Website,
    List<string>? CommonInfo, ProfileStats? Stats, string? Url = null)
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "about", "animes", "api", "characters", "clubs", "collections", "critiques", "dmca",
        "favorites", "favourites", "favicon.ico", "forum", "friends", "history", "ignores",
        "login", "logout", "mangas", "messages", "notifications", "oauth", "people", "privacy",
        "profile", "profiles", "ranobe", "register", "reviews", "robots.txt", "search", "settings",
        "sign_in", "sign_up", "signup", "support", "terms", "topics", "user", "users"
    };

    private static bool IsMirror(string origin)
    {
        if (origin.EndsWith(":443", StringComparison.Ordinal)) origin = origin[..^4];
        return origin.ToLowerInvariant() is "https://shikimori.io" or "https://shikimori.one"
            or "https://shikimori.me" or "https://shikimori.org";
    }

    public Uri? FriendshipUri(string host, int requestedId, int? currentUserId)
    {
        var path = Url?.Trim();
        if (Id <= 0 || Id != requestedId || Id == currentUserId || string.IsNullOrEmpty(path)) return null;
        if (host.EndsWith('/')) host = host[..^1];
        if (!IsMirror(host)) return null;
        // Inspect the original path before Uri can collapse dot segments.
        if (path.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var slash = path.IndexOf('/', "https://".Length);
            if (slash < 0 || !IsMirror(path[..slash])) return null;
            path = path[slash..];
        }
        if (!path.StartsWith('/') || path.Length == 1) return null;
        for (var i = 1; i < path.Length; i++)
            if (path[i] == '%' && !Uri.IsHexEncoding(path, i)) return null;
        var name = Uri.UnescapeDataString(path[1..].Replace('+', ' '));
        if (!name.Equals(Nickname, StringComparison.OrdinalIgnoreCase) || name != name.Trim() ||
            name is "." or ".." || name.IndexOfAny(['/', '\\', '?', '#']) >= 0 ||
            name.Any(char.IsControl) || Reserved.Contains(name)) return null;
        return new Uri(host + "/" + Uri.EscapeDataString(name).Replace("%20", "+"));
    }
}
public sealed record FavouriteAnime(int Id, string? Name, string? Russian, string? Image, string? Url)
{
    public Anime ToAnime() => new() { Id = Id, Name = Name ?? "", Russian = Russian, Image = new(Image, Image), Url = Url };
}
public sealed record UserFavourites(List<FavouriteAnime>? Animes, List<DirectoryItem>? Characters = null,
    List<DirectoryItem>? People = null, List<DirectoryItem>? Seyu = null, List<DirectoryItem>? Producers = null, List<DirectoryItem>? Mangakas = null);
public sealed record CommunityStat(string? Name, int Value);
public sealed record AnimeCommunity(List<CommunityStat>? Scores, List<CommunityStat>? Statuses);
public sealed record HomeSnapshot(List<Anime> Trending, List<Anime> NewEpisodes, List<Anime> Recommendations);
public sealed record NavigationEntry(string Section, int? AnimeId = null, int? TopicId = null, string? Search = null, string? Entity = null, int? EntityId = null);

public static class HistoryMerger
{
    public static List<AnimeCard> Merge(IEnumerable<WatchEntry> local, IEnumerable<HistoryEvent> remote, string host)
    {
        var items = local.Select(x => (x.UpdatedAt, new AnimeCard(x.Anime, host, x.Note)))
            .Concat(remote.Where(x => x.Target is not null).Select(x => (x.CreatedAt ?? DateTimeOffset.MinValue,
                new AnimeCard(x.Target!, host, TextFormatting.Plain(x.Description)))));
        return items.OrderByDescending(x => x.Item1).DistinctBy(x => x.Item2.Anime.Id).Select(x => x.Item2).ToList();
    }
}
