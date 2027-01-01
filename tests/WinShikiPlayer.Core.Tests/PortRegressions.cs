using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WinShikiPlayer.Core;

internal static class PortRegressions
{
    public static async Task Genres()
    {
        var store = CreateStore();
        const string key = "filters-search";
        await store.WriteAsync(key, JsonNode.Parse("""{"genres":[1],"excluded_genres":[2],"excluded_kinds":["movie"]}"""));
        var old = (await store.ReadAsync<CatalogFilters>(key))!;
        NamedItem[] legacy = [new(1, "Action", null), new(2, "Comedy", null)];
        NamedItem[] current = [new(1, "Comedy", null), new(8, "Action", null)];
        Check(!old.GenresV2 && old.Genres.SequenceEqual([1]), "Legacy filter schema was not detected");
        Check(old.TryMigrateGenres([], current) is null && old.TryMigrateGenres(legacy, []) is null &&
            old.TryMigrateGenres(legacy, [.. current, new(9, "Action", null)]) is null, "Incomplete or ambiguous genres were accepted");
        Check((await store.ReadAsync<CatalogFilters>(key))!.Genres.SequenceEqual([1]), "Failed migration changed saved IDs");
        var migrated = old.TryMigrateGenres(legacy, current)!;
        Check(migrated.GenresV2 && migrated.Genres.SequenceEqual([8]) && migrated.ExcludedGenres.SequenceEqual([1]), "REST IDs were reinterpreted instead of mapped");
        await store.WriteAsync(key, migrated);
        var reloaded = (await store.ReadAsync<CatalogFilters>(key))!;
        Check(ReferenceEquals(reloaded, reloaded.TryMigrateGenres([], [])), "Reload tried to migrate again");
        foreach (var section in new[] { "catalog", "releases", "search" })
        {
            var query = reloaded.BrowseQuery(section, 1);
            Check(query["genre_v2"] == "8,!1" && !query.ContainsKey("genre") && query["kind"] == "!movie", "Exclusions missing from request");
        }
        var anime = new Anime { Kind = "tv", Genres = [new(8, "Action", null)] };
        Check(reloaded.Matches(anime) && !reloaded.Matches(anime with { Kind = "movie" }) &&
            !reloaded.Matches(anime with { Genres = [.. anime.Genres, new(1, "Comedy", null)] }), "Library ignored migrated exclusions");
    }

    public static async Task DirectorySearch()
    {
        const string host = "https://shikimori.one";
        var profile = JsonSerializer.Deserialize<UserProfile>(
            """{"id":42,"nickname":"Test Name","url":"https://shikimori.me/Test%20Name"}""", JsonDefaults.Options)!;
        Check(profile.FriendshipUri(host, 42, null)?.AbsoluteUri == host + "/Test+Name", "Profile mirror or spaces lost");
        Check((profile with { Nickname = "Nick +", Url = "/Nick+%2B" }).FriendshipUri(host, 42, 7)?.AbsoluteUri ==
            host + "/Nick+%2B", "Profile literal plus lost");
        Check(profile.FriendshipUri(host, 42, 42) is null && profile.FriendshipUri(host, 43, 7) is null &&
            (profile with { Nickname = "login", Url = "/login" }).FriendshipUri(host, 42, 7) is null, "Wrong profile or reserved route");
        foreach (var raw in new[] { null, "/Other", "//Test+Name", "/a/../Test+Name", "https://evil.example/Test+Name",
            "https://user@shikimori.me/Test+Name", "https://shikimori.me:8443/Test+Name", "/Test+Name?x=1", "/Test+Name#x" })
            Check((profile with { Url = raw }).FriendshipUri(host, 42, 7) is null, "Invalid profile URL accepted");
        var paths = new List<string>();
        using var http = new HttpClient(new MockHandler(request =>
        {
            paths.Add(request.RequestUri!.PathAndQuery);
            Check(request.RequestUri.Host == "shikimori.one", "Query escaped configured host");
            return Task.FromResult(Json("""[{"id":42,"kind":"light_novel","url":"/ranobe/z42-title"}]"""));
        }));
        var settings = new AppSettings { ShikimoriHost = host };
        var client = new ShikimoriClient(http, settings, new(http, settings, new Secrets()));
        foreach (var type in new[] { "mangas", "ranobe", "characters", "people" })
            Check((await client.SearchDirectoryAsync(type, " A & B ")).Single().Url == "/ranobe/z42-title", "Response lost the public URL");
        Check(paths.SequenceEqual([
            "/api/mangas?limit=50&censored=true&search=A%20%26%20B",
            "/api/ranobe?limit=50&censored=true&search=A%20%26%20B",
            "/api/characters/search?search=A%20%26%20B",
            "/api/people/search?search=A%20%26%20B"
        ]), "Category endpoint or escaping mismatch");

        var work = new DirectoryItem(42, "Example", null, "light_novel", "/ranobe/z42-title");
        Check(work.PublicWorkUri(host)?.AbsoluteUri == host + "/ranobe/z42", "Valid prefix dropped");
        foreach (var url in new[] { "https://foreign.invalid/ranobe/z42-title", "//foreign.invalid/ranobe/z42-title",
            "/mangas/z42-title", "/ranobe/z43-title", "/ranobe/42/extra", "/ranobe/z42?unsafe" })
            Check((work with { Url = url }).PublicWorkUri(host)?.AbsoluteUri == host + "/ranobe/42", "Invalid path accepted");
        Check((work with { Kind = "manga", Url = "/mangas/x42-title" }).PublicWorkUri(host)?.AbsolutePath == "/mangas/x42" &&
            (work with { Kind = null, Url = null }).PublicWorkUri(host, true)?.AbsolutePath == "/ranobe/42" &&
            (work with { Id = 0 }).PublicWorkUri(host) is null, "Kind, category fallback or invalid ID mishandled");
    }

