using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using WinShikiPlayer.Core;

namespace WinShikiPlayer;

public sealed partial class MainWindow
{
    private sealed record NativeChoice(VideoTranslation Translation, List<VideoTranslation> Options,
        int[] Episodes, Anime365Playback Playback);

    private NativeChoice? _nativeChoice;
    private CancellationTokenSource? _download;
    private sealed record SavedEpisode(DownloadSelection Selection, string Path, long Size, DateTime Modified);
    private SavedEpisode? _savedVideo;

    private DownloadSelection? SelectedDownload()
    {
        if (_usingWeb || _nativeChoice is not { } choice || _playingAnime is not { } anime ||
            _playingEpisode is not { } episode || _playingTranslationId != choice.Translation.Id ||
            EpisodePicker.SelectedItem is not KodikEpisode selected || selected != episode ||
            TranslationPicker.SelectedItem is not KodikTranslation translation || translation.Id != _playingTranslationId ||
            QualityPicker.SelectedItem is not VideoStream stream || !int.TryParse(stream.Quality, out var height) ||
            !choice.Playback.Streams.TryGetValue(height, out var url) || url != stream.Uri || !Anime365VideoClient.CanSave(url))
            return null;
        return new(anime.Id, episode.Season, episode.Number, translation.Id, height, _streamRevision);
    }

    private void ResetEpisodeDownload()
    {
        var pending = _download;
        _download = null;
        _savedVideo = null;
        OpenSavedButton.Visibility = Visibility.Collapsed;
        SaveEpisodeButton.Content = "Сохранить MP4";
        pending?.Cancel();
    }

