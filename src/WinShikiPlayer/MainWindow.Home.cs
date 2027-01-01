using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using WinShikiPlayer.Core;

namespace WinShikiPlayer;

public sealed partial class MainWindow
{
    private Dictionary<int, HashSet<int>> _completedEpisodes = [];

    private (string? Text, bool HasNew) LibraryProgress(LibraryEntry entry)
    {
        // Server count covers a contiguous prefix. Only add local marks outside it.
        var extra = _completedEpisodes.GetValueOrDefault(entry.Anime.Id)?.Count(ep => ep > entry.Episodes
            && (entry.Anime.Episodes <= 0 || ep <= entry.Anime.Episodes)) ?? 0;
        return PosterEpisodes.Progress(entry with { Episodes = entry.Episodes + extra });
    }

    private string LibraryNote(LibraryEntry entry)
    {
        var pin = _pins.Contains(entry.Anime.Id) ? "📌 " : "";
        var score = entry.Score > 0 ? $" · моя оценка {entry.Score}" : "";
        return $"{pin}{StatusLabel(entry.Status)}{score}";
    }
    private List<int> _pins = [];
    private string PinKey => "pins-" + _services.CacheKey("library:" + SelectedTag(LibraryStatus));

    private long _progressVersion;
    private long _rateRevision;
    private readonly Dictionary<(int User, int Anime), (long Revision, Anime Title)> _confirmedRates = [];

    // A GET started before a successful mutation can return afterwards. Merge
    // just those mutations, retaining poster and genre metadata from the GET.
    private void MergeConfirmedRates(List<LibraryEntry> library, int userId, long startedAt)
    {
        foreach (var (key, change) in _confirmedRates)
        {
            if (key.User != userId || change.Revision <= startedAt) continue;
            var index = library.FindIndex(x => x.Anime.Id == key.Anime);
            if (change.Title.UserRate is not { } rate)
            {
                if (index >= 0) library.RemoveAt(index);
                continue;
            }
            var title = index < 0 ? change.Title : library[index].Anime with { UserRate = rate };
            var updated = new LibraryEntry(rate.Id, rate.Score, rate.Status, rate.Episodes, title, DateTimeOffset.UtcNow);
            if (index < 0) library.Add(updated);
            else library[index] = updated;
        }
    }

    private static string PendingKey(int userId) => "pending-episodes-" + userId;
    private async Task<Dictionary<int, PendingEpisodes>> ReadPendingAsync(int userId) =>
        await _services.Store.ReadAsync<Dictionary<int, PendingEpisodes>>(PendingKey(userId)) ?? [];

    // Mutations already own _progressWrite. Snapshots acquire it before reading the queue.
    private async Task ReconcileMutationAsync(int userId, Anime changed, bool explicitReset = false)
    {
        _progressVersion++;
        var all = await ReadPendingAsync(userId);
        if (!all.TryGetValue(changed.Id, out var saved)) return;
        var current = saved.Reconcile(changed.UserRate, mutation: true, explicitReset: explicitReset);
        if (current.Episodes.Count == 0) all.Remove(changed.Id);
        else all[changed.Id] = current;
        await _services.Store.WriteAsync(PendingKey(userId), all);
        _completedEpisodes[changed.Id] = current.Episodes;
        if (_detail?.Id == changed.Id) _detailLocalEpisodes?.IntersectWith(current.Episodes);
    }

    private async Task<Dictionary<int, HashSet<int>>> PendingEpisodesAsync(int userId, long? snapshotVersion, Anime? title, CancellationToken ct)
    {
        await _progressWrite.WaitAsync(ct);
        try
        {
            var all = await ReadPendingAsync(userId);
            if (all.Count == 0) return [];
            if (_services.User?.Id != userId) return [];
            if (snapshotVersion != _progressVersion)
                return _services.Settings.KeepEpisodeGaps ? all.ToDictionary(x => x.Key, x => x.Value.Episodes) : [];
            var library = title is null ? _libraryEntries?.DistinctBy(x => x.Anime.Id).ToDictionary(x => x.Anime.Id) : null;
            foreach (var (id, saved) in all.ToArray())
            {
                if (title != null && id != title.Id) continue;
                if (title == null && library == null) continue;
                var entry = library?.GetValueOrDefault(id);
                // An absent row may be caused by pagination or a partial response.
                if (title == null && entry == null) continue;
                var rate = entry == null ? title?.UserRate : new UserRate(entry.Id, entry.Score, entry.Status, entry.Episodes);
                var current = saved.Reconcile(rate);
                if (current.Episodes.Count == 0) all.Remove(id);
                else all[id] = current;
            }
            ct.ThrowIfCancellationRequested();
            await _services.Store.WriteAsync(PendingKey(userId), all);
            return _services.Settings.KeepEpisodeGaps ? all.ToDictionary(x => x.Key, x => x.Value.Episodes) : [];
        }
        finally { _progressWrite.Release(); }
    }

