using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using WinShikiPlayer.Controls;
using WinShikiPlayer.Core;

namespace WinShikiPlayer;

public sealed partial class MainWindow
{
    private Func<Task>? _firstDirectoryAction;
    private bool DirectorySearch => _section == "search" && SelectedTag(SearchType) is "mangas" or "ranobe" or "characters" or "people";

    private async void SearchType_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (!_ready || _section != "search" || _restoringNavigation) return;
        SearchBox.PlaceholderText = DirectorySearch ? "Имя или название…" : "Найти аниме…";
        AutomationProperties.SetName(SearchBox, SearchBox.PlaceholderText);
        await RunAsync(() => LoadSectionAsync(focusSearch: true));
    }

    private Button ActionButton(string label, Func<Task> click)
    {
        var button = new Button { Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
            MaxWidth = 340, Style = Resource<Style>("ChipButton") };
        button.Click += async (_, _) => await RunAsync(click);
        return button;
    }

    private Button ServiceLink(string label, string path) => ActionButton(label, () =>
    {
        OpenBrowser(new Uri(new Uri(_services.Settings.ShikimoriHost), "/" + path));
        return Task.CompletedTask;
    });

    private async Task SearchDirectoryAsync(CancellationToken ct)
    {
        var text = _query ?? "";
        var type = SelectedTag(SearchType)!;
        SearchSuggestions.Children.Clear();
        SearchSuggestions.Visibility = Visibility.Visible;
        if (text.Length == 0) return;
        var items = await _services.Shikimori.SearchDirectoryAsync(type, text, ct);
        ct.ThrowIfCancellationRequested();
        foreach (var item in items.Where(x => x.Id > 0).DistinctBy(x => x.Id))
        {
            Button? result = null;
            bool IsCurrent() => DirectorySearch && SelectedTag(SearchType) == type && _query == text &&
                BrowseView.Visibility == Visibility.Visible && SearchSuggestions.Children.Contains(result!);
            async Task OpenAsync()
            {
                if (!IsCurrent()) return;
                await _recentSearches.RecordAsync(text);
                if (!IsCurrent()) return;
                if (type is "characters" or "people") await ShowEntityAsync(type, item.Id);
                else if (item.PublicWorkUri(_services.Settings.ShikimoriHost, type == "ranobe") is { } uri) OpenBrowser(uri);
            }
            result = ActionButton(item.Label, OpenAsync);
            SearchSuggestions.Children.Add(result);
            _firstDirectoryAction ??= OpenAsync;
        }
        if (items.Count == 0) ShowEmpty("Ничего не найдено", "Попробуйте изменить запрос.");
        PageTitle.Text = $"Поиск · {items.Count}";
        StatusText.Text = $"Найдено записей · {items.Count}";
    }

    private void AddPeople(string title, string type, IEnumerable<DirectoryItem> items)
    {
        var panel = new FlowPanel { Spacing = 8 };
        foreach (var item in items.DistinctBy(x => x.Id))
            panel.Children.Add(ActionButton(item.Label, () => ShowEntityAsync(type, item.Id)));
        if (panel.Children.Count == 0) return;
        FeatureContent.Children.Add(Heading(title));
        FeatureContent.Children.Add(panel);
    }

    private Task ShowRolesAsync(int id) => ShowEntityAsync("roles", id);

    private async Task ShowEntityAsync(string type, int id)
    {
        _loadCts?.Cancel();
        _loadCts = new();
        var ct = _loadCts.Token;
        if (type == "roles")
        {
            var credits = await _services.Shikimori.RolesAsync(id, ct);
            ct.ThrowIfCancellationRequested();
            await RecordNavigationAsync(new(_section, Entity: type, EntityId: id));
            ct.ThrowIfCancellationRequested();
            BeginFeature("Персонажи и команда");
            foreach (var group in credits.GroupBy(x => string.Join(", ", x.RolesRussian ?? x.Roles ?? [])))
            {
                AddPeople(group.Key, "characters", group.Select(x => x.Character).OfType<DirectoryItem>());
                AddPeople(group.Key, "people", group.Select(x => x.Person).OfType<DirectoryItem>());
            }
            if (credits.Count == 0) FeatureContent.Children.Add(new TextBlock { Text = "Нет сведений о ролях" });
            return;
        }
        var detail = await _services.Shikimori.DirectoryDetailAsync(type, id, ct);
        ct.ThrowIfCancellationRequested();
        await RecordNavigationAsync(new(_section, Entity: type, EntityId: id));
        ct.ThrowIfCancellationRequested();
        BeginFeature(string.IsNullOrWhiteSpace(detail.Russian) ? detail.Name ?? $"#{id}" : detail.Russian);
        FeatureContent.Children.Add(ServiceLink("Открыть на Shikimori", $"{type}/{id}"));
        if (!string.IsNullOrWhiteSpace(detail.Description)) FeatureContent.Children.Add(FormattedText(detail.Description));
        AddPeople("Актёры озвучки", "people", detail.Seyu ?? []);
        foreach (var role in detail.Roles ?? [])
            AddPeople(string.Join(", ", (role.Animes ?? []).Select(x => x.Title)), "characters", role.Characters ?? []);
        foreach (var work in detail.Works ?? [])
            if (work.Anime is { } anime) FeatureContent.Children.Add(ActionButton($"{anime.Title} · {work.Role}", () => ShowDetailAsync(anime)));
        foreach (var manga in (detail.Mangas ?? []).Concat((detail.Works ?? []).Select(x => x.Manga).OfType<DirectoryItem>()).DistinctBy(x => x.Id))
            if (manga.PublicWorkUri(_services.Settings.ShikimoriHost) is { } uri)
                FeatureContent.Children.Add(ActionButton(manga.Label, () => { OpenBrowser(uri); return Task.CompletedTask; }));
        var animes = (detail.Animes ?? []).Concat((detail.Roles ?? []).SelectMany(x => x.Animes ?? [])).DistinctBy(x => x.Id);
        await AddAnimeSectionAsync(FeatureContent, "Аниме", animes, ct);
    }

    private SearchHistory _recentSearches = null!;
    private CancellationTokenSource? _searchDelay;
    private bool _searchFiltersOpen;
    private int _recentIndex = -1;
    private List<string> _matches = [];
    private List<NamedItem> _searchGenres = [];
    private List<AnimeStudio> _searchStudios = [];

    private async void Search_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_ready || _dialogOpen) return;
        args.Handled = true;
        await RunAsync(() => OpenSectionAsync("search"));
    }

    private void SetSearchText(string value)
    {
        if (SearchBox.Text == value) return;
        SearchBox.Text = value;
        SearchBox.SelectionStart = value.Length;
    }

    private async void Search_Changed(object sender, TextChangedEventArgs args)
    {
        if (!_ready || _section != "search" || BrowseView.Visibility != Visibility.Visible) return;
        var text = SearchBox.Text.Trim();
        if (text == (_query ?? "")) return;
        _query = text;
        _searchDelay?.Cancel();
        _searchDelay = new();
        var ct = _searchDelay.Token;
        _loadCts?.Cancel();
        _filterChange?.Cancel();
        _cards.Clear();
        _browseItems.Clear();
        _loading = true;
        LoadMore.Visibility = EmptyState.Visibility = Visibility.Collapsed;
        Loading.Visibility = Visibility.Visible;
        Loading.IsActive = true;
        UpdateFilterPanel();
        ShowRecentSearches();
        RenderSearchSuggestions();
        await RunAsync(async () =>
        {
            await Task.Delay(300, ct);
            if (_section != "search" || BrowseView.Visibility != Visibility.Visible) return;
            await LoadSectionAsync();
        });
    }

    private void Search_FocusChanged(object sender, RoutedEventArgs args)
    {
        if (_ready) ShowRecentSearches();
    }

    private void ShowRecentSearches()
    {
        _recentIndex = -1;
        RecentRows.Children.Clear();
        _matches = _recentSearches.Matches(SearchBox.Text);
        var visible = _section == "search" && SearchBox.FocusState != FocusState.Unfocused && _matches.Count > 0;
        RecentPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;
        foreach (var query in _matches)
        {
            var row = new Grid { CornerRadius = new(6) };
            row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var content = new Grid { ColumnSpacing = 10 };
            content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            content.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            content.Children.Add(new FontIcon { Glyph = "\uE81C", FontSize = 12 });
            var label = new TextBlock { Text = query, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(label, 1);
            content.Children.Add(label);
            var pick = new Button { Content = content, Style = Resource<Style>("NavButton"), AllowFocusOnInteraction = false,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            pick.Click += (_, _) => PickRecent(query);
            var remove = new Button { Content = new FontIcon { Glyph = "\uE711", FontSize = 10 },
                Style = Resource<Style>("IconButton"), AllowFocusOnInteraction = false };
            AutomationProperties.SetName(remove, $"Удалить запрос «{query}»");
            remove.Click += async (_, _) => await RunAsync(() => RemoveRecentAsync(query));
            Grid.SetColumn(remove, 1);
            row.Children.Add(pick);
            row.Children.Add(remove);
            RecentRows.Children.Add(row);
        }
    }

    private void PickRecent(string query)
    {
        SetSearchText(query);
        RecentPanel.Visibility = Visibility.Collapsed;
    }

    private async Task RemoveRecentAsync(string? query)
    {
        await _recentSearches.RemoveAsync(query);
        ShowRecentSearches();
    }
    private async void ClearRecent_Click(object sender, RoutedEventArgs args) =>
        await RunAsync(() => RemoveRecentAsync(null));

    private async void Search_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        var open = RecentPanel.Visibility == Visibility.Visible;
        if (open && args.Key is VirtualKey.Up or VirtualKey.Down)
        {
            args.Handled = true;
            _recentIndex = args.Key == VirtualKey.Down ? Math.Min(_matches.Count - 1, _recentIndex + 1)
                : _recentIndex < 0 ? _matches.Count - 1 : Math.Max(0, _recentIndex - 1);
            for (var i = 0; i < RecentRows.Children.Count; i++)
                ((Grid)RecentRows.Children[i]).Background = i == _recentIndex ? Resource<Brush>("RaisedBrush") : null;
        }
        else if (args.Key == VirtualKey.Enter)
        {
            args.Handled = true;
            if (open && _recentIndex >= 0) PickRecent(_matches[_recentIndex]);
            else if (!_loading && DirectorySearch && _firstDirectoryAction is { } openFirst) await RunAsync(openFirst);
            else if (!_loading && !DirectorySearch && _cards.Count > 0) await RunAsync(() => OpenCardAsync(_cards[0]));
        }
        else if (args.Key == VirtualKey.Escape)
        {
            args.Handled = true;
            if (SearchBox.Text.Length > 0) SetSearchText("");
            else RecentPanel.Visibility = Visibility.Collapsed;
        }
    }

    private async Task OpenCardAsync(AnimeCard card)
    {
        if (_section == "search" && BrowseView.Visibility == Visibility.Visible)
        {
            if (!_cards.Contains(card)) return;
            RecentPanel.Visibility = Visibility.Collapsed;
            if (!string.IsNullOrWhiteSpace(_query)) await _recentSearches.RecordAsync(_query);
            if (_section != "search" || !_cards.Contains(card)) return;
        }
        await ShowDetailAsync(card.Anime);
    }

    private void SearchFilters_Click(object sender, RoutedEventArgs args)
    {
        _searchFiltersOpen = !_searchFiltersOpen;
        UpdateFilterPanel();
    }

    private void UpdateFilterPanel()
    {
        var searching = !DirectorySearch && _section == "search";
        if (!searching) _searchFiltersOpen = false;
        SearchFilters.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
        SearchFilters.Background = Resource<Brush>(_searchFiltersOpen ? "RaisedBrush" : "SurfaceBrush");
        FilterPanel.Visibility = HasFilters && (_section != "search" || _searchFiltersOpen) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderSearchSuggestions()
    {
        SearchSuggestions.Children.Clear();
        if (DirectorySearch) return;
        var text = _query ?? "";
        var onlyFilters = text.Length == 0 && _filters.HasSearchCriteria;
        if (onlyFilters)
            SearchSuggestions.Children.Add(new TextBlock { Text = "Результаты по фильтрам без названия", Foreground = Resource<Brush>("MutedBrush") });
        else
        {
            bool Matches(string? name) => name?.Contains(text, StringComparison.OrdinalIgnoreCase) == true;
            AddSuggestions("Жанры", "genre", _searchGenres.Where(x => Matches(x.Name) || Matches(x.Russian))
                .Select(x => (x.Id, x.Russian ?? x.Name)));
            AddSuggestions("Студии", "studio", _searchStudios.Where(x => Matches(x.Name)).Select(x => (x.Id, x.Name)));
        }
        SearchSuggestions.Visibility = SearchSuggestions.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddSuggestions(string title, string key, IEnumerable<(int Id, string Name)> matches)
    {
        var chips = new FlowPanel { Spacing = 6 };
        foreach (var (id, name) in matches.Take(8))
        {
            var chip = new Button { Content = name, Style = Resource<Style>("ChipButton") };
            chip.Click += async (_, _) => await RunAsync(async () =>
            {
                if (_section != "search" || _filtersScope != "search") return;
                _searchDelay?.Cancel();
                _filterChange?.Cancel();
                _loadCts?.Cancel();
                if (key == "studio")
                {
                    _selectedStudios.Add(id);
                    RenderStudioOptions();
                }
                else
                {
                    var box = _facets[key].First(x => Equals(x.Tag, id.ToString()));
                    _buildingFilters = true;
                    try { box.IsChecked = true; }
                    finally { _buildingFilters = false; }
                }
                _query = "";
                SetSearchText("");
                await SaveFiltersAsync();
                if (_section == "search" && _query == "") await LoadSectionAsync();
            });
            chips.Children.Add(chip);
        }
        if (chips.Children.Count == 0) return;
        var section = new StackPanel { Spacing = 6 };
        section.Children.Add(new TextBlock { Text = title.ToUpperInvariant(), Style = Resource<Style>("SectionLabel") });
        section.Children.Add(chips);
        SearchSuggestions.Children.Add(section);
    }
}
