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
            else if (!_loading && _cards.Count > 0) await RunAsync(() => OpenCardAsync(_cards[0]));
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
        var searching = _section == "search" && !string.IsNullOrWhiteSpace(_query);
        if (!searching) _searchFiltersOpen = false;
        SearchFilters.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
        SearchFilters.Background = Resource<Brush>(_searchFiltersOpen ? "RaisedBrush" : "SurfaceBrush");
        FilterPanel.Visibility = HasFilters && (_section != "search" || _searchFiltersOpen) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderSearchSuggestions()
    {
        SearchSuggestions.Children.Clear();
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