    public static async Task Subscription()
    {
        const string secretKey = "anime365-token";
        var secrets = new Secrets();
        var expired = false;
        using var cancel = new CancellationTokenSource();
        using var http = new HttpClient(new MockHandler(request =>
        {
            var uri = request.RequestUri!;
            if (uri.Query.Contains("fixture-canceled")) cancel.Cancel();
            return Task.FromResult(uri.AbsolutePath switch
            {
                "/api/me" when expired || uri.Query.Contains("fixture-expired") => Json("""{"data":{"isLogined":true,"isPremium":false}}"""),
                "/api/me" => Json("""{"data":{"isLogined":true,"isPremium":true}}"""),
                "/api/translations/embed/3" => Json("""
                    {"data":{"stream":[{"height":720,"urls":["https://media.example/video.mp4"]},
                    {"height":480,"urls":["https://media.example/fixture-active"]}],"subtitlesUrl":"/captions.vtt"}}
                    """),
                _ => throw new InvalidOperationException("Unexpected Anime365 request")
            });
        }));
        var video = new Anime365VideoClient(http, secrets);
        await video.ConnectAsync("fixture-active");
        await Reject<UnauthorizedAccessException>(() => video.ConnectAsync("fixture-expired"));
        await Reject<OperationCanceledException>(() => video.ConnectAsync("fixture-canceled", cancel.Token));
        Check(secrets.Read(secretKey) == "fixture-active" && await video.CheckAsync(), "Failed replacement lost the active token");
        var playback = await video.ResolveAsync(3);
        Check(playback.Streams.Keys.SequenceEqual([720]) && playback.SubtitlesUri?.AbsolutePath == "/captions.vtt",
            "A token-bearing URL escaped or valid sources were filtered");
        expired = true;
        Check(!await video.CheckAsync() && secrets.Read(secretKey) == "fixture-active", "Expiry check altered credentials");
        await Reject<UnauthorizedAccessException>(() => video.ResolveAsync(3));
        video.Disconnect();
        Check(!video.Connected && !await video.CheckAsync() && secrets.Read(secretKey) is null, "Disconnect left credentials");
    }