    private async Task ChooseVideoAsync(Anime anime, WatchEntry start, XamlRoot root, CancellationToken token)
    {
        if (_dialogOpen) return;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var tabs = new RadioButtons { MaxColumns = 3, ItemsSource = new[] { "Kodik", "Anime365", "Shikicinema" },
            SelectedIndex = start.Source switch { "anime365" => 1, "shikicinema" => 2, _ => 0 } };
        var episode = new NumberBox { Header = "Серия", Minimum = 1, Maximum = 100000, Value = start.Episode,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var search = new TextBox { PlaceholderText = "Поиск студии" };
        var kind = new ComboBox { ItemsSource = new[] { "Все переводы", "озвучка", "субтитры", "оригинал" }, SelectedIndex = 0 };
        var host = new ComboBox { Visibility = Visibility.Collapsed };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var retry = new Button { Content = "Обновить список" };
        var list = new ListView { MaxHeight = 230, DisplayMemberPath = "Title" };
        var panel = new StackPanel { Spacing = 8, Width = 390 };
        foreach (var child in new UIElement[] { tabs, episode, search, kind, host, retry, status, list }) panel.Children.Add(child);
        var dialog = new ContentDialog { XamlRoot = root, Title = "Другие переводы", Content = new ScrollViewer { Content = panel },
            PrimaryButtonText = "Смотреть", CloseButtonText = "Отмена", IsPrimaryButtonEnabled = false };
        var preferredHost = start is { Source: "shikicinema", Host.Length: > 0 } ? start.Host : await _services.Store.ReadAsync<string>("shikicinema-host");
        if (token.IsCancellationRequested || _dialogOpen) return;
        var options = new List<VideoTranslation>();
        var loaded = false;
        int number = start.Episode;
        CancellationTokenSource? pending = null;
        void Filter()
        {
            if (!loaded) return;
            var rows = options.Where(x => x.Title.Contains(search.Text.Trim(), StringComparison.OrdinalIgnoreCase)
                && (kind.SelectedIndex <= 0 || Equals(kind.SelectedItem, x.Kind))
                && (tabs.SelectedIndex != 2 || host.SelectedIndex <= 0 || Equals(host.SelectedItem, x.Host))).ToList();
            list.ItemsSource = rows;
            list.SelectedItem = VideoSelection.Match(rows, Source(), start);
            if (list.SelectedItem is null && rows.Count > 0) list.SelectedIndex = 0;
            status.Text = rows.Count == 0 ? "Переводов нет. Проверьте фильтры, серию или источник." : $"Переводов: {rows.Count}";
        }
        string Source() => tabs.SelectedIndex switch { 1 => "anime365", 2 => "shikicinema", _ => "kodik" };
        async Task RefreshAsync()
        {
            pending?.Cancel();
            using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            pending = request;
            var ct = request.Token;
            loaded = false;
            list.ItemsSource = null;
            dialog.IsPrimaryButtonEnabled = false;
            host.Visibility = tabs.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
            dialog.PrimaryButtonText = tabs.SelectedIndex == 2 ? "В браузере" : "Смотреть";
            status.Text = "Загружаем переводы…";
            try
            {
                if (!double.IsFinite(episode.Value) || episode.Value % 1 != 0) { status.Text = "Укажите номер серии"; return; }
                number = (int)episode.Value;
                List<VideoTranslation> result;
                if (tabs.SelectedIndex <= 0)
                {
                    var all = await _services.Kodik.SearchAsync(anime.Id, ct);
                    result = all.Where(x => x.Episodes.Any(y => y.Number == number && y.Season == start.Season))
                        .Select(x => new VideoTranslation(x.Id, x.Kind, "", x.Title, "", x.Episodes[0].Link)).ToList();
                }
                else result = tabs.SelectedIndex == 1 ? await _services.Anime365.SearchAsync(anime.Id, number, ct)
                    : await _services.Shikicinema.SearchAsync(anime.Id, number, ct);
                ct.ThrowIfCancellationRequested();
                options = tabs.SelectedIndex == 2 ? result.Select(x => x with
                {
                    Edition = string.IsNullOrEmpty(x.Edition) ? x.Host : $"{x.Edition} · {x.Host}"
                }).ToList() : result;
                host.ItemsSource = new[] { "Все хостинги" }.Concat(options.Select(x => x.Host).Distinct()).ToList();
                host.SelectedItem = preferredHost;
                if (host.SelectedIndex < 0) host.SelectedIndex = 0;
                loaded = true;
                Filter();
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (Exception) { status.Text = "Источник недоступен. Повторите запрос или выберите другой."; }
            finally { if (pending == request) pending = null; }
        }
        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItem is VideoTranslation;
        search.TextChanged += (_, _) => Filter();
        kind.SelectionChanged += (_, _) => Filter();
        host.SelectionChanged += (_, _) => { if (loaded) { preferredHost = host.SelectedIndex > 0 ? host.SelectedItem as string : ""; Filter(); } };
        tabs.SelectionChanged += async (_, _) => { search.Text = ""; kind.SelectedIndex = 0; await RefreshAsync(); };
        episode.ValueChanged += async (_, _) => await RefreshAsync();
        retry.Click += async (_, _) => await RefreshAsync();
        dialog.Opened += async (_, _) => await RefreshAsync();
        _dialogOpen = true;
        try
        {
            using var registration = token.Register(() => DispatcherQueue.TryEnqueue(dialog.Hide));
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }
        finally { lifetime.Cancel(); _dialogOpen = false; }
        if (token.IsCancellationRequested || list.SelectedItem is not VideoTranslation item) return;
        if (tabs.SelectedIndex == 2) await _services.Store.WriteAsync("shikicinema-host", preferredHost ?? "");
        var season = tabs.SelectedIndex == 0 ? start.Season : 1;
        var position = start.Episode == number && start.Season == season ? start.PositionSeconds : 0;
        if (_playingAnime?.Id == anime.Id && _playingEpisode?.Number == number && _playingEpisode.Season == season && CanUseTimeline)
            position = PlaybackPosition();
        token.ThrowIfCancellationRequested();
        await StartPlaybackAsync(anime, new WatchEntry(anime, number, position, 0, DateTimeOffset.UtcNow, item.Id, season)
            { Source = Source(), Host = item.Host, TranslationKey = VideoSelection.Key(item) });
    }

    private async Task<NativeChoice?> ResolveNativeAsync(Anime anime, WatchEntry entry, CancellationToken ct)
    {
        var choices = await _services.Anime365.SearchAsync(anime.Id, entry.Episode, ct);
        var chosen = VideoSelection.Match(choices, "anime365", entry);
        if (chosen is null && choices.Count > 0)
        {
            var replacement = new ComboBox { ItemsSource = choices, SelectedIndex = 0, MaxWidth = 360 };
            var dialog = new ContentDialog { XamlRoot = _playerWindow?.Content.XamlRoot ?? Root.XamlRoot,
                Title = "Перевод недоступен. Выберите замену", Content = replacement,
                PrimaryButtonText = "Продолжить", CloseButtonText = "Отмена" };
            ct.ThrowIfCancellationRequested();
            using var registration = ct.Register(() => DispatcherQueue.TryEnqueue(dialog.Hide));
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
            chosen = replacement.SelectedItem as VideoTranslation;
        }
        if (chosen is null) throw new InvalidOperationException("Серия пока недоступна на Anime365.");
        var episodes = _nativeChoice is not null && _playingAnime?.Id == anime.Id && _nativeChoice.Episodes.Contains(entry.Episode)
            ? _nativeChoice.Episodes : await _services.Anime365.EpisodesAsync(anime.Id, ct);
        ct.ThrowIfCancellationRequested();
        Anime365Playback playback;
        try { playback = await _services.Anime365.ResolveAsync(chosen.Id, ct); }
        catch (UnauthorizedAccessException)
        {
            ct.ThrowIfCancellationRequested();
            Activate();
            if (!await ConnectAnime365Async()) return null;
            ct.ThrowIfCancellationRequested();
            playback = await _services.Anime365.ResolveAsync(chosen.Id, ct);
        }
        return new(chosen, choices, episodes, playback);
    }

    private async void OtherTranslations_Click(object sender, RoutedEventArgs args)
    {
        PlayerMoreFlyout.Hide();
        if (_playingAnime is not { } anime || _playingEpisode is not { } episode) return;
        await RunAsync(() => ChooseVideoAsync(anime, CurrentEntry(anime, episode, PlaybackPosition(), 0),
            PlayerView.XamlRoot, _playCts?.Token ?? _lifetime.Token));
    }

    private void ShareEpisode_Click(object sender, RoutedEventArgs args)
    {
        PlayerMoreFlyout.Hide();
        if (_playingAnime is not { } anime || _playingEpisode is not { } episode) return;
        var time = sender is Button { Tag: "time" } && CanUseTimeline ? $" · {PlayerTimeline.Time(PlaybackPosition())}" : "";
        var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
        data.SetText($"{anime.Title} · {episode.Label}{time}\n{_services.Settings.ShikimoriHost}/animes/{anime.Id}");
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
        PlayerStatus.Text = "Ссылка скопирована";
    }

    private async void SaveEpisode_Click(object sender, RoutedEventArgs args)
    {
        PlayerMoreFlyout.Hide();
        if (_download is not null) { _download.Cancel(); return; }
        if (SelectedDownload() is not { } selection || _playerWindow is null) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _download = request;
        bool Current() => ReferenceEquals(_download, request) && SelectedDownload() == selection;
        SaveEpisodeButton.Content = "Отменить загрузку";
        try
        {
            var picker = new FileSavePicker(_playerWindow.AppWindow.Id)
            {
                SuggestedFileName = $"Anime365-{selection.AnimeId}-{selection.Episode}-{selection.TranslationId}-{selection.Height}p"
            };
            picker.FileTypeChoices.Add("MP4", new List<string> { ".mp4" });
            if (await picker.PickSaveFileAsync() is not { } file || !Current()) return;
            request.Token.ThrowIfCancellationRequested();
            PlayerStatus.Text = "Скачивание и проверка MP4…";
            await _services.Anime365.SaveAsync(selection.TranslationId, selection.Height, file.Path, request.Token, Current);
            if (!Current() || request.IsCancellationRequested) return;
            var info = new FileInfo(file.Path);
            _savedVideo = new(selection, file.Path, info.Length, info.LastWriteTimeUtc);
            OpenSavedButton.Visibility = Visibility.Visible;
            PlayerStatus.Text = "Файл проверен. Откройте его в меню «Ещё».";
        }
        catch (OperationCanceledException) { if (Current()) PlayerStatus.Text = "Загрузка отменена."; }
        catch (Exception) { if (Current()) PlayerStatus.Text = "Не удалось сохранить MP4. Проверьте подписку, качество и папку."; }
        finally
        {
            if (ReferenceEquals(_download, request))
            {
                _download = null;
                SaveEpisodeButton.Content = "Сохранить MP4";
            }
        }
    }

    private async void OpenSaved_Click(object sender, RoutedEventArgs args)
    {
        PlayerMoreFlyout.Hide();
        if (_savedVideo is not { } saved || SelectedDownload() != saved.Selection) return;
        bool Current() => ReferenceEquals(saved, _savedVideo) && SelectedDownload() == saved.Selection;
        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(saved.Path);
            if (!Current()) return;
            var info = new FileInfo(saved.Path);
            if (!file.FileType.Equals(".mp4", StringComparison.OrdinalIgnoreCase) || !info.Exists ||
                info.Length != saved.Size || info.LastWriteTimeUtc != saved.Modified) throw new InvalidDataException();
            if (!await Windows.System.Launcher.LaunchFileAsync(file) && Current())
                PlayerStatus.Text = "Не удалось запустить внешний плеер.";
        }
        catch (Exception)
        {
            if (!Current()) return;
            _savedVideo = null;
            OpenSavedButton.Visibility = Visibility.Collapsed;
            PlayerStatus.Text = "Сохранённый файл недоступен или изменён.";
        }
    }
}
