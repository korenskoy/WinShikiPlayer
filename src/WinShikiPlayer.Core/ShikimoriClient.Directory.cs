namespace WinShikiPlayer.Core;

public sealed record DirectoryItem(int Id, string? Name, string? Russian, string? Kind = null, string? Url = null)
{
    public Uri? PublicWorkUri(string host, bool fallbackIsRanobe = false)
    {
        if (Id <= 0) return null;
        var kind = Kind?.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_');
        var branch = kind is "novel" or "light_novel" || (kind is null && fallbackIsRanobe) ? "/ranobe/" : "/mangas/";
        var key = Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (Url?.StartsWith(branch, StringComparison.Ordinal) == true)
        {
            var candidate = Url[branch.Length..].Split('-', 2)[0];
            var i = 0;
            while (i < candidate.Length && char.IsAsciiLetterLower(candidate[i])) i++;
            if (candidate[i..] == key) key = candidate;
        }
        return new Uri(new Uri(host), branch + key);
    }

    public string Label => !string.IsNullOrWhiteSpace(Russian) ? Russian : Name ?? $"#{Id}";
}
public sealed record AnimeCredit(DirectoryItem? Character, DirectoryItem? Person, List<string>? Roles, List<string>? RolesRussian);
public sealed record VoiceCredit(List<DirectoryItem>? Characters, List<Anime>? Animes);
public sealed record StaffCredit(Anime? Anime, DirectoryItem? Manga, string? Role);
public sealed record DirectoryDetail(int Id, string? Name, string? Russian, string? Description,
    List<DirectoryItem>? Seyu, List<Anime>? Animes, List<DirectoryItem>? Mangas,
    List<VoiceCredit>? Roles, List<StaffCredit>? Works);

public sealed partial class ShikimoriClient
{
    public Task<List<DirectoryItem>> SearchDirectoryAsync(string type, string text, CancellationToken ct = default)
    {
        var path = type switch
        {
            "characters" or "people" => $"api/{type}/search?",
            "mangas" or "ranobe" => $"api/{type}?limit=50&censored=true&",
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };
        return SendAsync<List<DirectoryItem>>(path + "search=" + Uri.EscapeDataString(text.Trim()), ct: ct);
    }

    public Task<DirectoryDetail> DirectoryDetailAsync(string type, int id, CancellationToken ct = default) =>
        type is "characters" or "people" ? SendAsync<DirectoryDetail>($"api/{type}/{id}", ct: ct)
            : throw new ArgumentOutOfRangeException(nameof(type));

    public Task<List<AnimeCredit>> RolesAsync(int id, CancellationToken ct = default) =>
        SendAsync<List<AnimeCredit>>($"api/animes/{id}/roles", ct: ct);
}
