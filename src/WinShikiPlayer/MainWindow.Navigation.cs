using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Windowing;
using Windows.System;
using WinShikiPlayer.Core;

namespace WinShikiPlayer;

public sealed partial class MainWindow
{
    private CatalogFilters? _temporaryCatalog;
    private void ClearTemporaryCatalog()
    {
        if (_temporaryCatalog is null) return;
        _temporaryCatalog = null;
        _filtersScope = null;
    }

    private async Task OpenFilteredCatalogAsync(string key, int id)
    {
        _temporaryCatalog = key == "studio" ? new() { Studios = [id] } : new() { Genres = [id] };
        _filtersScope = null;
        _section = "catalog";
        _query = null;
        await LoadSectionAsync();
    }

    private Task ResumeAfterLoginAsync() => DetailView.Visibility == Visibility.Visible && _detail is { } anime
        ? ShowDetailAsync(anime) : LoadSectionAsync();

    private readonly NavigationHistory _navigation = new();
    private bool _restoringNavigation;
    private NavigationEntry? _browseEntry;
    private double _browseOffset, _filterOffset;
    private string _browseStatus = "";

    private void RememberBrowsePosition()
    {
        if (BrowseView.Visibility != Visibility.Visible || _browseEntry is null) return;
        _browseOffset = BrowseScroll.VerticalOffset;
        _filterOffset = FilterPanel.VerticalOffset;
        _browseStatus = StatusText.Text;
    }

    private async Task RestoreBrowseAsync()
    {
        _loadCts?.Cancel();
        _detail = null;
        _refreshDetailRate = null;
        _loading = false;
        Loading.IsActive = false;
        Loading.Visibility = Visibility.Collapsed;
        DetailView.Visibility = FeatureView.Visibility = Visibility.Collapsed;
        Notice.IsOpen = false;
        BrowseView.Visibility = Visibility.Visible;
        StatusText.Text = _browseStatus;
        if (_section == "search") SetSearchText(_query ?? "");
        UpdateNavigationStyle();
        if (_section == "home" && ContinueGrid.ItemsSource is IEnumerable<AnimeCard> cards)
        {
            var history = await _services.History.LoadAsync();
            if (!ReferenceEquals(_navigation.Current, _browseEntry)) return;
            ContinueGrid.ItemsSource = cards.Select(card => ContinueCard(card.Anime,
                history.FirstOrDefault(x => x.Anime.Id == card.Anime.Id))).ToList();
        }
        Root.UpdateLayout();
        BrowseScroll.ChangeView(null, _browseOffset, null, true);
        FilterPanel.ChangeView(null, _filterOffset, null, true);
        if (_section is "releases" or "catalog" && _pageFilters.ExcludeMyList && _cards.Count < 10 &&
            LoadMore.Visibility == Visibility.Visible && !_pageFailed) await LoadSectionAsync(more: true);
    }

    private async Task RecordNavigationAsync(NavigationEntry entry)
    {
        if (_restoringNavigation) return;
        _navigation.Push(entry); UpdateNavigationButtons();
        await _services.Store.WriteAsync("navigation", _navigation.Snapshot());
    }
    private void UpdateNavigationButtons()
    { BackButton.IsEnabled = _navigation.CanGoBack; ForwardButton.IsEnabled = _navigation.CanGoForward; }
    private async Task NavigateHistoryAsync(bool forward)
    {
        var entry = forward ? _navigation.Forward() : _navigation.Back(); if (entry is null) return;
        _restoringNavigation = true;
        try
        {
            if (!ReferenceEquals(entry, _browseEntry)) ClearTemporaryCatalog();
            _section = entry.Section; _query = entry.Search;
            if (_section == "search" && entry.EntityId is null && entry.AnimeId is null)
                SearchType.SelectedItem = SearchType.Items.Cast<ComboBoxItem>().FirstOrDefault(x => Equals(x.Tag, entry.Entity ?? "animes")) ?? SearchType.Items[0];
            // Equal routes may point at different visits with different filters and pages.
            if (ReferenceEquals(entry, _browseEntry)) await RestoreBrowseAsync();
            else if (entry.EntityId is { } id && entry.Entity == "profile") await ShowProfileAsync(id);
            else if (entry.EntityId is { } entityId && entry.Entity is { } type) await ShowEntityAsync(type, entityId);
            else if (entry.AnimeId is { } animeId) await ShowDetailAsync(new Anime { Id = animeId });
            else if (entry.TopicId is { } topicId) await ShowTopicAsync(topicId);
            else if (entry.Section == "profile" && _services.Auth.IsSignedIn) await ShowProfileAsync();
            else await LoadSectionAsync();
        }
        finally { _restoringNavigation = false; UpdateNavigationButtons(); await _services.Store.WriteAsync("navigation", _navigation.Snapshot()); }
    }
    private async void Back_Click(object sender, RoutedEventArgs args) => await RunAsync(() => NavigateHistoryAsync(false));
    private async void Forward_Click(object sender, RoutedEventArgs args) => await RunAsync(() => NavigateHistoryAsync(true));
    private async void Back_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    { args.Handled = true; await RunAsync(() => NavigateHistoryAsync(false)); }
    private async void Forward_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    { args.Handled = true; await RunAsync(() => NavigateHistoryAsync(true)); }
    private void PlayerShortcut_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_playingAnime is null || _mediaPlayer is null || _dialogOpen || _usingWeb ||
            _playerFlyouts > 0 || FocusManager.GetFocusedElement(PlayerView.XamlRoot) is TextBox or NumberBox or ComboBox or Controls.ChapterScrubber or Slider) return;
        var player = _mediaPlayer; var session = player.PlaybackSession;
        switch (sender.Key)
        {
            case VirtualKey.Space:
                if (!CanUseTimeline) return;
                if (session.PlaybackState == Windows.Media.Playback.MediaPlaybackState.Playing) player.Pause(); else player.Play(); break;
            case VirtualKey.Left: SeekDelta(sender.Modifiers == VirtualKeyModifiers.Shift ? -80 : -10); break;
            case VirtualKey.Right: SeekDelta(sender.Modifiers == VirtualKeyModifiers.Shift ? 80 : 10); break;
            case VirtualKey.Up: player.Volume = Math.Min(1, player.Volume + 0.05); break;
            case VirtualKey.Down: player.Volume = Math.Max(0, player.Volume - 0.05); break;
            case VirtualKey.M: player.IsMuted = !player.IsMuted; break;
            case VirtualKey.F: Fullscreen_Click(this, new()); break;
            case VirtualKey.S: SkipActiveChapter(); break;
            case VirtualKey.Escape: if (_playerWindow?.AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen) SetFullscreen(false); else ClosePlayer_Click(this, new()); break;
            default: return;
        }
        args.Handled = true;
        RevealPlayerChrome();
    }
    private void SetFullscreen(bool value)
    {
        if (_playerWindow is null) return;
        if (_compact) Compact_Click(this, new());
        _playerWindow.AppWindow.SetPresenter(value ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Default);
        FullscreenIcon.Glyph = value ? "\uE73F" : "\uE740";
        SyncPlayerPin(_mediaPlayer?.PlaybackSession.PlaybackState == Windows.Media.Playback.MediaPlaybackState.Playing);
    }
}
