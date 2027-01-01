using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinShikiPlayer.Controls;
using WinShikiPlayer.Core;

namespace WinShikiPlayer;

public sealed partial class MainWindow
{
    private FrameworkElement? _detailHeroElement, _detailWatchAction;
    private int _detailSuggestedEpisode;
    private double _detailResumeSeconds;
    private Action? _refreshDetailRate;
    private HashSet<int>? _detailLocalEpisodes;
    private async Task ShowDetailAsync(Anime anime)
    {
        _loadCts?.Cancel(); _loadCts = new(); var ct = _loadCts.Token;
        if (_loading && _browseEntry is not null)
        {
            _loading = false;
            Loading.IsActive = false;
            Loading.Visibility = Visibility.Collapsed;
            LoadMore.Visibility = Visibility.Visible;
        }
        RememberBrowsePosition();
        StatusText.Text = "Загрузка тайтла…";
        var snapshotVersion = _progressVersion;
        var rateRevision = _rateRevision;
        var snapshotAccount = _services.User?.Id;
        Anime? freshDetail = null;
        var detail = await _services.Cache.GetAsync(_services.CacheKey("detail:" + anime.Id), async () => freshDetail = (await _services.Shikimori.EnrichPostersAsync([await _services.Shikimori.AnimeAsync(anime.Id, ct)], ct))[0], TimeSpan.FromMinutes(5));
        ct.ThrowIfCancellationRequested();
        if (snapshotAccount != _services.User?.Id) throw new OperationCanceledException();
        if (snapshotAccount is int userId && _confirmedRates.TryGetValue((userId, detail.Id), out var change)
            && change.Revision > rateRevision)
            detail = detail with { UserRate = change.Title.UserRate };
        _refreshDetailRate = null;
        _detailLocalEpisodes = null;
        _detail = detail;
        await RecordNavigationAsync(new(_section, detail.Id, Search: _query));
        ct.ThrowIfCancellationRequested();
        DetailContent.Children.Clear(); UpdateNavigationStyle(true);
        var history = (await _services.History.LoadAsync()).FirstOrDefault(x => x.Anime.Id == detail.Id);
        ct.ThrowIfCancellationRequested();
        if (_detail?.Id == detail.Id) detail = _detail;
        var canvas = Resource<SolidColorBrush>("CanvasBrush").Color;
        var hero = new Grid { Height = Root.ActualWidth < 1100 ? 420 : 400, Background = Resource<Brush>("SurfaceBrush") };
        _detailHeroElement = hero;
        if (Card(detail).PosterUri is { } poster)
            hero.Children.Add(new Image { Source = new BitmapImage(poster), Stretch = Stretch.UniformToFill, Opacity = 0.24 });
        var fade = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(0, 1) };
        fade.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(90, canvas.R, canvas.G, canvas.B), Offset = 0 });
        fade.GradientStops.Add(new GradientStop { Color = canvas, Offset = 1 });
        hero.Children.Add(new Border { Background = fade });
        var heroLayout = new Grid { Margin = new(32, 44, 32, 28), ColumnSpacing = 28 };
        var posterWidth = Root.ActualWidth < 1100 ? 164 : 200;
        heroLayout.ColumnDefinitions.Add(new() { Width = new(posterWidth) }); heroLayout.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var cover = new Image { Height = posterWidth * 1.5, Stretch = Stretch.UniformToFill };
        if (Card(detail).PosterUri is { } coverUri) cover.Source = new BitmapImage(coverUri);
        heroLayout.Children.Add(new Border { CornerRadius = new(8), BorderBrush = Resource<Brush>("LineBrush"), BorderThickness = new(1), Child = cover, VerticalAlignment = VerticalAlignment.Bottom });
        var info = new StackPanel { Spacing = 12, VerticalAlignment = VerticalAlignment.Bottom }; Grid.SetColumn(info, 1); heroLayout.Children.Add(info);
        var badges = new FlowPanel { Spacing = 7 };
        badges.Children.Add(Badge(detail.Status switch { "ongoing" => "Выходит", "anons" => "Анонс", _ => "Вышло" }, true));
        badges.Children.Add(Badge(detail.AiredOn?.Split('-')[0] ?? "—")); badges.Children.Add(Badge(detail.Rating?.ToUpperInvariant().Replace('_', '-') ?? "—")); info.Children.Add(badges);
        info.Children.Add(new TextBlock { Text = Card(detail).Subtitle, FontSize = 11, CharacterSpacing = 110, Foreground = Resource<Brush>("MutedBrush"), TextWrapping = TextWrapping.Wrap });
        info.Children.Add(new TextBlock { Text = detail.Title, FontSize = Root.ActualWidth < 1100 ? 34 : 44, FontWeight = Microsoft.UI.Text.FontWeights.ExtraBold, TextWrapping = TextWrapping.Wrap, MaxLines = 3 });
        info.Children.Add(new TextBlock { Text = $"★ {detail.Score}    ·    {(detail.Episodes > 0 ? detail.Episodes : detail.EpisodesAired)} эпизодов    ·    {detail.Duration} мин    ·    {string.Join(" · ", detail.Genres.Take(3).Select(x => x.Russian ?? x.Name))}", FontSize = 13, Foreground = Resource<Brush>("SecondaryBrush"), TextWrapping = TextWrapping.Wrap });
        var actions = new FlowPanel { Spacing = 8, Margin = new(0, 6, 0, 0) };
        var studio = new ComboBox { MinWidth = 150, MaxWidth = 220, Height = 40, PlaceholderText = "Озвучка" };
        ToolTipService.SetToolTip(studio, "Выбор озвучки");
        PlaybackStart DesiredStart(KodikTranslation? translation = null) =>
            PlaybackStart.Select(_detail?.Id == detail.Id ? _detail : detail, history is { Source: not "kodik" } ? history with { TranslationId = 0 } : history, translation);
        PlaybackStart? CurrentStart() => studio.SelectedItem is KodikTranslation { Episodes.Count: > 0 } selected
            ? DesiredStart(selected) : null;
        var play = new Button { Style = Resource<Style>("PrimaryButton") };
        void UpdatePlayAction()
        {
            var start = CurrentStart();
            _detailSuggestedEpisode = start?.Episode ?? 0;
            _detailResumeSeconds = start?.PositionSeconds ?? 0;
            play.IsEnabled = start is not null;
            play.Content = start switch
            {
                null when detail.Status == "anons" => "Серии ещё не вышли",
                null when studio.ItemsSource is null => "Ищем озвучки…",
                null => "Нет доступных источников",
                { CanResume: true } => $"▶  Продолжить · эпизод {start.Episode}",
                _ => $"▶  Смотреть эпизод {start.Episode}"
            };
        }
        UpdatePlayAction();
        _detailWatchAction = play;
        play.Click += async (_, _) => await RunAsync(async () =>
        {
            if (studio.SelectedItem is not KodikTranslation selected || CurrentStart() is not { } start) return;
            var current = _detail?.Id == detail.Id ? _detail : detail;
            await StartPlaybackAsync(current, start.ToWatchEntry(current, selected));
        });
        actions.Children.Add(play);
        var listLabel = new TextBlock { Text = detail.UserRate is { } rate ? StatusLabel(rate.Status) : "+  В список", VerticalAlignment = VerticalAlignment.Center };
        var listContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        listContent.Children.Add(listLabel);
        listContent.Children.Add(new FontIcon { Glyph = "\uE70D", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 10, VerticalAlignment = VerticalAlignment.Center });
        var list = new Button { Content = listContent, MinHeight = 40 };
        Action? renderEpisodeChoices = null;
        var listMenu = new MenuFlyout();
        foreach (var status in new[] { "watching", "planned", "completed", "on_hold", "dropped", "rewatching" })
        {
            var item = new MenuFlyoutItem { Text = StatusLabel(status) };
            item.Click += async (_, _) => await RunAsync(() => SaveDetailRateAsync(detail, status));
            listMenu.Items.Add(item);
        }
        listMenu.Items.Add(new MenuFlyoutSeparator()); var edit = new MenuFlyoutItem { Text = "Изменить оценку и прогресс…" }; edit.Click += async (_, _) => await RunAsync(() => EditLibraryAsync(_detail ?? detail)); listMenu.Items.Add(edit);
        var remove = new MenuFlyoutItem { Text = "Удалить из списка", IsEnabled = detail.UserRate is not null };
        remove.Click += async (_, _) => await RunAsync(async () =>
        {
            await _progressWrite.WaitAsync();
            try
            {
                if (_detail?.Id != detail.Id || _detail.UserRate is not { } current) return;
                var user = await CurrentUserAsync();
                await _services.Shikimori.DeleteRateAsync(current.Id);
                await ReconcileMutationAsync(user.Id, detail with { UserRate = null });
                ApplyRateChange(detail with { UserRate = null });
                await _services.Cache.ClearAsync();
            }
            finally { _progressWrite.Release(); }
        });
        listMenu.Items.Add(remove);
        _refreshDetailRate = () =>
        {
            listLabel.Text = _detail?.UserRate is { } updated ? StatusLabel(updated.Status) : "+  В список";
            remove.IsEnabled = _detail?.UserRate is not null;
            UpdatePlayAction();
            renderEpisodeChoices?.Invoke();
        };
        list.Flyout = listMenu; actions.Children.Add(list); if (detail.Status != "anons") actions.Children.Add(studio);
        var favourite = new Button { Content = detail.Favoured ? "♥" : "♡", Width = 40, Height = 40, Padding = new(0), FontSize = 22 };
        ToolTipService.SetToolTip(favourite, "Избранное");
        favourite.Click += async (_, _) => await RunAsync(async () =>
        {
            if (!_services.Auth.IsSignedIn) { Account_Click(this, new()); return; }
            if (ct.IsCancellationRequested || _detail?.Id != detail.Id) return;
            favourite.IsEnabled = false;
            try
            {
                var request = new FavouriteRequest(detail.Id, (await CurrentUserAsync(ct)).Id);
                bool IsCurrent() => _services.Auth.IsSignedIn && request.IsCurrent(_detail?.Id, _services.User?.Id, ct);
                if (!IsCurrent()) return;
                var add = !_detail!.Favoured;
                await _services.Shikimori.FavouriteAsync(detail.Id, add);
                await _services.Cache.ClearAsync();
                if (!IsCurrent()) return;
                _detail = _detail! with { Favoured = add };
                favourite.Content = add ? "♥" : "♡";
            }
            finally { favourite.IsEnabled = true; }
        });
        actions.Children.Add(favourite);
        var external = new Button { Content = new FontIcon { Glyph = "\uE71B", FontSize = 16 }, Width = 40, Height = 40, Padding = new(0) }; ToolTipService.SetToolTip(external, "Открыть на Shikimori"); external.Click += (_, _) => OpenBrowser(new($"{_services.Settings.ShikimoriHost}/animes/{detail.Id}")); actions.Children.Add(external);
        if (detail.TopicId is { } topicId) { var discuss = new Button { Content = new FontIcon { Glyph = "\uE8F2", FontSize = 16 }, Width = 40, Height = 40, Padding = new(0) }; ToolTipService.SetToolTip(discuss, "Обсуждение тайтла"); discuss.Click += async (_, _) => await RunAsync(() => ShowTopicAsync(topicId)); actions.Children.Add(discuss); }
        info.Children.Add(actions); if (detail.Status == "anons") info.Children.Add(new TextBlock { Text = "Серии ещё не вышли", FontSize = 12, Foreground = Resource<Brush>("MutedBrush") });
        hero.Children.Add(heroLayout); DetailContent.Children.Add(hero);
        var body = new Grid { Margin = new(32, 24, 32, 40), ColumnSpacing = 26 };
        var sideWidth = Root.ActualWidth < 1100 ? 244 : 300;
        body.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); body.ColumnDefinitions.Add(new() { Width = new(sideWidth) });
        var main = new StackPanel { Spacing = 22 }; var rail = new StackPanel { Spacing = 18 }; Grid.SetColumn(rail, 1); body.Children.Add(main); body.Children.Add(rail); DetailContent.Children.Add(body);
        var links = new FlowPanel { Spacing = 6 };
        var roles = new Button { Content = "Персонажи и команда", MinHeight = 36 };
        roles.Click += async (_, _) => await RunAsync(() => ShowRolesAsync(detail.Id));
        links.Children.Add(roles);
        foreach (var company in detail.Studios)
        {
            var item = new Button { Content = company.Name, MinHeight = 36 };
            item.Click += async (_, _) => await RunAsync(() => OpenFilteredCatalogAsync("studio", company.Id));
            links.Children.Add(item);
        }
        foreach (var genre in detail.Genres)
        {
            var item = new Button { Content = genre.Russian ?? genre.Name, MinHeight = 36 };
            item.Click += async (_, _) => await RunAsync(async () =>
            {
                var catalog = await _services.Shikimori.GenresAsync(ct);
                ct.ThrowIfCancellationRequested();
                var mapped = new CatalogFilters { Genres = [genre.Id] }.TryMigrateGenres(detail.Genres, catalog);
                if (mapped is null) { StatusText.Text = "Жанр не найден в каталоге"; return; }
                await OpenFilteredCatalogAsync("genre", mapped.Genres.Single());
            });
            links.Children.Add(item);
        }
        var externalLinks = new Button { Content = "Другие сайты", MinHeight = 36 };
        externalLinks.Click += async (_, _) => await RunAsync(async () =>
        {
            var items = await _services.Shikimori.ExternalLinksAsync(detail.Id, ct);
            ct.ThrowIfCancellationRequested();
            links.Children.Remove(externalLinks);
            foreach (var item in items)
                if (Uri.TryCreate(item.Url, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" && url.UserInfo == "")
                    links.Children.Add(new HyperlinkButton { Content = item.Kind ?? url.Host, NavigateUri = url });
        });
        links.Children.Add(externalLinks);
        rail.Children.Add(links);
        var scores = new StackPanel { Spacing = 10 }; scores.Children.Add(new TextBlock { Text = "ОЦЕНИТЬ", Style = Resource<Style>("SectionLabel") });
        var scoreButtons = new FlowPanel { Spacing = 3 };
        for (var value = 1; value <= 10; value++)
        {
            var captured = value; var button = new Button { Content = value.ToString(), Width = Math.Floor((sideWidth - 35 - 27) / 10d), Height = 26, MinHeight = 26, Padding = new(0), FontSize = 10, CornerRadius = new(5), Background = Resource<Brush>(detail.UserRate?.Score == value ? "AccentBrush" : "RaisedBrush"), Tag = value };
            button.Click += async (_, _) => await RunAsync(() => SaveDetailRateAsync(detail, score: captured));
            scoreButtons.Children.Add(button);
        }
        var scoreLabel = new TextBlock { FontSize = 11, Foreground = Resource<Brush>("MutedBrush") };
        void UpdateScore()
        {
            var score = _detail?.UserRate?.Score ?? 0;
            scoreLabel.Text = score > 0 ? $"Ваша оценка: {score}" : "Оценка не выставлена";
            foreach (var item in scoreButtons.Children.OfType<Button>())
                item.Background = Resource<Brush>(Equals(item.Tag, score) ? "AccentBrush" : "RaisedBrush");
        }
        UpdateScore();
        _refreshDetailRate += UpdateScore;
        scores.Children.Add(scoreButtons);
        scores.Children.Add(scoreLabel);
        rail.Children.Add(Surface(scores, 16));
        var facts = new StackPanel { Spacing = 2 }; facts.Children.Add(new TextBlock { Text = "О ТАЙТЛЕ", Style = Resource<Style>("SectionLabel"), Margin = new(0, 0, 0, 10) });
        foreach (var (key, value) in new[] { ("Тип", detail.Kind?.ToUpperInvariant()), ("Статус", detail.Status == "ongoing" ? "Выходит" : detail.Status == "anons" ? "Анонс" : "Вышло"), ("Вышло", detail.AiredOn), ("Завершено", detail.ReleasedOn), ("Длительность эп.", $"{detail.Duration} мин"), ("Рейтинг", detail.Rating?.ToUpperInvariant()), ("Студии", string.Join(", ", detail.Studios.Select(x => x.Name))) })
        {
            if (string.IsNullOrWhiteSpace(value)) continue; var row = new Grid { ColumnSpacing = 10, Padding = new(0, 6, 0, 6), BorderBrush = Resource<Brush>("LineBrush"), BorderThickness = new(0, 0, 0, 1) }; row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); row.Children.Add(new TextBlock { Text = key, FontSize = 11, Foreground = Resource<Brush>("MutedBrush") }); var text = new TextBlock { Text = value, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Right }; Grid.SetColumn(text, 1); row.Children.Add(text); facts.Children.Add(row);
        }
        rail.Children.Add(Surface(facts, 16));
        if (detail.ScoreStats.Count > 0) AddStatChart(rail, "Оценки сообщества", detail.ScoreStats.Select(x => new StatBucket(x.Name, x.Value, null, null)));
        var episodesHost = new StackPanel { Spacing = 12 }; main.Children.Add(episodesHost);
        main.Children.Add(Heading("Описание")); main.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(detail.PlainDescription) ? "Описание пока не добавлено." : detail.PlainDescription, TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 24, IsTextSelectionEnabled = true, Foreground = Resource<Brush>("SecondaryBrush") });
        BrowseView.Visibility = FeatureView.Visibility = Visibility.Collapsed; DetailView.Visibility = Visibility.Visible; DetailView.ChangeView(null, 0, null); StatusText.Text = $"Shikimori · #{detail.Id}";
        if (detail.Status != "anons")
        {
            var actionsRow = new FlowPanel { Spacing = 8 };
            var other = new Button { Content = "Другие переводы" };
            WatchEntry Preferred()
            {
                var current = _detail ?? detail;
                return PlaybackStart.Select(current, history).ToWatchEntry(current) with
                {
                    Source = history?.Source ?? "kodik", Host = history?.Host ?? "", TranslationKey = history?.TranslationKey ?? ""
                };
            }
            other.Click += async (_, _) => await RunAsync(() => ChooseVideoAsync(_detail ?? detail, Preferred(), Root.XamlRoot, ct));
            actionsRow.Children.Add(other);
            if (history is { Source: "anime365" or "shikicinema" })
            {
                var resume = new Button { Content = $"Продолжить · {history.Source} · {Preferred().Episode}" };
                resume.Click += async (_, _) => await RunAsync(() => StartPlaybackAsync(_detail ?? detail, Preferred()));
                actionsRow.Children.Add(resume);
            }
            var go = new NumberBox { Minimum = 1, Maximum = 100000, Value = Preferred().Episode, Width = 104 };
            var jump = new Button { Content = "К серии" };
            actionsRow.Children.Add(go);
            actionsRow.Children.Add(jump);
            episodesHost.Children.Add(Heading("Эпизоды · Kodik"));
            episodesHost.Children.Add(actionsRow);
            if (detail.NextEpisodeAt is { } date)
                episodesHost.Children.Add(new TextBlock { Text = $"Следующая серия · {date.LocalDateTime:g}" });
            var completed = _services.User is { } account
                ? await PendingEpisodesAsync(account.Id, snapshotAccount == account.Id && ReferenceEquals(detail, freshDetail) ? snapshotVersion : null, detail, ct)
                : await _services.Progress.CompletedEpisodesAsync();
            var local = _detailLocalEpisodes = completed.GetValueOrDefault(detail.Id) ?? [];
            ct.ThrowIfCancellationRequested();
            var counter = new TextBlock();
            episodesHost.Children.Add(counter);
            Action? jumpTo = null;
            jump.Click += (_, _) => jumpTo?.Invoke();
            try
            {
                var translations = await _services.Cache.GetAsync(_services.CacheKey("kodik:" + _services.Settings.KodikHost + ":" + detail.Id),
                    () => _services.Kodik.SearchAsync(detail.Id, ct), TimeSpan.FromMinutes(10),
                    cacheable: entries => entries.Count > 0);
                ct.ThrowIfCancellationRequested();
                studio.ItemsSource = translations;
                var grid = new FlowPanel { Spacing = 7 }; episodesHost.Children.Add(grid);
                void RenderEpisodes()
                {
                    grid.Children.Clear(); if (studio.SelectedItem is not KodikTranslation translation) return;
                    var remote = _detail?.UserRate?.Episodes ?? 0;
                    counter.Text = $"Просмотрено серий: {remote + local.Count(x => x > remote)}";
                    var suggested = CurrentStart()?.FindEpisode(translation.Episodes);
                    var seasons = translation.Episodes.GroupBy(x => x.Season)
                        .Select(group => (Season: group.Key, Last: group.Max(x => x.Number))).ToList();
                    var byNumber = translation.Episodes.ToDictionary(ep => (ep.Season, ep.Number));
                    var tiles = seasons.SelectMany(group => Enumerable.Range(1, group.Last)
                        .Select(number => (group.Season, Number: number)));
                    var shown = 0;
                    var count = seasons.Sum(group => (long)group.Last);
                    jumpTo = () =>
                    {
                        if (!double.IsFinite(go.Value)) return;
                        var target = (int)go.Value;
                        var match = tiles.FirstOrDefault(x => x.Number == target);
                        if (match.Number == 0) { StatusText.Text = "Серия пока недоступна"; return; }
                        var offset = tiles.TakeWhile(x => x != match).Count();
                        if (offset >= shown || !grid.Children.OfType<Button>().Any(x => Equals(x.Tag, target)))
                        {
                            grid.Children.Clear();
                            shown = offset;
                            Append();
                        }
                        var tile = grid.Children.OfType<Button>().FirstOrDefault(x => Equals(x.Tag, target));
                        DispatcherQueue.TryEnqueue(() => tile?.StartBringIntoView());
                    };
                    void Append()
                    {
                        foreach (var (season, index) in tiles.Skip(shown).Take(100))
                        {
                            shown++;
                            var ep = byNumber.GetValueOrDefault((season, index));
                            var number = seasons.Count > 1 ? $"{season}:{index:00}" : index.ToString("00");
                            var watched = index <= remote || local.Contains(index);
                            var label = new StackPanel { Spacing = 5, HorizontalAlignment = HorizontalAlignment.Center };
                            label.Children.Add(new TextBlock { Text = number, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center });
                            label.Children.Add(new TextBlock { Text = ep is null ? "недоступно" : watched ? "просмотрено" : $"{detail.Duration} мин", FontSize = 9, Foreground = Resource<Brush>("MutedBrush") });
                            var isNext = ep is not null && suggested == ep && !watched;
                            var episodeButton = new Button { Content = label, Width = 88, Height = 58, Padding = new(4), Background = Resource<Brush>(isNext ? "RaisedBrush" : "SurfaceBrush"), BorderBrush = Resource<Brush>(isNext ? "AccentBrush" : "LineBrush") };
                            episodeButton.Tag = index;
                            episodeButton.ContextFlyout = EpisodeActions(detail, season, index, Root.XamlRoot, ct);
                            grid.Children.Add(episodeButton);
                            episodeButton.IsEnabled = ep is not null;
                            if (ep is null) continue;
                            ToolTipService.SetToolTip(episodeButton, ep.Label);
                            episodeButton.Click += async (_, _) => await RunAsync(() =>
                            {
                                var current = _detail ?? detail;
                                var position = history?.Episode == ep.Number && history.Season == ep.Season
                                    && !EpisodeProgress.From(history).Completed ? history.PositionSeconds : 0;
                                var start = new PlaybackStart(ep.Number, ep.Season, position, translation.Id);
                                return StartPlaybackAsync(current, start.ToWatchEntry(current, translation));
                            });
                        }
                        if (count > shown) { var more = new Button { Content = "Ещё…", Width = 80, Height = 58 }; more.Click += (_, _) => { grid.Children.Remove(more); Append(); }; grid.Children.Add(more); }
                    }
                    Append();
                }
                renderEpisodeChoices = RenderEpisodes;
                studio.SelectionChanged += (_, _) => { UpdatePlayAction(); RenderEpisodes(); };
                studio.SelectedItem = DesiredStart().PreferredTranslation(translations);
                UpdatePlayAction();
                if (translations.Count == 0) episodesHost.Children.Add(new TextBlock { Text = "Нет доступных серий Kodik. Серии ещё не вышли или показ ограничен.", FontSize = 12, Foreground = Resource<Brush>("MutedBrush") });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                play.Content = "Не удалось загрузить серии";
                play.IsEnabled = false;
                episodesHost.Children.Add(new TextBlock { Text = ex.Message, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Resource<Brush>("MutedBrush") });
                var retry = new Button { Content = "Повторить" };
                retry.Click += async (_, _) => await RunAsync(() => ShowDetailAsync(detail));
                episodesHost.Children.Add(retry);
            }
        }
        await AddDetailExtrasAsync(detail, main, ct);
    }
    private MenuFlyout EpisodeActions(Anime anime, int season, int number, XamlRoot root, CancellationToken ct)
    {
        var menu = new MenuFlyout();
        var topic = new MenuFlyoutItem { Text = $"Обсуждение · сезон {season}, серия {number}" };
        topic.Click += async (_, _) => await RunAsync(async () =>
        {
            _playerChoiceFlyout?.Hide();
            var id = await _services.Shikimori.EpisodeTopicAsync(anime.Id, number, ct);
            ct.ThrowIfCancellationRequested();
            if (id is null)
            {
                var fallback = new ContentDialog { XamlRoot = root, Title = "Обсуждение серии не найдено",
                    PrimaryButtonText = anime.TopicId > 0 ? "К обсуждению тайтла" : "", CloseButtonText = "Закрыть" };
                if (await fallback.ShowAsync() != ContentDialogResult.Primary) return;
                id = anime.TopicId;
            }
            ct.ThrowIfCancellationRequested();
            Activate();
            await ShowTopicAsync(id!.Value);
        });
        menu.Items.Add(topic);
        var mark = new MenuFlyoutItem { Text = $"Отметить серии 1–{number} просмотренными", IsEnabled = number <= anime.AvailableEpisodes && number > (anime.UserRate?.Episodes ?? 0) };
        mark.Click += async (_, _) => await RunAsync(async () =>
        {
            _playerChoiceFlyout?.Hide();
            if (!_services.Auth.IsSignedIn) { Activate(); Account_Click(this, new()); return; }
            var user = await CurrentUserAsync();
            var expected = (root == Root.XamlRoot ? _detail : _playingAnime)?.UserRate?.Episodes ?? 0;
            ct.ThrowIfCancellationRequested();
            if (number <= expected || number > anime.AvailableEpisodes || anime.Status == "anons") return;
            var confirm = new ContentDialog { XamlRoot = root, Title = anime.Title,
                Content = $"Отметить серии 1–{number} просмотренными на Shikimori?", PrimaryButtonText = "Отметить", CloseButtonText = "Отмена" };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
            await _progressWrite.WaitAsync(ct);
            try
            {
                if (!_services.Auth.IsSignedIn || (await CurrentUserAsync()).Id != user.Id) return;
                var current = root == Root.XamlRoot ? _detail : _playingAnime;
                if (current?.Id != anime.Id || expected != (current.UserRate?.Episodes ?? 0)) return;
                var updated = await SyncEpisodesAsync(user.Id, current, number, true, ct);
                if (updated is null || _services.User?.Id != user.Id) return;
                ApplyRateChange(current with { UserRate = updated });
                await _services.Cache.ClearAsync();
            }
            finally { _progressWrite.Release(); }
        });
        menu.Items.Add(mark);
        return menu;
    }

    private static Border Badge(string text, bool accent = false) => new() { Background = Resource<Brush>(accent ? "AccentBrush" : "RaisedBrush"), CornerRadius = new(12), Padding = new(9, 4, 9, 4), Child = new TextBlock { Text = text, FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Resource<Brush>(accent ? "AccentInkBrush" : "SecondaryBrush") } };
    private void ApplyRateChange(Anime anime)
    {
        if (_services.User is { } account)
            _confirmedRates[(account.Id, anime.Id)] = (++_rateRevision, anime);
        UpdatePosterStatus(anime);
        if (_playingAnime?.Id == anime.Id) _playingAnime = _playingAnime with { UserRate = anime.UserRate };
        if (_detail?.Id == anime.Id)
        {
            _detail = _detail with { UserRate = anime.UserRate };
            _refreshDetailRate?.Invoke();
        }
        if (_browseEntry?.Section == "library") UpdateLibraryRate(anime);
        if (_browseEntry?.Section == "home" && ContinueGrid.ItemsSource is List<AnimeCard> cards)
        {
            var index = cards.FindIndex(x => x.Anime.Id == anime.Id);
            if (index >= 0) cards[index] = ContinueCard(anime, null);
        }
    }

    private async Task SaveDetailRateAsync(Anime anime, string? status = null, int? score = null, int? episodes = null)
    {
        if (!_services.Auth.IsSignedIn) { Account_Click(this, new()); return; }
        await _progressWrite.WaitAsync();
        try
        {
            if (_detail?.Id != anime.Id) return;
            var current = _detail;
            var user = await CurrentUserAsync();
            var rate = await _services.Shikimori.SaveRateAsync(user.Id, current, status ?? current.UserRate?.Status ?? "planned",
                score ?? current.UserRate?.Score ?? 0, episodes ?? current.UserRate?.Episodes ?? 0);
            await ReconcileMutationAsync(user.Id, current with { UserRate = rate }, episodes == 0);
            ApplyRateChange(current with { UserRate = rate });
            await _services.Cache.ClearAsync();
            StatusText.Text = "Список Shikimori обновлён";
        }
        finally { _progressWrite.Release(); }
    }
    private static TextBlock Heading(string text) => new() { Text = text, FontSize = 21, FontWeight = Microsoft.UI.Text.FontWeights.Bold };
    private static Border Surface(UIElement child, double padding = 20) => new() { Child = child, Padding = new(padding), CornerRadius = new(12), Background = Resource<Brush>("SurfaceBrush"), BorderBrush = Resource<Brush>("LineBrush"), BorderThickness = new(1) };
}
