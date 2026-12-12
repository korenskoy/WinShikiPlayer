using System.Collections.ObjectModel;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinShikiPlayer.Core;

namespace WinShikiPlayer;

public sealed partial class MainWindow
{
    private readonly Dictionary<int, string> _listStatuses = [];
    private readonly List<ObservableCollection<AnimeCard>> _calendarDays = [];
    private readonly List<Anime> _browseItems = [];
    private CatalogFilters _pageFilters = new();
    private int? _statusUser;
    private long _statusRevision;
    private bool _pageFailed;
    private bool HasFilters => _section is "catalog" or "library" or "search" or "releases";
    private bool IsOngoings => _section is "calendar" or "releases";
    private bool HasViewOptions => _section is "catalog" or "library" or "search";
    private string CurrentView => _section == "search" ? _services.Settings.SearchView : _services.Settings.CatalogView;
    private static CatalogFilters DefaultFilters(string section) => new() { Order = section == "releases" ? "ranked" : "popularity" };

    private async Task OpenSectionAsync(string tag)
    {
        if (tag == "ongoings") tag = _services.Settings.ShowReleases ? "releases" : "calendar";
        if (tag == "search" && _section == "search" && BrowseView.Visibility == Visibility.Visible)
        {
            if (AppWindow.IsVisible) SearchBox.Focus(FocusState.Keyboard);
            return;
        }
        _section = tag;
        _query = tag == "search" ? SearchBox.Text.Trim() : null;
        if (IsOngoings && _services.Settings.ShowReleases != (tag == "releases"))
        {
            _services.Settings.ShowReleases = tag == "releases";
            await Task.WhenAll(LoadSectionAsync(), _services.Store.WriteAsync("settings", _services.Settings));
            return;
        }
        await LoadSectionAsync(focusSearch: tag == "search");
    }

    private void ConfigureSectionHeader()
    {
        SearchControls.Visibility = _section == "search" ? Visibility.Visible : Visibility.Collapsed;
        OngoingTabs.Visibility = IsOngoings ? Visibility.Visible : Visibility.Collapsed;
        if (IsOngoings)
        {
            foreach (var tab in new[] { CalendarTab, ReleasesTab })
            {
                var active = Equals(tab.Tag, _section);
                tab.Foreground = Resource<Brush>(active ? "TextBrush" : "MutedBrush");
                tab.BorderBrush = active ? Resource<Brush>("AccentBrush") : new SolidColorBrush(Colors.Transparent);
            }
        }
        if (_section == "search") SetSearchText(_query ?? "");
        else
        {
            RecentPanel.Visibility = SearchSuggestions.Visibility = Visibility.Collapsed;
            _searchFiltersOpen = false;
        }
    }

    private void SetListStatuses(int? userId, IEnumerable<(int Id, string Status)> entries)
    {
        _listStatuses.Clear();
        foreach (var (id, status) in entries) _listStatuses[id] = status;
        _statusUser = userId;
        _statusRevision++;
    }

    private async Task<bool> EnsureListStatusesAsync(CancellationToken ct, bool refresh)
    {
        if (!_services.Auth.IsSignedIn)
        {
            SetListStatuses(null, []);
            return true;
        }
        var user = await CurrentUserAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (_statusUser == user.Id && !refresh) return true;
        var revision = _statusRevision;
        try
        {
            var rates = await _services.Cache.GetAsync(_services.CacheKey("statuses:" + user.Id),
                () => _services.Shikimori.AnimeRatesAsync(user.Id, ct), TimeSpan.FromMinutes(15), refresh);
            ct.ThrowIfCancellationRequested();
            if (revision == _statusRevision) SetListStatuses(user.Id, rates.Select(x => (x.TargetId, x.Status)));
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or ApiException && (_section == "calendar" || !_filters.ExcludeMyList))
        {
            return false;
        }
    }

    private AnimeCard BrowseCard(Anime anime) => Card(anime) with
    {
        ListStatus = _listStatuses.GetValueOrDefault(anime.Id),
        EpisodeBadge = _section == "releases" ? PosterEpisodes.Release(anime) : null,
        IsRelease = _section == "releases"
    };