    private async Task LoadPinsAsync(int userId, CancellationToken ct, long? snapshotVersion)
    {
        var key = PinKey;
        var pins = await _services.Store.ReadAsync<List<int>>(key);
        var completed = await PendingEpisodesAsync(userId, snapshotVersion, null, ct);
        ct.ThrowIfCancellationRequested();
        if (_services.User?.Id != userId || key != PinKey || _section != "library") throw new OperationCanceledException();
        _completedEpisodes = completed;
        _pins = pins?.Distinct().ToList() ?? [];
    }

    private List<LibraryEntry> PinnedFirst(List<LibraryEntry> entries)
    {
        if (_pins.Count == 0) return entries;
        var order = _pins.Index().ToDictionary(x => x.Item, x => x.Index);
        return entries.OrderBy(x => order.GetValueOrDefault(x.Anime.Id, int.MaxValue)).ToList();
    }

    private async Task ContinueAsync(AnimeCard card)
    {
        var user = _services.User;
        var saved = (await _services.History.LoadAsync()).FirstOrDefault(x => x.Anime.Id == card.Anime.Id);
        if (_section != "home" || user != _services.User) return;
        var start = PlaybackStart.Select(card.Anime, saved);
        if (user != null && _services.Settings.KeepEpisodeGaps &&
            (await ReadPendingAsync(user.Id)).GetValueOrDefault(card.Anime.Id)?.Reconcile(card.Anime.UserRate).Episodes is { } pending)
        {
            var next = VideoSelection.Contiguous(start.Episode - 1, pending) + 1;
            if (next != start.Episode && next <= card.Anime.AvailableEpisodes) start = start with { Episode = next, PositionSeconds = 0 };
        }
        if (_section != "home" || user != _services.User) return;
        await StartPlaybackAsync(card.Anime, start.ToWatchEntry(card.Anime) with
        {
            Source = saved?.Source ?? "kodik", Host = saved?.Host ?? "", TranslationKey = saved?.TranslationKey ?? ""
        });
    }

    private void AddLibraryActions()
    {
        foreach (var list in new ListViewBase[] { AnimeGrid, AnimeRows })
        {
            list.RightTapped -= LibraryTapped;
            list.RightTapped += LibraryTapped;
        }
        var random = new Button { Content = "Случайный тайтл", Style = Resource<Style>("ChipButton") };
        random.Click += async (_, _) =>
        {
            if (_libraryEntries is null || _loading) return;
            var choices = (_filters with { Search = _query }).FilterLibrary(_libraryEntries, SelectedTag(LibraryStatus));
            if (choices.Count > 0) await RunAsync(() => OpenCardAsync(LibraryCard(choices[Random.Shared.Next(choices.Count)])));
        };
        LibraryTabs.Children.Insert(0, random);
        LibraryTabs.Children.Add(new TextBlock { Text = "Правый клик по тайтлу — изменить или закрепить", VerticalAlignment = VerticalAlignment.Center });
    }

    private void LibraryTapped(object sender, RightTappedRoutedEventArgs args)
    {
        if (_section != "library" || _loading || args.OriginalSource is not FrameworkElement { DataContext: AnimeCard card }) return;
        args.Handled = true;
        var anime = card.Anime;
        var menu = new MenuFlyout();
        var key = PinKey;
        var index = _pins.IndexOf(anime.Id);
        void ActionItem(string title, Func<Task> command)
        {
            var item = new MenuFlyoutItem { Text = title };
            item.Click += async (_, _) => { if (_section == "library" && key == PinKey) await RunAsync(command); };
            menu.Items.Add(item);
        }
        async Task MoveAsync(int position)
        {
            var pins = _pins.Where(id => id != anime.Id).ToList();
            if (position >= 0) pins.Insert(Math.Min(position, pins.Count), anime.Id);
            await _services.Store.WriteAsync(key, pins);
            if (_section == "library" && key == PinKey) await LoadSectionAsync();
        }
        ActionItem("Статус, оценка и прогресс…", () => EditLibraryAsync(anime));
        if (anime.UserRate is { } rate)
        {
            if (anime.Episodes <= 0 || rate.Episodes < anime.Episodes)
                ActionItem($"Просмотрено +1  ·  {rate.Episodes + 1}", () => QueueEpisodeAsync(anime, rate, 1));
            if (rate.Episodes > 0)
                ActionItem($"Просмотрено −1  ·  {rate.Episodes - 1}", () => QueueEpisodeAsync(anime, rate, -1));
            void Choices(string label, IEnumerable<(string Label, UserRate Change)> options)
            {
                var group = new MenuFlyoutSubItem { Text = label };
                foreach (var (title, change) in options)
                {
                    var item = new MenuFlyoutItem { Text = title, IsEnabled = change != rate };
                    item.Click += async (_, _) =>
                    {
                        if (_section == "library" && key == PinKey) await RunAsync(() => ChangeLibraryAsync(anime, change));
                    };
                    group.Items.Add(item);
                }
                menu.Items.Add(group);
            }
            Choices("Моя оценка", Enumerable.Range(0, 11).Select(n => (n == 0 ? "Без оценки" : n.ToString(), rate with { Score = n })));
            Choices("Статус", LibraryStatuses.Select(value => (StatusLabel(value), rate with { Status = value })));
        }
        ActionItem(index < 0 ? "Закрепить" : "Открепить", () => MoveAsync(index < 0 ? _pins.Count : -1));
        if (index > 0) ActionItem("Переместить выше", () => MoveAsync(index - 1));
        if (index >= 0 && index < _pins.Count - 1) ActionItem("Переместить ниже", () => MoveAsync(index + 1));
        menu.ShowAt((FrameworkElement)sender, args.GetPosition((FrameworkElement)sender));
    }

