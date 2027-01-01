using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.Media.Core;
using Windows.Media.Playback;
using WinShikiPlayer.Core;

namespace WinShikiPlayer;

public sealed partial class MainWindow
{
    private MediaPlayer? _mediaPlayer;
    private WebView2? _webView;
    private DispatcherTimer? _progressTimer;
    private CancellationTokenSource? _playCts;
    private CancellationTokenSource? _openPlayerCts;
    private Anime? _playingAnime;
    private KodikEpisode? _playingEpisode;
    private ResolvedVideo? _resolved;
    private WatchEntry? _resume;
    private bool _changingPickers;
    private bool _usingWeb;
    private readonly SemaphoreSlim _progressWrite = new(1, 1);
    private bool _markedWatched;
    private double _pendingPosition;
    private int _playingTranslationId;
    private readonly StreamRecovery _streamRecovery = new();
    private long _streamRevision;
    private Action? _detachStreamEvents;
    private bool _streamReady;
    private bool CanUseTimeline => _streamReady && !_preparingPlayback && !_usingWeb;
    private EpisodeAutoSkip _autoSkip = new();
    private string _playerPreferredQuality = "auto";
    private readonly Dictionary<string, EpisodeProgress> _diagnosticProgress = [];

    private async Task StartPlaybackAsync(Anime anime, WatchEntry? resume)
    {
        ResetEpisodeDownload();
        _openPlayerCts?.Cancel(); _openPlayerCts?.Dispose();
        _openPlayerCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var ct = _openPlayerCts.Token;
        if (_playingAnime is null) PlayerStatus.Text = "Ищем озвучки…";
        if (resume?.Anime.Id != anime.Id) resume = null;
        if (resume is null && (await _services.History.LoadAsync()).FirstOrDefault(x => x.Anime.Id == anime.Id)
            is { Source: "anime365" or "shikicinema" } saved)
            resume = PlaybackStart.Select(anime, saved).ToWatchEntry(anime) with
                { Source = saved.Source, Host = saved.Host, TranslationKey = saved.TranslationKey };
        ct.ThrowIfCancellationRequested();
        if (resume?.Source == "shikicinema")
        {
            var links = await _services.Shikicinema.SearchAsync(anime.Id, resume.Episode, ct);
            ct.ThrowIfCancellationRequested();
            if (VideoSelection.Match(links, resume.Source, resume) is not { } link)
            {
                await ChooseVideoAsync(anime, resume, Root.XamlRoot, ct);
                return;
            }
            OpenBrowser(link.Url);
            _mediaPlayer?.Pause();
            await _services.History.SaveAsync(resume with { TranslationId = link.Id, TranslationKey = VideoSelection.Key(link),
                Host = link.Host, UpdatedAt = DateTimeOffset.UtcNow, PositionSeconds = 0 });
            return;
        }
        NativeChoice? native = null;
        List<KodikTranslation> translations;
        if (resume?.Source == "anime365")
        {
            native = await ResolveNativeAsync(anime, resume, ct);
            if (native is null) { _playerWindow?.Activate(); return; }
            resume = resume with { TranslationId = native.Translation.Id, Season = 1 };
            // The picker uses the catalog's episode model. Only ResolveNativeAsync obtains actual stream URLs.
            translations = native.Options.Select(x => new KodikTranslation(x.Id, x.Title,
                native.Episodes.Select(n => new KodikEpisode(1, n, x.Url)).ToList()) { Kind = x.Kind }).ToList();
        }
        else translations = await _services.Kodik.SearchAsync(anime.Id, ct);
        ct.ThrowIfCancellationRequested();
        if (translations.Count == 0) throw new InvalidOperationException("Для этого тайтла в Kodik пока нет доступных серий.");
        if (resume is null)
        {
            var history = (await _services.History.LoadAsync()).FirstOrDefault(x => x.Anime.Id == anime.Id);
            var desired = PlaybackStart.Select(anime, history);
            var preferred = desired.PreferredTranslation(translations);
            resume = preferred is null ? null : PlaybackStart.Select(anime, history, preferred).ToWatchEntry(anime, preferred);
            if (resume is null) throw new InvalidOperationException("Нет доступных источников.");
        }
        var requested = new PlaybackStart(resume.Episode, resume.Season, resume.PositionSeconds, resume.TranslationId);
        var translation = translations.FirstOrDefault(x => (resume.TranslationId == 0 || x.Id == resume.TranslationId)
                && x.Episodes.Any(ep => ep.Number == resume.Episode && ep.Season == resume.Season))
            ?? (resume.TranslationId == 0 ? translations.FirstOrDefault(x => requested.FindEpisode(x.Episodes) is not null) : null);
        if (translation is null)
        {
            await ChooseVideoAsync(anime, resume, _playerWindow?.Content.XamlRoot ?? Root.XamlRoot, ct);
            return;
        }
        ct.ThrowIfCancellationRequested();
        var same = _playingAnime?.Id == anime.Id && _playingEpisode?.Number == resume.Episode && _playingEpisode.Season == resume.Season;
        ResolvedVideo? prepared = null;
        if (native is null && _playingEpisode is not null && requested.FindEpisode(translation.Episodes) is { } target)
            prepared = await _services.Resolver.ResolveAsync(target.Link, ct);
        ct.ThrowIfCancellationRequested();
        var paused = same && CanUseTimeline && _mediaPlayer?.PlaybackSession.PlaybackState == MediaPlaybackState.Paused;
        if (same && CanUseTimeline) resume = resume with { PositionSeconds = PlaybackPosition() };
        await StopPlaybackAsync(closeWindow: false);
        ct.ThrowIfCancellationRequested();
        _nativeChoice = native;
        _pauseAfterOpen = paused;
        WebPlayerButton.Visibility = native is null ? Visibility.Visible : Visibility.Collapsed;
        _playingAnime = anime; _resume = resume;
        _playerPreferredQuality = _services.Settings.PreferredQuality;
        _changingPickers = true;
        try
        {
            TranslationPicker.ItemsSource = translations;
            TranslationPicker.SelectedItem = translation;
            SetEpisodes();
        }
        finally { _changingPickers = false; }
        _mediaPlayer ??= CreateMediaPlayer();
        NativePlayer.SetMediaPlayer(_mediaPlayer);
        _progressTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _progressTimer.Tick -= Progress_Tick; _progressTimer.Tick += Progress_Tick; _progressTimer.Start();
        OpenPlayerWindow();
        StartPlayerChrome();
        await PlaySelectedAsync(true, prepared);
    }