    private bool IncludedInBrowse(int id) => !_pageFilters.ExcludeMyList || !_listStatuses.ContainsKey(id);

    private async Task<(List<AnimeCard> Cards, int Page, bool HasMore)> LoadBrowsePageAsync(int page, bool refresh, CancellationToken ct)
    {
        var filters = _pageFilters;
        var section = _section;
        var seen = _browseItems.Select(x => x.Id).ToHashSet();
        var batch = new List<Anime>();
        bool hasMore;
        do
        {
            var query = filters.BrowseQuery(section, page);
            var items = await _services.Cache.GetAsync(_services.CacheKey("catalog:" + ShikimoriClient.Query(query)),
                async () => await _services.Shikimori.EnrichPostersAsync(await _services.Shikimori.CatalogAsync(query, ct), ct),
                TimeSpan.FromMinutes(10), refresh);
            ct.ThrowIfCancellationRequested();
            batch.AddRange(items.Where(item => seen.Add(item.Id)));
            hasMore = items.Count == CatalogFilters.PageSize && page < CatalogFilters.MaxPages;
            if (!hasMore || (filters.ExcludeMyList ? batch.Count(x => IncludedInBrowse(x.Id)) >= 10 : batch.Count > 0)) break;
            page++;
        } while (true);
        _browseItems.AddRange(batch);
        return (batch.Where(x => IncludedInBrowse(x.Id)).Select(BrowseCard).ToList(), page, hasMore);
    }

    private void UpdatePosterStatus(Anime anime)
    {
        _statusRevision++;
        if (anime.UserRate is { } rate) _listStatuses[anime.Id] = rate.Status;
        else _listStatuses.Remove(anime.Id);
        if (_browseEntry?.Section == "calendar")
        {
            foreach (var day in _calendarDays)
            {
                for (var i = 0; i < day.Count; i++)
                    if (day[i].Anime.Id == anime.Id) day[i] = day[i] with { ListStatus = anime.UserRate?.Status };
            }
        }
        if (_browseEntry?.Section is not ("search" or "catalog" or "releases")) return;
        var old = _cards.FirstOrDefault(x => x.Anime.Id == anime.Id);
        var include = IncludedInBrowse(anime.Id) && (_pageFilters.MyList.Count == 0 ||
            _pageFilters.MyList.Contains(anime.UserRate?.Status ?? ""));
        if (old is not null)
        {
            if (include) _cards[_cards.IndexOf(old)] = old with { ListStatus = anime.UserRate?.Status };
            else _cards.Remove(old);
        }
        else if (include)
        {
            var position = _browseItems.FindIndex(x => x.Id == anime.Id);
            if (position < 0) return;
            var visible = _cards.Select(x => x.Anime.Id).ToHashSet();
            var index = _browseItems.Take(position).Count(x => visible.Contains(x.Id));
            _cards.Insert(_pageFilters.Ascending ? _cards.Count - index : index, BrowseCard(_browseItems[position]));
        }
        if (_cards.Count == 0) ShowEmpty("Ничего не найдено", "Попробуйте изменить фильтры.");
        else EmptyState.Visibility = Visibility.Collapsed;
        if (_browseEntry.Section == "releases") PageTitle.Text = $"Релизы · {_cards.Count}";
        if (_browseEntry.Section == "catalog") PageTitle.Text = $"Весь каталог · {_cards.Count}";
        _browseStatus = $"WinShikiPlayer · {_cards.Count} записей";
    }

    private async void Browse_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (e.IsIntermediate || _loading || _pageFailed || _section is not ("search" or "catalog" or "releases")
            || BrowseView.Visibility != Visibility.Visible || LoadMore.Visibility != Visibility.Visible
            || BrowseScroll.VerticalOffset <= 0 || BrowseScroll.ScrollableHeight - BrowseScroll.VerticalOffset > 320) return;
        await RunAsync(() => LoadSectionAsync(more: true));
    }
}
