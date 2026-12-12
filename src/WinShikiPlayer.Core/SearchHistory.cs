namespace WinShikiPlayer.Core;

public sealed class SearchHistory(LocalStore store)
{
    private List<string> _queries = [];

    public async Task LoadAsync()
    {
        var saved = await store.ReadAsync<List<string>>("search-history") ?? [];
        _queries = saved.Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToList();
    }

    public List<string> Matches(string input)
    {
        var text = input.Trim();
        return _queries.Where(x => x.Contains(text, StringComparison.OrdinalIgnoreCase)
            && !x.Equals(text, StringComparison.OrdinalIgnoreCase)).Take(6).ToList();
    }

    public Task RecordAsync(string input)
    {
        var text = input.Trim();
        if (text.Length == 0) return Task.CompletedTask;
        _queries = _queries.Prepend(text).Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToList();
        return store.WriteAsync("search-history", _queries);
    }

    public Task RemoveAsync(string? query)
    {
        _queries = _queries.Where(x => query is not null && !x.Equals(query, StringComparison.OrdinalIgnoreCase)).ToList();
        return store.WriteAsync("search-history", _queries);
    }
}
