namespace WinShikiPlayer.Core;

public sealed record EpisodeTopic(int Id, int LinkedId, string? LinkedType, string? Event, int? Episode)
{
    public bool Matches(int animeId, int number) => animeId > 0 && number > 0 && Id > 0 && LinkedId == animeId &&
        LinkedType == "Anime" && Event == "episode" && Episode == number;
}
public sealed record AnimeLink(string? Kind, string? Url);
public sealed record FranchiseNode(int Id, string? Name, string? Russian, int? Year);
public sealed record FranchiseEdge(int SourceId, int TargetId, string? Relation);
public sealed record Franchise(int CurrentId, List<FranchiseNode>? Nodes, List<FranchiseEdge>? Links)
{
    public List<FranchiseNode> MainLine(int animeId)
    {
        if (animeId <= 0 || animeId != CurrentId || Nodes is null || Links is null) return [];
        var nodes = Nodes.DistinctBy(x => x.Id).ToDictionary(x => x.Id);
        if (!nodes.TryGetValue(animeId, out var current)) return [];
        var edges = Links.Where(x => x.Relation is "sequel" or "prequel")
            .Select(x => x.Relation == "sequel" ? (x.SourceId, x.TargetId) : (x.TargetId, x.SourceId)).Distinct().ToList();
        var seen = new HashSet<int> { animeId };
        var line = new List<FranchiseNode> { current };
        foreach (var forward in new[] { true, false })
        {
            var id = animeId;
            while (true)
            {
                var adjacent = edges.Where(x => (forward ? x.Item1 : x.Item2) == id).ToList();
                if (adjacent.Count == 0) break;
                if (adjacent.Count > 1) return [];
                id = forward ? adjacent[0].Item2 : adjacent[0].Item1;
                if (edges.Count(x => (forward ? x.Item2 : x.Item1) == id) != 1 ||
                    !seen.Add(id) || !nodes.TryGetValue(id, out var node)) return [];
                if (forward) line.Add(node); else line.Insert(0, node);
            }
        }
        return line;
    }
}

public sealed partial class ShikimoriClient
{
    public async Task<int?> EpisodeTopicAsync(int animeId, int episode, CancellationToken ct = default)
    {
        var rows = await SendAsync<List<EpisodeTopic>>($"api/animes/{animeId}/topics?episode={episode}", ct: ct);
        return rows.FirstOrDefault(x => x.Matches(animeId, episode))?.Id;
    }
    public Task<List<AnimeLink>> ExternalLinksAsync(int id, CancellationToken ct) =>
        SendAsync<List<AnimeLink>>($"api/animes/{id}/external_links", ct: ct);
    public Task<Franchise> FranchiseAsync(int id, CancellationToken ct) =>
        SendAsync<Franchise>($"api/animes/{id}/franchise", ct: ct);
}