    private static readonly string[] LibraryStatuses = ["planned", "watching", "completed", "on_hold", "dropped", "rewatching"];
    private readonly Dictionary<(int User, int Rate), (int Episodes, Guid Revision)> _episodeChanges = [];

    private async Task QueueEpisodeAsync(Anime anime, UserRate rate, int delta)
    {
        if (_services.User is not { } user) return;
        var key = (user.Id, rate.Id);
        var previous = _episodeChanges.TryGetValue(key, out var pending) ? pending.Episodes : rate.Episodes;
        var target = Math.Clamp(previous + delta, 0, anime.Episodes > 0 ? anime.Episodes : 10000);
        var revision = Guid.NewGuid();
        _episodeChanges[key] = (target, revision);
        await Task.Delay(350);
        if (!_episodeChanges.TryGetValue(key, out pending) || pending.Revision != revision) return;
        _episodeChanges.Remove(key);
        if (target == rate.Episodes || _services.User?.Id != user.Id) return;
        var status = target > rate.Episodes && target == anime.Episodes ? "completed" : rate.Status;
        await ChangeLibraryAsync(anime, rate with { Episodes = target, Status = status });
    }
    private async Task EditLibraryAsync(Anime anime)
    {
        if (_dialogOpen) return;
        if (!_services.Auth.IsSignedIn) { Account_Click(this, new()); return; }
        _dialogOpen = true;
        try
        {
            var rate = anime.UserRate ?? new UserRate(0, 0, "planned", 0);
            var panel = new StackPanel { Spacing = 14, Width = 320 };
            var status = new ComboBox { Header = "Статус", HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var value in LibraryStatuses)
                status.Items.Add(new ComboBoxItem { Content = StatusLabel(value), Tag = value });
            status.SelectedItem = status.Items.Cast<ComboBoxItem>().FirstOrDefault(x => Equals(x.Tag, rate.Status));
            static NumberBox Field(string title, int value, int max) => new() { Header = title, Minimum = 0, Maximum = Math.Max(value, max), Value = value, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
            var score = Field("Оценка", rate.Score, 10);
            var episodes = Field("Просмотрено эпизодов", rate.Episodes, anime.Episodes > 0 ? anime.Episodes : 10000);
            panel.Children.Add(status); panel.Children.Add(score); panel.Children.Add(episodes);
            var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme, Title = anime.Title, Content = panel,
                PrimaryButtonText = "Сохранить", SecondaryButtonText = rate.Id > 0 ? "Удалить…" : "", CloseButtonText = "Отмена" };
            dialog.PrimaryButtonClick += (_, e) => e.Cancel = SelectedTag(status) is null || score.Value % 1 != 0 || episodes.Value % 1 != 0;
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
                await ChangeLibraryAsync(anime, rate with { Status = SelectedTag(status)!, Score = (int)score.Value, Episodes = (int)episodes.Value });
            else if (result == ContentDialogResult.Secondary)
            {
                var confirm = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme, Title = "Удалить из списка?", Content = anime.Title, PrimaryButtonText = "Удалить", CloseButtonText = "Отмена" };
                if (await confirm.ShowAsync() == ContentDialogResult.Primary) await ChangeLibraryAsync(anime, null);
            }
        }
        finally { _dialogOpen = false; }
    }

    private async Task ChangeLibraryAsync(Anime anime, UserRate? change)
    {
        var user = await CurrentUserAsync();
        if (anime.UserRate is { } current) _episodeChanges.Remove((user.Id, current.Id));
        await _progressWrite.WaitAsync();
        try
        {
            if (_services.User?.Id != user.Id || !_services.Auth.IsSignedIn) return;
            var visible = _section == "library" ? _cards.FirstOrDefault(x => x.Anime.Id == anime.Id)?.Anime : null;
            var latest = _detail?.Id == anime.Id ? _detail : visible;
            if (latest is not null && latest.UserRate != anime.UserRate)
                throw new InvalidOperationException("Прогресс изменился. Откройте редактор повторно.");
            UserRate? updated = null;
            if (change is null) await _services.Shikimori.DeleteRateAsync(anime.UserRate!.Id);
            else updated = await _services.Shikimori.SaveRateAsync(user.Id, anime, change.Status, change.Score, change.Episodes);
            await _services.Cache.ClearAsync();
            if (_services.User?.Id != user.Id) return;
            var changed = anime with { UserRate = updated };
            await ReconcileMutationAsync(user.Id, changed, anime.UserRate?.Episodes > 0 && change?.Episodes == 0);
            ApplyRateChange(changed);
            if (_section == "library" && _browseEntry?.Section != "library") UpdateLibraryRate(changed);
        }
        finally { _progressWrite.Release(); }
    }
}
