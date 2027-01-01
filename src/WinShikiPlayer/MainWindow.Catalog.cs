using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinShikiPlayer.Core;

namespace WinShikiPlayer;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, List<CheckBox>> _facets = [];
    private readonly HashSet<int> _selectedStudios = [];
    private TextBox _studioSearch = null!;
    private StackPanel _studioRows = null!;
    private CatalogFilters _filters = new();
    private string? _filtersScope;
    private bool _genreMigrationPending;
    private bool _buildingFilters;
    private TextBox _seasonFilter = null!;
    private NumberBox _scoreFilter = null!;
    private CheckBox _excludeCensored = null!, _licensed = null!, _ascending = null!;
    private CancellationTokenSource? _filterChange;
    private int _libraryCount;
    private List<LibraryEntry>? _libraryEntries;

    private AnimeCard LibraryCard(LibraryEntry entry)
    {
        var (progress, hasNew) = LibraryProgress(entry);
        var anime = entry.Anime with { UserRate = new(entry.Id, entry.Score, entry.Status, entry.Episodes) };
        return Card(anime, LibraryNote(entry)) with
        {
            ListStatus = entry.Status, EpisodeBadge = progress, HasNewEpisodes = hasNew
        };
    }

    private void UpdateLibraryRate(Anime anime)
    {
        if (_libraryEntries is null) return;
        var index = _libraryEntries.FindIndex(x => x.Anime.Id == anime.Id);
        if (anime.UserRate is { } rate)
        {
            // The detail endpoint returns REST IDs. Keep the GraphQL genres used by Matches.
            if (index >= 0) anime = anime with { Genres = _libraryEntries[index].Anime.Genres };
            else
            {
                var ids = new CatalogFilters { Genres = anime.Genres.Select(x => x.Id).ToList() }
                    .TryMigrateGenres(anime.Genres, _searchGenres)?.Genres ?? [];
                anime = anime with { Genres = _searchGenres.Where(x => ids.Contains(x.Id)).ToList() };
            }
            var item = new LibraryEntry(rate.Id, rate.Score, rate.Status, rate.Episodes, anime, DateTimeOffset.UtcNow);
            if (index >= 0) _libraryEntries[index] = item;
            else _libraryEntries.Add(item);
        }
        else if (index >= 0) _libraryEntries.RemoveAt(index);

        BuildLibraryTabs(_libraryEntries);
        var filtered = PinnedFirst((_filters with { Search = _query }).FilterLibrary(_libraryEntries, SelectedTag(LibraryStatus)));
        _libraryCount = filtered.Count;
        // Keep the current order until an explicit reload so a rate change cannot move the viewport.
        var visible = _cards.FirstOrDefault(x => x.Anime.Id == anime.Id);
        if (visible is not null)
        {
            var updated = filtered.FirstOrDefault(x => x.Anime.Id == anime.Id);
            if (updated is not null) _cards[_cards.IndexOf(visible)] = LibraryCard(updated);
            else _cards.Remove(visible);
        }
        var loaded = _cards.Select(x => x.Anime.Id).ToHashSet();
        foreach (var item in filtered.Where(x => !loaded.Contains(x.Anime.Id)).Take(_page * 60 - _cards.Count))
            _cards.Add(LibraryCard(item));
        LoadMore.Visibility = _cards.Count < _libraryCount ? Visibility.Visible : Visibility.Collapsed;
        PageTitle.Text = $"Мои списки · {_libraryCount}";
        _browseStatus = $"Показано {_cards.Count} из {_libraryCount} тайтлов";
        if (BrowseView.Visibility == Visibility.Visible) StatusText.Text = _browseStatus;
        if (_cards.Count == 0) ShowEmpty("Ничего не найдено", "Попробуйте изменить запрос или сбросить фильтры.");
        else EmptyState.Visibility = Visibility.Collapsed;
    }

    private async Task EnsureFiltersAsync(CancellationToken ct)
    {
        if (!HasFilters || _filtersScope == _section) return;
        var scope = _section;
        var filters = scope == "catalog" && _temporaryCatalog is not null ? _temporaryCatalog :
            await _services.Store.ReadAsync<CatalogFilters>("filters-" + scope) ?? DefaultFilters(scope);
        async Task<List<T>> ReferenceAsync<T>(string key, Func<Task<List<T>>> fetch)
        {
            try { return await _services.Cache.GetAsync(_services.CacheKey(key), fetch, TimeSpan.FromDays(7), cacheable: x => x.Count > 0); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or ApiException or InvalidOperationException or System.Text.Json.JsonException or TaskCanceledException)
            { return []; }
        }
        var genres = await ReferenceAsync("genres:graphql", () => _services.Shikimori.GenresAsync(ct));
        ct.ThrowIfCancellationRequested();
        var pending = false;
        if (scope == "catalog" && _temporaryCatalog is not null) filters = filters with { GenresV2 = true };
        if (!filters.GenresV2 && (filters.Genres.Count > 0 || filters.ExcludedGenres.Count > 0))
        {
            var legacy = genres.Count == 0 ? [] :
                await ReferenceAsync("genres:v2", () => _services.Shikimori.LegacyGenresAsync(ct));
            ct.ThrowIfCancellationRequested();
            var migrated = filters.TryMigrateGenres(legacy, genres);
            if (migrated is null)
            {
                pending = true;
                filters = filters with { Genres = [], ExcludedGenres = [] };
            }
            else
            {
                filters = migrated;
                await _services.Store.WriteAsync("filters-" + scope, filters);
                ct.ThrowIfCancellationRequested();
            }
        }
        var studios = await ReferenceAsync("studios", () => _services.Shikimori.StudiosAsync(ct));
        ct.ThrowIfCancellationRequested();
        _buildingFilters = true;
        try
        {
            _genreMigrationPending = pending;
            _filters = filters; _filtersScope = scope; FilterContent.Children.Clear(); _facets.Clear();
            _searchGenres = genres.Where(x => x.EntryType is null || x.EntryType.Equals("anime", StringComparison.OrdinalIgnoreCase)).ToList();
            if (_searchGenres.Count == 0) _searchGenres = genres;
            _searchStudios = studios;
            void Retry(string title)
            {
                FilterContent.Children.Add(ActionButton($"Повторить · {title}", async () =>
                {
                    _filtersScope = null;
                    await LoadSectionAsync();
                }));
            }
            if (pending)
            {
                FilterContent.Children.Add(new TextBlock { Text = "Старые жанры пока не сопоставлены. Изменения фильтров временные.", TextWrapping = TextWrapping.Wrap });
                Retry("перенос жанров");
            }
            else if (genres.Count == 0) Retry("жанры");
            if (studios.Count == 0) Retry("студии");
            _facets["genre"] = [];
            foreach (var group in _searchGenres.GroupBy(x => x.Kind?.ToLowerInvariant() switch
                     { "theme" => "Темы", "demographic" => "Аудитория", _ => "Жанры" }))
                Facet(group.Key, "genre", group.OrderBy(x => x.Russian ?? x.Name).Select(x => (x.Id.ToString(), x.Russian ?? x.Name)),
                    filters.Genres.Select(x => x.ToString()), expanded: false);
            var seasons = filters.Season.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var years = Enumerable.Range(DateTime.Now.Year - 6, 7).Reverse().Select(x => (x.ToString(), x.ToString())).ToArray();
            (string, string)[] eras = [("2023_2024", "2023–2024"), ("2018_2022", "2018–2022"), ("2010_2017", "2010–2017"), ("2000_2010", "2000–2010"), ("1990_1999", "1990-е годы"), ("1980_1989", "1980-е годы"), ("1900_1979", "Более старые")];
            Facet("Год", "year", years, seasons);
            Facet("Раньше", "era", eras, seasons);
            if (scope != "releases") Facet("Статус", "status", [("anons", "Анонсировано"), ("ongoing", "Сейчас выходит"), ("released", "Вышедшее")], filters.Statuses);
            Facet("Тип", "kind", [("tv", "TV Сериал"), ("movie", "Фильм"), ("ova", "OVA"), ("ona", "ONA"), ("special", "Спецвыпуск"), ("tv_13", "TV · до 13 серий"), ("tv_24", "TV · 14–24 серии"), ("tv_48", "TV · 25+ серий"), ("tv_special", "TV-спецвыпуск"), ("music", "Музыкальное"), ("pv", "Проморолик"), ("cm", "Реклама")], filters.Kinds);
            if (scope != "search")
            {
                var options = new[] { "watching", "planned", "completed", "on_hold", "dropped", "rewatching" }.Select(x => (x, StatusLabel(x)));
                if (scope is "catalog" or "releases") options = options.Prepend(("absent", "Нет в моём списке"));
                Facet("Мой список", "mylist", options, filters.ExcludeMyList ? ["absent"] : filters.MyList, expanded: false);
            }
            var advanced = new StackPanel { Spacing = 16 };
            _seasonFilter = new TextBox { Header = "Другие годы и сезоны", Text = string.Join(',', seasons.Except(years.Select(x => x.Item1)).Except(eras.Select(x => x.Item1))), PlaceholderText = "fall_2026, 2020_2024" };
            _seasonFilter.LostFocus += FilterValue_Changed; advanced.Children.Add(_seasonFilter);
            var start = new NumberBox { Header = "Год от", Minimum = 1900, Maximum = DateTime.Now.Year + 5, Value = DateTime.Now.Year };
            var end = new NumberBox { Header = "Год до", Minimum = 1900, Maximum = DateTime.Now.Year + 5, Value = DateTime.Now.Year };
            var season = new ComboBox { Header = "Сезон", SelectedIndex = -1 };
            foreach (var (tag, label) in new[] { ("", "Весь год"), ("winter", "Зима"), ("spring", "Весна"), ("summer", "Лето"), ("fall", "Осень") })
                season.Items.Add(new ComboBoxItem { Tag = tag, Content = label });
            season.SelectedIndex = 0;
            advanced.Children.Add(start);
            advanced.Children.Add(end);
            advanced.Children.Add(season);
            var applyPeriod = new Button { Content = "Задать период" };
            applyPeriod.Click += (_, _) =>
            {
                if (!double.IsFinite(start.Value) || !double.IsFinite(end.Value)) return;
                int first = (int)Math.Min(start.Value, end.Value), last = (int)Math.Max(start.Value, end.Value);
                var part = SelectedTag(season);
                _seasonFilter.Text = string.IsNullOrEmpty(part) ? (first == last ? first.ToString() : $"{first}_{last}")
                    : string.Join(',', Enumerable.Range(first, last - first + 1).Select(year => $"{part}_{year}"));
                _buildingFilters = true;
                try { foreach (var box in _facets["year"].Concat(_facets["era"])) box.IsChecked = false; }
                finally { _buildingFilters = false; }
                FilterValue_Changed(applyPeriod, new());
            };
            advanced.Children.Add(applyPeriod);
            var extras = scope is "search" or "releases" ? FilterContent : advanced;
            if (scope != "search")
            {
                Facet("Возрастной рейтинг", "rating", [("g", "G · все возрасты"), ("pg", "PG · дети"), ("pg_13", "PG-13 · 13+"), ("r", "R · 17+"), ("r_plus", "R+"), ("rx", "Rx")], filters.Ratings, extras, false);
                Facet("Длительность", "duration", [("S", "До 10 минут"), ("D", "10–30 минут"), ("F", "Больше 30 минут")], filters.Durations, extras, false);
            }
            if (scope is "catalog" or "releases") Facet("Первоисточник", "origin", new[] { "original", "manga", "web_manga", "four_koma_manga", "novel", "web_novel", "visual_novel", "light_novel", "game", "card_game", "music", "radio", "book", "picture_book", "mixed_media", "other", "unknown" }.Select(x => (x, x)), filters.Origins, extras, false);
            _selectedStudios.Clear();
            _selectedStudios.UnionWith(filters.Studios);
            _studioSearch = new TextBox { PlaceholderText = "Найти студию…" };
            _studioSearch.RegisterPropertyChangedCallback(TextBox.TextProperty, (_, _) => RenderStudioOptions());
            _studioRows = new StackPanel();
            var studioPanel = new StackPanel { Spacing = 6 };
            studioPanel.Children.Add(_studioSearch);
            studioPanel.Children.Add(_studioRows);
            extras.Children.Add(SidebarSection("Студии", studioPanel, false));
            RenderStudioOptions();
            _scoreFilter = new NumberBox { Header = "Минимальная оценка", Minimum = 0, Maximum = 10, Value = filters.MinimumScore, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
            _scoreFilter.LostFocus += FilterValue_Changed;
            _excludeCensored = new CheckBox { Content = "Исключить Rx", IsChecked = filters.ExcludeCensored, FontSize = 12 };
            _licensed = new CheckBox { Content = "Только лицензированное", IsChecked = filters.LicensedOnly, FontSize = 12 };
            _ascending = new CheckBox { Content = "Обратный порядок", IsChecked = filters.Ascending, FontSize = 12 };
            foreach (var box in new[] { _excludeCensored, _licensed, _ascending }) { box.Checked += FilterValue_Changed; box.Unchecked += FilterValue_Changed; }
            extras.Children.Add(_scoreFilter);
            if (scope != "search")
                foreach (var control in new UIElement[] { _excludeCensored, _licensed, _ascending }) advanced.Children.Add(control);
            FilterContent.Children.Add(SidebarSection("Дополнительно", advanced, false));
            var reset = new Button { Content = "Очистить всё", Style = Resource<Style>("NavButton"), FontSize = 11, Foreground = Resource<Brush>("MutedBrush"), Padding = new(0, 6, 0, 6) };
            reset.Click += ResetFilters_Click; FilterContent.Children.Add(reset);
            foreach (var option in SortOrder.Items.Cast<ComboBoxItem>())
            {
                var hidden = scope switch
                {
                    "releases" => option.Tag is not ("ranked" or "popularity" or "aired_on" or "episodes"),
                    "library" => option.Tag is "popularity" or "ranked_random",
                    _ => option.Tag is "rate_progress" or "rate_score" or "rate_updated"
                };
                option.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
            }
            var order = scope == "library" && filters.Order is "popularity" or "ranked_random" ? "rate_updated" : filters.Order;
            SortOrder.SelectedItem = SortOrder.Items.Cast<ComboBoxItem>().FirstOrDefault(x => Equals(x.Tag, order)) ?? SortOrder.Items[0];
            _filters = filters with { Order = order };
            ViewMode.SelectedItem = ViewMode.Items.Cast<ComboBoxItem>().FirstOrDefault(x => Equals(x.Tag, CurrentView)) ?? ViewMode.Items[0];
        }
        finally { _buildingFilters = false; }
        RefreshCatalogTools(); UpdateActiveFilters();
    }
    private UIElement SidebarSection(string title, UIElement body, bool expanded)
    {
        var stack = new StackPanel { Spacing = 10 };
        var header = new Grid(); header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.Children.Add(new TextBlock { Text = title.ToUpperInvariant(), Style = Resource<Style>("SectionLabel") });
        var arrow = new FontIcon { Glyph = expanded ? "\uE70D" : "\uE76C", FontSize = 9, Foreground = Resource<Brush>("MutedBrush") }; Grid.SetColumn(arrow, 1); header.Children.Add(arrow);
        var button = new Button { Content = header, Style = Resource<Style>("NavButton"), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new(0), MinHeight = 18 };
        body.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        button.Click += (_, _) => { var open = body.Visibility != Visibility.Visible; body.Visibility = open ? Visibility.Visible : Visibility.Collapsed; arrow.Glyph = open ? "\uE70D" : "\uE76C"; };
        stack.Children.Add(button); stack.Children.Add(body); return stack;
    }
    private void Facet(string title, string key, IEnumerable<(string Key, string Label)> options, IEnumerable<string> selected, StackPanel? parent = null, bool expanded = true)
    {
        var chosen = selected.ToHashSet(); var rows = new StackPanel { Spacing = 0 }; List<CheckBox> boxes = [];
        foreach (var item in options)
        {
            var box = new CheckBox { Content = item.Label, Tag = item.Key, IsChecked = chosen.Contains(item.Key), Style = Resource<Style>("FilterCheck") };
            box.Checked += FilterValue_Changed; box.Unchecked += FilterValue_Changed; boxes.Add(box); rows.Children.Add(box);
            if (key is "genre" or "kind")
            {
                var excluded = new CheckBox { Content = "Без · " + item.Label, Tag = "!" + item.Key, Style = Resource<Style>("FilterCheck"),
                    IsChecked = key == "kind" ? _filters.ExcludedKinds.Contains(item.Key) : _filters.ExcludedGenres.Contains(int.Parse(item.Key)) };
                void Uncheck(CheckBox other)
                {
                    var previous = _buildingFilters;
                    _buildingFilters = true;
                    try { other.IsChecked = false; } finally { _buildingFilters = previous; }
                }
                box.Checked -= FilterValue_Changed;
                box.Checked += (_, _) => Uncheck(excluded);
                box.Checked += FilterValue_Changed;
                excluded.Checked += (_, _) => Uncheck(box);
                excluded.Checked += FilterValue_Changed;
                excluded.Unchecked += FilterValue_Changed;
                boxes.Add(excluded);
                rows.Children.Add(excluded);
            }
        }
        if (key == "genre") _facets[key].AddRange(boxes);
        else _facets[key] = boxes;
        UIElement content = rows;
        if (boxes.Count > 16) content = new ScrollViewer { Content = rows, MaxHeight = 300, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        (parent ?? FilterContent).Children.Add(SidebarSection(title, content, expanded));
    }

    private void RenderStudioOptions()
    {
        _studioRows.Children.Clear();
        var term = _studioSearch.Text.Trim();
        var selected = _searchStudios.Where(x => _selectedStudios.Contains(x.Id));
        var matches = _searchStudios.Where(x => term.Length > 0 && !_selectedStudios.Contains(x.Id)
            && x.Name.Contains(term, StringComparison.OrdinalIgnoreCase)).Take(20);
        foreach (var studio in selected.Concat(matches))
        {
            var box = new CheckBox { Content = studio.Name, IsChecked = _selectedStudios.Contains(studio.Id), Style = Resource<Style>("FilterCheck") };
            box.Click += (_, _) =>
            {
                if (box.IsChecked == true) _selectedStudios.Add(studio.Id);
                else _selectedStudios.Remove(studio.Id);
                RenderStudioOptions();
                FilterValue_Changed(box, new());
            };
            _studioRows.Children.Add(box);
        }
        if (term.Length > 0 && _studioRows.Children.Count == 0)
            _studioRows.Children.Add(new TextBlock { Text = "Ничего не найдено", Foreground = Resource<Brush>("MutedBrush"), FontSize = 11 });
    }
    private List<string> FacetValues(string key) => _facets.TryGetValue(key, out var boxes) ? boxes.Where(x => x.IsChecked == true).Select(x => (string)x.Tag).ToList() : [];
    private async void FilterValue_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _buildingFilters || _filtersScope != _section) return;
        if (sender is CheckBox { IsChecked: true } selected && _facets.TryGetValue("mylist", out var statuses) && statuses.Contains(selected))
        {
            _buildingFilters = true;
            try
            {
                foreach (var box in statuses)
                    if (box != selected && (Equals(selected.Tag, "absent") || Equals(box.Tag, "absent"))) box.IsChecked = false;
            }
            finally { _buildingFilters = false; }
        }
        _filterChange?.Cancel(); _filterChange = new(); var ct = _filterChange.Token;
        _searchDelay?.Cancel();
        _loadCts?.Cancel();
        LoadMore.Visibility = Visibility.Collapsed;
        await RunAsync(async () =>
        {
            await SaveFiltersAsync();
            ct.ThrowIfCancellationRequested();
            UpdateActiveFilters();
            await Task.Delay(300, ct);
            if (BrowseView.Visibility == Visibility.Visible) await LoadSectionAsync();
        });
    }
    private async Task SaveFiltersAsync()
    {
        if (_filtersScope != _section) return;
        _filters = new()
        {
            GenresV2 = true,
            Kinds = FacetValues("kind").Where(x => !x.StartsWith('!')).ToList(),
            ExcludedKinds = FacetValues("kind").Where(x => x.StartsWith('!')).Select(x => x[1..]).ToList(),
            Statuses = FacetValues("status"),
            Genres = _searchGenres.Count == 0 ? _filters.Genres : FacetValues("genre").Where(x => !x.StartsWith('!')).Select(int.Parse).ToList(),
            ExcludedGenres = _searchGenres.Count == 0 ? _filters.ExcludedGenres : FacetValues("genre").Where(x => x.StartsWith('!')).Select(x => int.Parse(x[1..])).ToList(),
            Ratings = FacetValues("rating"), Durations = FacetValues("duration"), Origins = FacetValues("origin"), Studios = _selectedStudios.Order().ToList(),
            MyList = FacetValues("mylist").Where(x => x != "absent").ToList(), ExcludeMyList = FacetValues("mylist").Contains("absent"),
            Season = string.Join(',', FacetValues("year").Concat(FacetValues("era")).Concat(_seasonFilter.Text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).Distinct()),
            MinimumScore = double.IsFinite(_scoreFilter.Value) ? (int)_scoreFilter.Value : 0, ExcludeCensored = _excludeCensored.IsChecked == true,
            LicensedOnly = _licensed.IsChecked == true, Ascending = _ascending.IsChecked == true, Order = SelectedTag(SortOrder) ?? "popularity"
        };
        if (_temporaryCatalog is not null && _section == "catalog") _temporaryCatalog = _filters;
        else if (!_genreMigrationPending) await _services.Store.WriteAsync("filters-" + _section, _filters);
        RefreshCatalogTools();
    }
    private void UpdateActiveFilters()
    {
        ActiveFilters.Children.Clear();
        if (!HasFilters || _filtersScope != _section) { ActiveFilters.Visibility = Visibility.Collapsed; return; }
        var selected = _facets.Values.SelectMany(x => x).Where(x => x.IsChecked == true).ToList();
        void Chip(string caption, Action remove)
        {
            var chip = new Button { Content = caption + "  ×", Style = Resource<Style>("ChipButton"), Background = Resource<Brush>("AccentBrush"), Foreground = Resource<Brush>("AccentInkBrush"), BorderThickness = new(0) };
            chip.Click += (_, _) => remove();
            ActiveFilters.Children.Add(chip);
        }
        foreach (var box in selected) Chip((string)box.Content, () => box.IsChecked = false);
        foreach (var id in _selectedStudios)
            Chip(_searchStudios.FirstOrDefault(x => x.Id == id)?.Name ?? $"Студия #{id}", () =>
            {
                _selectedStudios.Remove(id);
                RenderStudioOptions();
                FilterValue_Changed(_studioSearch, new());
            });
        if (_excludeCensored.IsChecked == true) Chip("Исключить Rx", () => _excludeCensored.IsChecked = false);
        if (_licensed.IsChecked == true) Chip("Только лицензированное", () => _licensed.IsChecked = false);
        if (_scoreFilter.Value > 0) Chip($"Оценка от {_scoreFilter.Value}", () => { _scoreFilter.Value = 0; FilterValue_Changed(_scoreFilter, new()); });
        if (!string.IsNullOrWhiteSpace(_seasonFilter.Text)) Chip(_seasonFilter.Text, () => { _seasonFilter.Text = ""; FilterValue_Changed(_seasonFilter, new()); });
        var count = ActiveFilters.Children.Count;
        SearchFilterLabel.Text = count > 0 ? $"Фильтры · {count}" : "Фильтры";
        if (count > 0) { var clear = new Button { Content = "Очистить всё", Style = Resource<Style>("NavButton"), FontSize = 11 }; clear.Click += ResetFilters_Click; ActiveFilters.Children.Add(clear); }
        ActiveFilters.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
    private void RefreshCatalogTools()
    {
        CatalogTools.Visibility = HasFilters ? Visibility.Visible : Visibility.Collapsed;
        SortChips.Visibility = SortMenuButton.Visibility = _section == "search" ? Visibility.Collapsed : Visibility.Visible;
        ViewOptionsBorder.Visibility = HasViewOptions ? Visibility.Visible : Visibility.Collapsed;
        SortChips.Children.Clear();
        (string, string)[] options = _section == "library" ? [("rate_updated", "обновлено"), ("rate_progress", "прогресс"), ("rate_score", "моя оценка"), ("name", "название")] : [("ranked", "по рейтингу"), ("aired_on", "по году"), ("popularity", "по популярности")];
        foreach (var (key, title) in options)
        {
            var active = SelectedTag(SortOrder) == key;
            var button = new Button { Content = title + (active && _filters.Ascending ? " ↑" : ""), Style = Resource<Style>("ChipButton"), Background = Resource<Brush>(active ? "AccentBrush" : "SurfaceBrush"), Foreground = Resource<Brush>(active ? "AccentInkBrush" : "SecondaryBrush") };
            button.Click += (_, _) => SortOrder.SelectedItem = SortOrder.Items.Cast<ComboBoxItem>().First(x => Equals(x.Tag, key)); SortChips.Children.Add(button);
        }
        foreach (var button in ViewSwitch.Children.OfType<Button>())
        {
            var active = Equals(button.Tag, CurrentView);
            button.Background = active ? Resource<Brush>("AccentBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            button.Foreground = Resource<Brush>(active ? "AccentInkBrush" : "SecondaryBrush");
        }
    }
    private void BuildLibraryTabs(List<LibraryEntry> entries)
    {
        LibraryTabs.Children.Clear();
        foreach (var item in LibraryStatus.Items.Cast<ComboBoxItem>())
        {
            var status = item.Tag as string ?? ""; var active = (SelectedTag(LibraryStatus) ?? "") == status;
            var count = string.IsNullOrEmpty(status) ? entries.Count : entries.Count(x => x.Status == status);
            var button = new Button { Content = $"{item.Content}  {count}", Style = Resource<Style>("ChipButton"), FontSize = 12, Padding = new(12, 7, 12, 7), Background = Resource<Brush>(active ? "AccentBrush" : "SurfaceBrush"), Foreground = Resource<Brush>(active ? "AccentInkBrush" : "SecondaryBrush") };
            button.Click += (_, _) => LibraryStatus.SelectedItem = item; LibraryTabs.Children.Add(button);
        }
        AddLibraryActions();
    }
    private void UpdateCatalogView()
    {
        var rows = _section == "history" || HasViewOptions && CurrentView == "rows";
        AnimeRows.Visibility = rows ? Visibility.Visible : Visibility.Collapsed;
        AnimeGrid.Visibility = _section is "social" or "calendar" || rows ? Visibility.Collapsed : Visibility.Visible;
        AnimeGrid.ItemTemplate = Resource<DataTemplate>(HasViewOptions && CurrentView == "dense" ? "AnimeDenseTemplate" : "AnimeTemplate");
        ViewMode.Visibility = LibraryStatus.Visibility = Visibility.Collapsed;
        LibraryTabsHost.Visibility = _section == "library" ? Visibility.Visible : Visibility.Collapsed;
        RefreshCatalogTools(); UpdateActiveFilters(); ConfigurePosterGrid(AnimeGrid);
    }
    private void ViewButton_Click(object sender, RoutedEventArgs e)
    { if (sender is Button button) ViewMode.SelectedItem = ViewMode.Items.Cast<ComboBoxItem>().First(x => Equals(x.Tag, button.Tag)); }
    private async void ViewMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _buildingFilters) return;
        if (_section == "search") _services.Settings.SearchView = SelectedTag(ViewMode) ?? "grid";
        else _services.Settings.CatalogView = SelectedTag(ViewMode) ?? "grid";
        UpdateCatalogView();
        await RunAsync(() => _services.Store.WriteAsync("settings", _services.Settings));
    }
}