    public static async Task Download()
    {
        var root = CreateDirectory();
        var destination = Path.Combine(root, "episode.mp4");
        var bytes = "invalid"u8.ToArray();
        using var cancel = new CancellationTokenSource();
        using var http = new HttpClient(new MockHandler(request => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/me" => Json("""{"data":{"isLogined":true,"isPremium":true}}"""),
            "/api/translations/embed/3" => Json("""{"data":{"stream":[{"height":720,"urls":["https://media.example/video.mp4"]}]}}"""),
            "/video.mp4" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) { Headers = { ContentType = new("video/mp4") } } },
            _ => throw new InvalidOperationException("Unexpected download request")
        })));
        var validations = 0;
        var validationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeValidation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var video = new Anime365VideoClient(http, new Secrets(), async (path, ct) =>
        {
            Check(path != destination && File.Exists(path), "Media validator was called after commit");
            if (++validations == 1) cancel.Cancel();
            if (validations == 2)
            {
                validationStarted.SetResult();
                await resumeValidation.Task.WaitAsync(ct);
            }
        });
        await video.ConnectAsync("fixture-active");
        await File.WriteAllTextAsync(destination, "old content");
        await Reject<IOException>(() => video.SaveAsync(3, 720, destination));
        Check(validations == 0 && await File.ReadAllTextAsync(destination) == "old content", "Invalid MP4 replaced destination");
        bytes = "\0\0\0\u0010ftyp12345678\0\0\0\u000cmoov1234\0\0\0\u000cmdat1234"u8.ToArray();
        await Reject<OperationCanceledException>(() => video.SaveAsync(3, 720, destination, cancel.Token));
        Check(await File.ReadAllTextAsync(destination) == "old content", "Canceled download replaced destination");
        var original = new DownloadSelection(42, 1, 7, 3, 720, 1);
        DownloadSelection? current = original;
        var pending = video.SaveAsync(3, 720, destination, stillSelected: () => current == original);
        try
        {
            await validationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            current = original with { Episode = 8 };
        }
        finally { resumeValidation.SetResult(); }
        await Reject<OperationCanceledException>(() => pending);
        Check(await File.ReadAllTextAsync(destination) == "old content" && Directory.GetFiles(root).Length == 1,
            "A stale episode download changed the destination or left a staging file");

        DownloadSelection?[] replacements = [null, original with { AnimeId = 43 }, original with { Season = 2 },
            original with { TranslationId = 4 }, original with { Height = 1080 }, original with { Revision = 2 }];
        foreach (var replacement in replacements)
        {
            await Reject<OperationCanceledException>(() =>
                video.SaveAsync(3, 720, destination, stillSelected: () => replacement == original));
            Check(await File.ReadAllTextAsync(destination) == "old content" && Directory.GetFiles(root).Length == 1,
                "Another title, season, source, translation, quality or revision accepted a stale download");
        }

        current = original;
        await video.SaveAsync(3, 720, destination, stillSelected: () => current == original);
        Check((await File.ReadAllBytesAsync(destination)).SequenceEqual(bytes) &&
            Directory.GetFiles(root).Length == 1, "Validated download was not committed or left a staging file");
    }

    public static async Task Archive()
    {
        using var http = new HttpClient(new MockHandler(_ => Task.FromResult(Json("""
            [
              {"id":1,"anime_id":42,"episode":7,"kind":"Озвучка","quality":"bd","language":"russian","author":" Studio ","url":"https://ok.ru/videoembed/123"},
              {"id":1,"animeId":42,"episode":7,"kind":"субтитры","language":"ru","url":"https://www.anilibria.tv/public/iframe.php?id=12&e=7"},
              {"id":3,"anime_id":42,"episode":7,"kind":"озвучка","language":"ru","url":"http://ok.ru/videoembed/124"},
              {"id":4,"anime_id":42,"episode":7,"kind":"озвучка","url":"https://www.anilibria.tv/public/iframe.php?id=12&e=8"},
              {"id":5,"anime_id":43,"episode":7,"kind":"озвучка","url":"https://ok.ru/videoembed/125"},
              {"id":6,"anime_id":42,"episode":6,"kind":"озвучка","url":"https://ok.ru/videoembed/126"},
              null
            ]
            """))));
        var entries = await new ShikicinemaClient(http).SearchAsync(42, 7);
        Check(entries.Count == 2 && entries.All(x => x.Id == 1) &&
            entries.Select(x => x.Host).Distinct().Count() == 2, "Wrong title, episode or scheme accepted, or same IDs across hosts merged");
    }

    public static async Task Settings()
    {
        var settings = new AppSettings { ClientId = "fixture-secret", UserAgent = "fixture-secret", ProgressSync = "listedOnly",
            SubtitleTextColor = "#AA22BB", SubtitleOutlineWidth = 4.5, SubtitleFontWeight = "heavy", SubtitleMaxLines = 8,
            SubtitleBackgroundStyle = "box", SubtitleBackgroundOpacity = .4, SubtitleShadowEnabled = false, SubtitleOutlineColor = "#334455" };
        var expected = PortableSettings.Create(settings, true, true, true);
        var json = expected.Export();
        Check(PortableSettings.Parse(json) == expected && !json.Contains("fixture-secret") &&
            expected.Captions?.Style?.MaxLines == 8, "Caption style did not round-trip or export included credentials");
        foreach (var invalid in new[] { json.Replace("listedOnly", "other"), json.Replace("heavy", "other"),
            json.Replace("#AA22BB", "#AA22GG"), json.Replace("4.5", "9"), json.Replace("0.4", "1.5"),
            json.Replace("\"MaxLines\": 8", "\"MaxLines\": 11"), json.Insert(1, "\"ClientId\":\"fixture-secret\",") })
            await Reject<JsonException>(() => Task.FromResult(PortableSettings.Parse(invalid)));
        var legacy = JsonNode.Parse(json)!;
        legacy["Captions"]!.AsObject().Remove("Style");
        Check(PortableSettings.Parse(legacy.ToJsonString()).Captions?.Style is null, "Old exports should leave the current style intact");
        Check(!new AppSettings().KeepEpisodeGaps, "Episode gaps should be off by default");
    }

    public static async Task HistoryAndJournal()
    {
        var store = CreateStore();
        await store.WriteAsync("history", JsonNode.Parse("""[{"anime":{"id":1},"episode":2,"updated_at":"2025-01-01T00:00:00Z"}]"""));
        var history = new WatchHistory(store);
        var legacy = (await history.LoadAsync()).Single();
        Check(legacy.Source == "kodik", "Old history should open using Kodik");
        var saved = legacy with { Source = "anime365", Host = "media.example", TranslationKey = "studio", UpdatedAt = legacy.UpdatedAt.AddMinutes(1) };
        await history.SaveAsync(saved);
        await history.SaveAsync(legacy);
        var reloaded = (await new WatchHistory(store).LoadAsync()).Single();
        Check(reloaded.Source == saved.Source && reloaded.Host == saved.Host && reloaded.TranslationKey == saved.TranslationKey,
            "Stale progress overwrote the new source or translation");
        var preference = Anime.PreferRomaji;
        try
        {
            Anime.PreferRomaji = true;
            Check(new Anime { Name = "Example", Russian = "Пример" }.Title == "Example" &&
                new Anime { Russian = "Пример" }.Title == "Пример", "Romaji preference lost the fallback title");
            NetworkJournalHandler.Enabled = true;
            using var http = new HttpClient(new NetworkJournalHandler(new MockHandler(_ => Task.FromResult(Json("{}")))));
            http.DefaultRequestHeaders.Add("Authorization", "Bearer fixture-secret");
            using var response = await http.GetAsync("https://example.invalid/fixture-secret?token=fixture-secret");
            Check(NetworkJournalHandler.Snapshot().Contains("200") && !NetworkJournalHandler.Snapshot().Contains("fixture-secret"),
                "Network journal recorded credentials or lost status");
        }
        finally
        {
            Anime.PreferRomaji = preference;
            NetworkJournalHandler.Enabled = false;
        }
        Check(NetworkJournalHandler.Snapshot() == "", "Disabling the journal left old entries");
    }

    public static async Task Playback()
    {
        var anime = new Anime { Id = 4, Episodes = 10, EpisodesAired = 10 };
        var saved = new WatchEntry(anime, 2, 84.99, 100, DateTimeOffset.UtcNow, 3) { Source = "shikicinema", Host = "ok.ru" };
        var progress = new EpisodeProgressStore(CreateStore());
        await progress.SaveAsync(EpisodeProgress.From(saved));
        Check(PlaybackStart.Select(anime, saved) is { Episode: 2, PositionSeconds: 84.99 } &&
            (await progress.FindAsync(4, 1, 2))?.Position == 84.99, "84.99% should still resume");
        var finished = saved with { PositionSeconds = 85 };
        await progress.SaveAsync(EpisodeProgress.From(finished));
        Check(PlaybackStart.Select(anime, finished) is { Episode: 3, PositionSeconds: 0 } &&
            await progress.FindAsync(4, 1, 2) is null && (await progress.CompletedEpisodesAsync())[4].SetEquals([2]),
            "85% failed to complete or leaked position to another episode");
        Check(PlaybackStart.Select(anime with { Id = 5 }, saved) is { Episode: 1, PositionSeconds: 0, TranslationId: 0 },
            "Another title inherited playback state");

        var otherHost = new VideoTranslation(3, "sub", "en", " Studio ", "", new("https://vk.com/"));
        var selected = otherHost with { Url = new("https://ok.ru/") };
        var next = selected with { Id = 19, Author = "sTuDiO" };
        var otherLanguage = next with { Language = "ru" };
        var otherKind = next with { Kind = "voice" };
        Check(VideoSelection.Key(selected) == "studio|sub|en" &&
            VideoSelection.Match([otherHost, selected], "shikicinema", saved) == selected &&
            VideoSelection.Match([otherHost], "shikicinema", saved) is null &&
            VideoSelection.Match([selected], "anime365", saved) is null &&
            VideoSelection.Match([otherLanguage, otherKind, next], "shikicinema", saved with { TranslationKey = VideoSelection.Key(selected) }) == next,
            "Source, host or cross-episode translation identity was lost");

        foreach (var listed in new[] { false, true })
        {
            Check(!VideoSelection.ShouldSync("manual", listed, false) &&
                VideoSelection.ShouldSync("listedOnly", listed, false) == listed &&
                VideoSelection.ShouldSync("addWhileWatching", listed, false), "Automatic sync mode ignored list membership");
            foreach (var mode in new[] { "manual", "listedOnly", "addWhileWatching" })
                Check(VideoSelection.ShouldSync(mode, listed, true), "Manual sync was blocked");
        }
    }

    public static Task DetailExtras()
    {
        var favourite = new FavouriteRequest(42, 7);
        using var navigation = new CancellationTokenSource();
        Check(favourite.IsCurrent(42, 7, navigation.Token) &&
            !favourite.IsCurrent(43, 7, navigation.Token) && !favourite.IsCurrent(42, 8, navigation.Token) &&
            !favourite.IsCurrent(42, null, navigation.Token) && !favourite.IsCurrent(null, 7, navigation.Token),
            "A delayed favourite result could affect another title, another account or a closed detail");
        navigation.Cancel();
        Check(!favourite.IsCurrent(42, 7, navigation.Token), "A canceled favourite request affected a reopened detail");
        var topic = new EpisodeTopic(2, 1, "Anime", "episode", 3);
        Check(topic.Matches(1, 3) && !topic.Matches(1, 2) && !topic.Matches(2, 3), "Topic ignored title or episode ID");
        var graph = new Franchise(1, [new(1, "a", null, 2020), new(2, "b", null, 2022), new(3, "c", null, 2021)],
            [new(1, 2, "sequel"), new(2, 1, "prequel")]);
        Check(graph.MainLine(1).Count == 2, "Unambiguous franchise links were dropped");
        graph.Links!.Add(new(1, 3, "sequel"));
        Check(graph.MainLine(1).Count == 0, "Ambiguous sequel was selected");
        graph.Links.RemoveAt(graph.Links.Count - 1);
        graph.Links.Add(new(2, 1, "sequel"));
        Check(graph.MainLine(1).Count == 0, "Franchise cycle was accepted");
        return Task.CompletedTask;
    }

    public static async Task PendingProgress()
    {
        Check(VideoSelection.Contiguous(1, [3, 3]) == 1 && VideoSelection.Contiguous(1, [3, 2, 5]) == 3,
            "Out-of-order episodes advanced past a gap");
        var pending = new PendingEpisodes(8, 1, [2, 3, 5]);
        var target = VideoSelection.Contiguous(pending.Watched, pending.Episodes);
        Check(target == 3 && pending.Episodes.SetEquals([2, 3, 5]), "Calculating a retry or manual target consumed the pending episodes");
        Check(pending.Reconcile(new(8, 1, "watching", target)).Episodes.SetEquals([5]), "Confirmation discarded episodes above server progress");
        Check(pending.Reconcile(new(8, 1, "watching", 0), mutation: true).Episodes.Count == 0 &&
            pending.Reconcile(new(9, 1, "watching", 1)).Episodes.Count == 0 &&
            pending.Reconcile(null).Reconcile(new(9, 1, "watching", 0)).Episodes.Count == 0,
            "Reset, changed rate or re-add retained old pending episodes");
        var noWatched = new PendingEpisodes(8, 0, [3]);
        var edited = new UserRate(8, 9, "on_hold", 0);
        Check(noWatched.Reconcile(edited, mutation: true).Episodes.SetEquals([3]) &&
            noWatched.Reconcile(edited, mutation: true, explicitReset: true).Episodes.Count == 0,
            "Score or status edit at zero must preserve gaps; an explicit reset must clear them");

        var root = CreateDirectory();
        var store = new LocalStore(root);
        await store.WriteAsync("pending-episodes-1", new Dictionary<int, PendingEpisodes> { [42] = pending });
        await store.WriteAsync("pending-episodes-2", new Dictionary<int, PendingEpisodes> { [42] = noWatched });
        var afterRestart = new LocalStore(root);
        var first = (await afterRestart.ReadAsync<Dictionary<int, PendingEpisodes>>("pending-episodes-1"))![42];
        var second = (await afterRestart.ReadAsync<Dictionary<int, PendingEpisodes>>("pending-episodes-2"))![42];
        Check(first.Episodes.SetEquals([2, 3, 5]) && second.Episodes.SetEquals([3]) &&
            VideoSelection.Contiguous(first.Watched, first.Episodes) == target,
            "Pending episodes were mixed across accounts or lost between retries");
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static string CreateDirectory() =>
        Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString())).FullName;

    private static LocalStore CreateStore() => new(CreateDirectory());

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task Reject<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}");
    }
}