    private bool _pauseAfterOpen;
    private double? _seekTarget;
    private double PlaybackPosition()
    {
        var actual = _mediaPlayer?.PlaybackSession.Position.TotalSeconds ?? 0;
        if (_seekTarget is { } target && Math.Abs(actual - target) < 1) _seekTarget = null;
        return _seekTarget ?? actual;
    }
    private WatchEntry CurrentEntry(Anime anime, KodikEpisode ep, double position, double duration) =>
        new(anime, ep.Number, position, duration, DateTimeOffset.UtcNow, _playingTranslationId, ep.Season)
        {
            Source = _nativeChoice is null ? "kodik" : "anime365",
            TranslationKey = _nativeChoice is null ? "" : VideoSelection.Key(_nativeChoice.Translation),
            Host = ep.Link.Host
        };

    private MediaPlayer CreateMediaPlayer() => new()
    {
        AutoPlay = true, Volume = _services.Settings.PlayerVolume, IsMuted = _playerDiagnostic
    };

    private void DetachStream()
    {
        _streamReady = false;
        _streamRevision++;
        _seekTarget = null;
        _detachStreamEvents?.Invoke();
        _detachStreamEvents = null;
        if (_mediaPlayer is not null) _mediaPlayer.Source = null;
    }

    private void AttachStreamEvents(MediaPlayer player)
    {
        // A callback queued by the previous source can run after Source has changed.
        var revision = _streamRevision;
        bool IsCurrent() => revision == _streamRevision && !_usingWeb && _playingEpisode is not null;
        void Opened(MediaPlayer sender, object args) => DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsCurrent() || _streamReady) return;
            var duration = player.PlaybackSession.NaturalDuration.TotalSeconds;
            if (_pendingPosition > 0 && _pendingPosition < duration - 5)
            {
                _seekTarget = _pendingPosition;
                player.PlaybackSession.Position = TimeSpan.FromSeconds(_pendingPosition);
            }
            _pendingPosition = 0;
            if (_pauseAfterOpen) player.Pause();
            _pauseAfterOpen = false;
            player.PlaybackSession.PlaybackRate = _playerSpeed;
            _streamReady = true; _preparingPlayback = false; PlayerStatus.Text = "";
        });
        void Failed(MediaPlayer sender, MediaPlayerFailedEventArgs args) => DispatcherQueue.TryEnqueue(async () =>
        {
            if (IsCurrent()) await RunAsync(() => RecoverStreamAsync(args.ErrorMessage));
        });
        void Ended(MediaPlayer sender, object args) => DispatcherQueue.TryEnqueue(async () =>
        {
            if (IsCurrent() && CanUseTimeline) await RunAsync(HandleEpisodeEndedAsync);
        });
        void Seeked(MediaPlaybackSession session, object args) => DispatcherQueue.TryEnqueue(async () =>
        {
            if (!IsCurrent() || _seekTarget is not { } target || Math.Abs(session.Position.TotalSeconds - target) > 2) return;
            _seekTarget = null;
            await RunAsync(SaveProgressAsync);
        });
        player.PlaybackSession.SeekCompleted += Seeked;
        player.MediaOpened += Opened;
        player.MediaFailed += Failed;
        player.MediaEnded += Ended;
        _detachStreamEvents = () =>
        {
            player.PlaybackSession.SeekCompleted -= Seeked;
            player.MediaOpened -= Opened;
            player.MediaFailed -= Failed;
            player.MediaEnded -= Ended;
        };
    }

    private void SetEpisodes()
    {
        if (TranslationPicker.SelectedItem is not KodikTranslation translation) return;
        var current = _playingEpisode;
        var desired = new PlaybackStart(current?.Number ?? _resume?.Episode ?? 1, current?.Season ?? _resume?.Season ?? 1);
        var selected = desired.FindEpisode(translation.Episodes) ?? throw new InvalidOperationException($"Эпизод {desired.Episode} недоступен в озвучке «{translation.Title}».");
        EpisodePicker.ItemsSource = translation.Episodes; EpisodePicker.SelectedItem = selected;
    }

    private Task PlaySelectedAsync() => PlaySelectedAsync(false, null);
    private async Task PlaySelectedAsync(bool initial, ResolvedVideo? prepared)
    {
        if (_playingAnime is not { } anime || EpisodePicker.SelectedItem is not KodikEpisode episode) return;
        if (!initial) ResetEpisodeDownload();
        var translation = TranslationPicker.SelectedItem as KodikTranslation;
        if (!initial && _nativeChoice is { } native && translation is not null)
        {
            var option = native.Options.First(x => x.Id == translation.Id);
            var prior = _playingEpisode;
            _resume = null;
            try
            {
                await StartPlaybackAsync(anime, new WatchEntry(anime, episode.Number, 0, 0, DateTimeOffset.UtcNow,
                    prior?.Number == episode.Number ? option.Id : 0) { Source = "anime365", TranslationKey = VideoSelection.Key(option) });
            }
            finally
            {
                if (ReferenceEquals(_nativeChoice, native))
                {
                    _changingPickers = true;
                    try
                    {
                        TranslationPicker.SelectedItem = TranslationPicker.Items.Cast<KodikTranslation>().First(x => x.Id == _playingTranslationId);
                        SetEpisodes();
                    }
                    finally { _changingPickers = false; }
                }
            }
            return;
        }
        var wasPlaying = _mediaPlayer?.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;
        if (!initial) _pauseAfterOpen = !wasPlaying && CanUseTimeline && _playingEpisode?.Number == episode.Number && _playingEpisode.Season == episode.Season;
        _playCts?.Cancel(); _playCts = new(); var ct = _playCts.Token;
        var resume = _resume; _resume = null;
        _preparingPlayback = true;
        PlayerStatus.Text = "Загрузка потока…"; RevealPlayerChrome();
        if (_playingEpisode is null) { PlayerTitle.Text = anime.Title; PlayerEpisodeLabel.Text = $"ЭП {episode.Number:00}"; }
        try
        {
            _mediaPlayer?.Pause();
            await SaveProgressAsync();
            ct.ThrowIfCancellationRequested();
            var position = resume is not null && resume.Episode == episode.Number && resume.Season == episode.Season ? resume.PositionSeconds : 0;
            if (position <= 1)
            {
                var key = $"{anime.Id}:{episode.Season}:{episode.Number}";
                var point = _playerDiagnostic ? _diagnosticProgress.GetValueOrDefault(key) : await _services.Progress.FindAsync(anime.Id, episode.Season, episode.Number);
                if (point is { Completed: false }) position = point.Position;
            }
            var resolved = prepared ?? (_nativeChoice is { } choice
                ? new ResolvedVideo(choice.Playback.Streams.Select(x => new VideoStream(x.Key.ToString(), x.Value)).ToList(), null, null)
                : await (_prefetch?.TakeAsync(episode.Link, ct) ?? Task.FromResult<ResolvedVideo?>(null))
                ?? await _services.Resolver.ResolveAsync(episode.Link, ct));
            ct.ThrowIfCancellationRequested();
            // Commit only after resolution succeeds: a failed studio/episode
            // request must leave the previous picture, position and source intact.
            _webView?.Close(); _webView = null; WebPlayerHost.Children.Clear();
            WebPlayerHost.Visibility = Visibility.Collapsed; NativePlayer.Visibility = Visibility.Visible; _usingWeb = false;
            _playingEpisode = episode; _playingTranslationId = translation?.Id ?? 0;
            _autoHandled = _locallyComplete = _markedWatched = false; _pendingPosition = position; _resolved = resolved;
            ResetSubtitles();
            _changingPickers = true;
            try { QualityPicker.ItemsSource = resolved.Streams; QualityPicker.SelectedItem = resolved.Streams.FirstOrDefault(x => x.Quality == _playerPreferredQuality) ?? resolved.Streams[0]; }
            finally { _changingPickers = false; }
            PlayerTitle.Text = anime.Title; PlayerEpisodeLabel.Text = $"ЭП {episode.Number:00}";
            if (_playerWindow is not null) _playerWindow.Title = $"{anime.Title} — {episode.Label} · WinShikiPlayer";
            SetStream((VideoStream)QualityPicker.SelectedItem);
            await InitializeSubtitlesAsync();
            if (_nativeChoice?.Playback.SubtitlesUri is { } uri)
            {
                var track = _nativeChoice.Translation;
                var candidate = new SubtitleCandidate(track.Id, track.Language, track.Title, uri, uri, track.Author);
                SubtitlePicker.Items.Add(candidate);
                SubtitlePicker.SelectedItem = candidate;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (ct.IsCancellationRequested) return;
            _preparingPlayback = false;
            if (_playingEpisode is { } previous)
            {
                _changingPickers = true;
                try
                {
                    TranslationPicker.SelectedItem = TranslationPicker.Items.Cast<KodikTranslation>().FirstOrDefault(x => x.Id == _playingTranslationId);
                    SetEpisodes(); EpisodePicker.SelectedItem = previous;
                }
                finally { _changingPickers = false; }
                if (wasPlaying && !_usingWeb) _mediaPlayer?.Play();
                PlayerStatus.Text = "Не удалось загрузить выбранный поток. Текущее воспроизведение сохранено.";
            }
            else PlayerStatus.Text = ex is System.Net.Http.HttpRequestException ? "Не удалось подключиться к Kodik. Повторите загрузку в меню «Ещё»." : ex.Message;
        }
    }

    private void SetStream(VideoStream stream, bool resetRecovery = true)
    {
        if (_mediaPlayer is null) return;
        ResetEpisodeDownload();
        var source = MediaSource.CreateFromUri(stream.Uri);
        DetachStream();
        _preparingPlayback = true;
        if (resetRecovery)
        {
            _streamRecovery.Reset();
            _autoSkip = new();
        }
        AttachStreamEvents(_mediaPlayer);
        _mediaPlayer.Source = source;
        _mediaPlayer.Play();
    }
    private async Task RecoverStreamAsync(string error)
    {
        if (_playingAnime is null || _usingWeb || _preparingPlayback && _streamReady ||
            QualityPicker.SelectedItem is not VideoStream current) return;
        if (_streamReady) _pendingPosition = PlaybackPosition();
        _streamReady = false;
        _preparingPlayback = false;
        var revision = _streamRevision; var ct = _playCts?.Token ?? default;
        var recovery = _streamRecovery.Next(current, _resolved?.Streams ?? []);
        if (recovery is null)
        {
            PlayerStatus.Text = "Поток недоступен. Повторите загрузку или выберите другой перевод в меню «Ещё».";
            RevealPlayerChrome();
            return;
        }
        if (recovery.Delay > TimeSpan.Zero) await Task.Delay(recovery.Delay, ct);
        if (ct.IsCancellationRequested || _streamRevision != revision || _playingAnime is null || _usingWeb) return;
        if (recovery.Fallback)
        {
            _changingPickers = true; try { QualityPicker.SelectedItem = recovery.Stream; } finally { _changingPickers = false; }
            PlayerStatus.Text = $"Пробуем качество {recovery.Stream.Quality}…";
        }
        else PlayerStatus.Text = "Повторное подключение к потоку…";
        SetStream(recovery.Stream, resetRecovery: false);
    }

    private async void Translation_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_changingPickers || _playingAnime is null) return;
        await RunAsync(async () =>
        {
            if (_playingEpisode is { } current && TranslationPicker.SelectedItem is KodikTranslation selected && new PlaybackStart(current.Number, current.Season).FindEpisode(selected.Episodes) is null)
            {
                _changingPickers = true;
                try { TranslationPicker.SelectedItem = (TranslationPicker.ItemsSource as IEnumerable<KodikTranslation>)?.FirstOrDefault(x => x.Id == _playingTranslationId); }
                finally { _changingPickers = false; }
                await ChooseVideoAsync(_playingAnime, CurrentEntry(_playingAnime, current, PlaybackPosition(), 0),
                    PlayerView.XamlRoot, _playCts?.Token ?? _lifetime.Token);
                return;
            }
            _prefetch?.Reset();
            if (CanUseTimeline && _playingEpisode is { } ep && _mediaPlayer is not null)
                _resume = new(_playingAnime, ep.Number, PlaybackPosition(), 0, DateTimeOffset.UtcNow, Season: ep.Season);
            _changingPickers = true; try { SetEpisodes(); } finally { _changingPickers = false; }
            await PlaySelectedAsync();
        });
    }
    private async void Episode_Changed(object sender, SelectionChangedEventArgs e)
    { if (!_changingPickers && _playingAnime is not null) await RunAsync(PlaySelectedAsync); }
    private void Quality_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_changingPickers || _usingWeb || _preparingPlayback || QualityPicker.SelectedItem is not VideoStream stream || _mediaPlayer is null) return;
        if (CanUseTimeline) _pendingPosition = PlaybackPosition();
        _pauseAfterOpen = _mediaPlayer.PlaybackSession.PlaybackState == MediaPlaybackState.Paused;
        _playerPreferredQuality = stream.Quality;
        if (!_playerDiagnostic) _services.Settings.PreferredQuality = stream.Quality;
        SetStream(stream);
    }

    private async void Progress_Tick(object? sender, object e)
    {
        await RunAsync(async () =>
        {
            if (!CanUseTimeline || _mediaPlayer is null || _playingEpisode is null) return;
            var session = _mediaPlayer.PlaybackSession;
            var position = PlaybackPosition();
            var duration = session.NaturalDuration.TotalSeconds;
            var revision = _streamRevision;
            if (_services.Settings.AutoSkipChapters && session.PlaybackState == MediaPlaybackState.Playing)
            {
                if (_autoSkip.TakeTarget(position, duration, _resolved?.Opening, _resolved?.Ending) is { } target) SeekPlayer(target);
            }
            await SaveProgressAsync();
            if (CanUseTimeline && _streamRevision == revision && duration > 0 && position / duration >= VideoSelection.WatchedThreshold)
                await MarkWatchedAsync();
        });
    }

    private async Task SaveProgressAsync()
    {
        if (!_streamReady || _usingWeb || _playingAnime is null || _playingEpisode is null || _mediaPlayer is null) return;
        var position = PlaybackPosition();
        var duration = _mediaPlayer.PlaybackSession.NaturalDuration.TotalSeconds;
        if (position < 1 || duration <= 0) return;
        var entry = CurrentEntry(_playingAnime, _playingEpisode, position, duration);
        var point = EpisodeProgress.From(entry);
        if (_playerDiagnostic) { _diagnosticProgress[point.Key] = point; return; }
        var completed = _locallyComplete;
        if (completed) entry = entry with { PositionSeconds = duration };
        await _progressWrite.WaitAsync();
        try
        {
            if (!completed) await _services.Progress.SaveAsync(point);
            if (_playingAnime?.Id == entry.Anime.Id) entry = entry with { Anime = _playingAnime };
            await _services.History.SaveAsync(entry);
        }
        finally { _progressWrite.Release(); }
    }

    // Called while holding _progressWrite, including from the episode context menu.
    private async Task<UserRate?> SyncEpisodesAsync(int userId, Anime anime, int episode, bool manual, CancellationToken ct)
    {
        if (_services.User?.Id != userId) return null;
        if (!_services.Settings.KeepEpisodeGaps)
        {
            var result = await _services.Shikimori.MarkEpisodeWatchedAsync(userId, anime, episode, ct);
            await ReconcileMutationAsync(userId, anime with { UserRate = result });
            return result;
        }
        _progressVersion++;
        var all = await ReadPendingAsync(userId);
        var pending = all.GetValueOrDefault(anime.Id)?.Reconcile(anime.UserRate).Episodes ?? [];
        var watched = anime.UserRate?.Episodes ?? 0;
        if (!manual && episode > watched) pending.Add(episode);
        var target = VideoSelection.Contiguous(manual ? Math.Max(episode, watched) : watched, pending);
        if (pending.Count > 0 && !manual)
        {
            all[anime.Id] = new(anime.UserRate?.Id, watched, pending);
            await _services.Store.WriteAsync(PendingKey(userId), all);
        }
        ct.ThrowIfCancellationRequested();
        if (target <= watched || _services.User?.Id != userId) return null;
        var rate = await _services.Shikimori.MarkEpisodeWatchedAsync(userId, anime, target, ct);
        pending.RemoveWhere(x => x <= rate.Episodes);
        if (pending.Count == 0) all.Remove(anime.Id);
        else all[anime.Id] = new(rate.Id, rate.Episodes, pending);
        await _services.Store.WriteAsync(PendingKey(userId), all);
        _completedEpisodes[anime.Id] = pending;
        if (_detail?.Id == anime.Id) _detailLocalEpisodes?.IntersectWith(pending);
        return rate;
    }

    private bool _locallyComplete, _autoHandled;
    private async Task MarkWatchedAsync(bool manual = false)
    {
        if (_playerDiagnostic || _markedWatched || !manual && _autoHandled || _playingAnime is not { } anime || _playingEpisode is not { } episode) return;
        var duration = Math.Max(2, _usingWeb ? 0 : _mediaPlayer?.PlaybackSession.NaturalDuration.TotalSeconds ?? 0);
        var entry = CurrentEntry(anime, episode, duration, duration);
        var accountId = _services.User?.Id;
        _markedWatched = true;
        await _progressWrite.WaitAsync();
        try
        {
            await _services.Progress.SaveAsync(EpisodeProgress.From(entry));
            await _services.History.SaveAsync(entry);
            if (_playingEpisode == episode) _locallyComplete = true;
            if (!_services.Auth.IsSignedIn && _detail?.Id == anime.Id)
            {
                _detailLocalEpisodes?.Add(episode.Number);
                _refreshDetailRate?.Invoke();
            }
            if (_playingAnime?.Id != anime.Id || _playingEpisode != episode) return;
            if (_playingAnime?.Id == anime.Id) anime = _playingAnime;
            if (!_services.Auth.IsSignedIn || _services.User?.Id != accountId || !VideoSelection.ShouldSync(_services.Settings.ProgressSync, anime.UserRate != null, manual))
            {
                if (_playingEpisode == episode)
                {
                    _autoHandled = true;
                    _markedWatched = manual;
                    PlayerStatus.Text = "Просмотр сохранён на этом компьютере ✓";
                }
                return;
            }
            var user = await CurrentUserAsync();
            var rate = await SyncEpisodesAsync(user.Id, anime, episode.Number, manual, _lifetime.Token);
            if (rate is null)
            {
                if (_detail?.Id == anime.Id && _services.User?.Id == user.Id)
                {
                    _detailLocalEpisodes?.Add(episode.Number);
                    _refreshDetailRate?.Invoke();
                }
                if (_playingEpisode == episode)
                {
                    _autoHandled = true;
                    _markedWatched = false;
                    PlayerStatus.Text = "Просмотр сохранён локально";
                }
                return;
            }
            if (_services.User?.Id != user.Id) return;
            if (rate != anime.UserRate)
            {
                anime = anime with { UserRate = rate };
                ApplyRateChange(anime);
                await _services.History.SaveAsync(entry with { Anime = anime });
                await _services.Cache.ClearAsync();
            }
            if (_playingEpisode == episode) PlayerStatus.Text = "Просмотр синхронизирован с Shikimori ✓";
        }
        catch
        {
            if (_playingEpisode == episode)
            {
                _markedWatched = false;
                PlayerStatus.Text = "Ошибка синхронизации. Повторите отметку в меню «Ещё».";
            }
            throw;
        }
        finally { _progressWrite.Release(); }
    }

    private async Task NextEpisodeAsync()
    {
        if (_preparingPlayback) return;
        if (NextAvailableEpisode() is { } next)
        {
            _changingPickers = true; EpisodePicker.SelectedItem = next; _changingPickers = false;
            await PlaySelectedAsync();
        }
        else PlayerStatus.Text = "Это последняя доступная серия.";
    }
    private async Task HandleEpisodeEndedAsync()
    {
        if (_playingAnime is null || !CanUseTimeline) return;
        var revision = _streamRevision;
        await SaveProgressAsync();
        if (_streamRevision != revision || !CanUseTimeline) return;
        try { await MarkWatchedAsync(); }
        catch (Exception) { PlayerStatus.Text = "Не удалось синхронизировать просмотр. Повторите отметку в меню «Ещё»."; }
        if (_streamRevision == revision && CanUseTimeline && _services.Settings.AutoNext) await NextEpisodeAsync();
    }
    private KodikEpisode? NextAvailableEpisode() => _playingEpisode is { } current
        ? EpisodePicker.Items.Cast<KodikEpisode>().FirstOrDefault(x => x.Season == current.Season && x.Number == current.Number + 1)
        : null;
    private async void NextEpisode_Click(object sender, RoutedEventArgs e) => await RunAsync(NextEpisodeAsync);
    private async void MarkWatched_Click(object sender, RoutedEventArgs e) { PlayerMoreFlyout.Hide(); await RunAsync(() => MarkWatchedAsync(true)); }
    private void SkipOpening_Click(object sender, RoutedEventArgs e)
    { SkipActiveChapter(); }
    private void SkipEnding_Click(object sender, RoutedEventArgs e)
    { SkipActiveChapter(); }
    private void SkipActiveChapter()
    { if (_mediaPlayer is { } player && PlayerTimeline.SkipTarget(player.PlaybackSession.Position.TotalSeconds, player.PlaybackSession.NaturalDuration.TotalSeconds, _resolved?.Opening, _resolved?.Ending) is { } target) SeekPlayer(target); }
    private async void ClosePlayer_Click(object sender, RoutedEventArgs e)
    {
        await RunAsync(ReturnToAnimeAsync);
    }
    private async Task ReturnToAnimeAsync()
    {
        var anime = _playingAnime;
        await StopPlaybackAsync();
        Activate();
        if (anime is not null) await ShowDetailAsync(anime); else await LoadSectionAsync();
    }

    private async Task StopPlaybackAsync(bool closeWindow = true)
    {
        ResetEpisodeDownload();
        if (closeWindow) _openPlayerCts?.Cancel();
        _playerChoiceFlyout?.Hide(); PlayerSubtitlesFlyout.Hide(); PlayerMoreFlyout.Hide();
        _playCts?.Cancel(); _progressTimer?.Stop();
        _preparingPlayback = true;
        await SaveProgressAsync();
        DetachStream();
        _chromeTimer?.Stop();
        _adjustingVolume = false; _volumePointerId = null;
        if (_mediaPlayer is not null)
        {
            _services.Settings.PlayerVolume = _mediaPlayer.Volume;
            _services.Settings.PlayerSpeed = _playerSpeed;
            await PersistPlayerPreferencesAsync();
        }
        ResetSubtitles();
        _streamRecovery.Reset();
        _prefetch?.Reset(); _preparingPlayback = false; PlayerBuffering.IsActive = false;
        _webView?.Close(); _webView = null; WebPlayerHost.Children.Clear();
        _nativeChoice = null;
        _playingAnime = null; _playingEpisode = null; _playingTranslationId = 0; _resolved = null; _resume = null; _usingWeb = false;
        PlayerView.Visibility = Visibility.Collapsed;
        if (closeWindow) ClosePlayerWindow();
    }

    private async void WebPlayer_Click(object sender, RoutedEventArgs e)
    {
        PlayerMoreFlyout.Hide();
        await RunAsync(async () =>
        {
            if (_playingEpisode is not { } episode || _nativeChoice is not null) return;
            await SaveProgressAsync();
            _playCts?.Cancel();
            _prefetch?.Reset();
            _mediaPlayer?.Pause(); _usingWeb = true;
            NativePlayer.Visibility = Visibility.Collapsed; WebPlayerHost.Visibility = Visibility.Visible;
            SkipOpening.Visibility = Visibility.Collapsed;
            SkipEnding.Visibility = Visibility.Collapsed; CenterPlay.Visibility = Visibility.Collapsed;
            if (_webView is not null) return;
            _webView = new WebView2(); WebPlayerHost.Children.Add(_webView);
            var environment = await CoreWebView2Environment.CreateWithOptionsAsync("",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinShikiPlayer", "WebView2"), new CoreWebView2EnvironmentOptions());
            await _webView.EnsureCoreWebView2Async(environment);
            if (!_usingWeb || _playingEpisode != episode) return;
            _webView.CoreWebView2.NewWindowRequested += (_, args) => args.Handled = true;
            _webView.CoreWebView2.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            _webView.CoreWebView2.DownloadStarting += (_, args) => args.Cancel = true;
            // Kodik explicitly rejects top-level navigation (isIframe()).
            // Host its public embed in a frame, as a regular embedding site does.
            var source = System.Net.WebUtility.HtmlEncode(episode.Link.AbsoluteUri);
            _webView.NavigateToString($"<!doctype html><html><head><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><style>html,body{{margin:0;width:100%;height:100%;background:#000;overflow:hidden}}iframe{{position:absolute;inset:0;width:100%;height:100%;border:0}}</style></head><body><iframe src=\"{source}\" allow=\"autoplay; fullscreen; picture-in-picture\" allowfullscreen></iframe></body></html>");
            PlayerStatus.Text = "Веб-плеер · отметьте просмотр вручную; позиция не синхронизируется";
        });
    }
    private void Fullscreen_Click(object sender, RoutedEventArgs e) => SetFullscreen(_playerWindow?.AppWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen);
}
