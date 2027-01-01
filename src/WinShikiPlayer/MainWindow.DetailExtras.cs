using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinShikiPlayer.Controls;
using WinShikiPlayer.Core;

namespace WinShikiPlayer;

public sealed partial class MainWindow
{
    private TrailerPanel? _detailTrailers;
    private async Task AddDetailExtrasAsync(Anime anime, StackPanel destination, CancellationToken ct)
    {
        _detailTrailers = null;
        var screenshotsTask = _services.Shikimori.ScreenshotsAsync(anime.Id, ct);
        var videosTask = _services.Shikimori.VideosAsync(anime.Id, ct);
        var relatedTask = _services.Shikimori.RelatedAsync(anime.Id, ct);
        var similarTask = _services.Shikimori.SimilarAsync(anime.Id, ct);
        try
        {
            var screenshots = await screenshotsTask; ct.ThrowIfCancellationRequested();
            if (screenshots.Count > 0)
            {
                destination.Children.Add(Heading("Скриншоты"));
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
                foreach (var screenshot in screenshots)
                {
                    if (RemoteUri(screenshot.Preview ?? screenshot.Original) is not { } uri) continue;
                    var button = new Button { Padding = new(0), CornerRadius = new(8), Content = new Image { Source = new BitmapImage(uri), Width = 230, Height = 135, Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill } };
                    button.Click += async (_, _) => await RunAsync(async () =>
                    {
                        if (_dialogOpen || RemoteUri(screenshot.Original) is not { } full) return;
                        _dialogOpen = true;
                        try
                        {
                            var frames = screenshots.Select(x => RemoteUri(x.Original)).OfType<Uri>().ToList();
                            await GalleryAsync(anime, frames, frames.IndexOf(full), ct);
                        }
                        finally { _dialogOpen = false; }
                    });
                    row.Children.Add(button);
                }
                destination.Children.Add(new ScrollViewer { Content = row, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled });
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { StatusText.Text = "Скриншоты недоступны"; }
        try
        {
            var videos = await videosTask; ct.ThrowIfCancellationRequested();
            var trailers = TrailerCatalog.Select(videos);
            if (trailers.Count > 0)
            {
                var section = new StackPanel { Spacing = 12 };
                var header = new Grid(); header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                header.Children.Add(Heading("Трейлеры и ролики"));
                if (trailers.Count > 1) { var count = new TextBlock { Text = $"{trailers.Count} шт.", FontSize = 11, Foreground = Resource<Brush>("MutedBrush"), VerticalAlignment = VerticalAlignment.Center }; Grid.SetColumn(count, 1); header.Children.Add(count); }
                section.Children.Add(header); _detailTrailers = new TrailerPanel();
                foreach (var trailer in trailers) _detailTrailers.Children.Add(CreateTrailerCard(trailer));
                section.Children.Add(_detailTrailers); destination.Children.Add(section);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { StatusText.Text = "Видео недоступны"; }
        try
        {
            var related = await relatedTask;
            ct.ThrowIfCancellationRequested();
            var franchise = new Button { Content = "Франшиза · основная линия" };
            var chain = new StackPanel { Spacing = 6 };
            destination.Children.Add(franchise);
            destination.Children.Add(chain);
            franchise.Click += async (_, _) => await RunAsync(async () =>
            {
                var graph = await _services.Shikimori.FranchiseAsync(anime.Id, ct);
                var ordered = graph.MainLine(anime.Id);
                var rates = _services.Auth.IsSignedIn
                    ? await _services.Shikimori.AnimeRatesAsync((await CurrentUserAsync()).Id, ct) : [];
                ct.ThrowIfCancellationRequested();
                var next = ordered.SkipWhile(x => x.Id != anime.Id).Skip(1)
                    .FirstOrDefault(x => !rates.Any(r => r.TargetId == x.Id && r.Status == "completed"));
                chain.Children.Clear();
                if (ordered.Count < 2)
                {
                    chain.Children.Add(new TextBlock { Text = "Однозначная цепочка не найдена. По году выхода" });
                    ordered = (graph.CurrentId == anime.Id ? graph.Nodes ?? [] : []).OrderBy(x => x.Year ?? int.MaxValue).ToList();
                }
                var rows = new StackPanel { Spacing = 4 };
                foreach (var node in ordered)
                {
                    var title = new Anime { Id = node.Id, Russian = node.Russian, Name = node.Name ?? "" };
                    var label = node.Id == anime.Id ? "Сейчас" : next?.Id == node.Id ? "Следующий" : node.Year?.ToString();
                    var row = new Button { Content = $"{label} · {title.Title}", HorizontalAlignment = HorizontalAlignment.Stretch };
                    row.Click += async (_, _) => await RunAsync(() => ShowDetailAsync(title));
                    row.ContextFlyout = RateMenu(node.Id, ct);
                    rows.Children.Add(row);
                }
                chain.Children.Add(new ScrollViewer { MaxHeight = 400, Content = rows });
            });
            if (related.Count > 0) destination.Children.Add(Heading("Связанное"));
            foreach (var item in related)
            {
                var label = item.RelationRussian ?? item.Relation;
                if (item.Anime is { } title)
                {
                    var row = new Button { Content = $"{label} · {title.Title}", HorizontalAlignment = HorizontalAlignment.Stretch,
                        ContextFlyout = RateMenu(title.Id, ct) };
                    row.Click += async (_, _) => await RunAsync(() => ShowDetailAsync(title));
                    destination.Children.Add(row);
                }
                else if (item.Manga?.PublicWorkUri(_services.Settings.ShikimoriHost) is { } href)
                    destination.Children.Add(new HyperlinkButton { Content = $"{label} · {item.Manga.Label}", NavigateUri = href });
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { StatusText.Text = "Связанные тайтлы недоступны"; }
        try
        {
            var similar = await similarTask;
            ct.ThrowIfCancellationRequested();
            await AddAnimeSectionAsync(destination, "Рекомендации", similar, ct);
            if (similar.Count > 0 && destination.Children.LastOrDefault() is GridView grid)
                grid.ContainerContentChanging += (_, args) =>
                {
                    if (args.Item is AnimeCard card) args.ItemContainer.ContextFlyout = RateMenu(card.Anime.Id, ct);
                };
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { StatusText.Text = "Похожие тайтлы недоступны"; }
    }

    private MenuFlyout RateMenu(int animeId, CancellationToken ct)
    {
        var menu = new MenuFlyout();
        var edit = new MenuFlyoutItem { Text = "Статус, оценка и прогресс…" };
        edit.Click += async (_, _) => await RunAsync(async () =>
        {
            var current = await _services.Shikimori.AnimeAsync(animeId, ct);
            ct.ThrowIfCancellationRequested();
            await EditLibraryAsync(current);
        });
        menu.Items.Add(edit);
        return menu;
    }

    private async Task GalleryAsync(Anime anime, List<Uri> frames, int index, CancellationToken ct)
    {
        if (index < 0) return;
        var image = new Image { Stretch = Stretch.Uniform, MaxHeight = 480 };
        var bar = new FlowPanel { Spacing = 6 };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(image);
        panel.Children.Add(bar);
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme,
            Content = panel, CloseButtonText = "Закрыть" };
        void Display(int step)
        {
            index = (index + step + frames.Count) % frames.Count;
            dialog.Title = $"{anime.Title} · {index + 1}/{frames.Count}";
            image.Source = new BitmapImage(frames[index]);
        }
        void ActionButton(string caption, Func<Task> click)
        {
            var button = new Button { Content = caption };
            button.Click += async (_, _) => await RunAsync(click);
            bar.Children.Add(button);
        }
        Display(0);
        ActionButton("←", () => { Display(-1); return Task.CompletedTask; });
        ActionButton("→", () => { Display(1); return Task.CompletedTask; });
        ActionButton("Копировать", () =>
        {
            var data = new DataPackage();
            data.SetBitmap(RandomAccessStreamReference.CreateFromUri(frames[index]));
            Clipboard.SetContent(data);
            return Task.CompletedTask;
        });
        ActionButton("Сохранить", async () =>
        {
            var uri = frames[index];
            var ext = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
            if (ext is not (".png" or ".jpg" or ".jpeg" or ".webp")) ext = ".jpg";
            var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(AppWindow.Id)
                { SuggestedFileName = $"Shikimori-{anime.Id}-{index + 1}" };
            picker.FileTypeChoices.Add("Изображение", new List<string> { ext });
            if (await picker.PickSaveFileAsync() is not { } target) return;
            var bytes = await _services.Http.GetByteArrayAsync(uri, ct);
            await File.WriteAllBytesAsync(target.Path, bytes);
        });
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var manager = DataTransferManagerInterop.GetForWindow(hwnd);
        var frame = frames[index];
        void Share(DataTransferManager sender, DataRequestedEventArgs args)
        {
            args.Request.Data.Properties.Title = anime.Title;
            args.Request.Data.SetBitmap(RandomAccessStreamReference.CreateFromUri(frame));
        }
        ActionButton("Поделиться", () =>
        {
            frame = frames[index];
            DataTransferManagerInterop.ShowShareUIForWindow(hwnd);
            return Task.CompletedTask;
        });
        manager.DataRequested += Share;
        try { await dialog.ShowAsync(); }
        finally { manager.DataRequested -= Share; }
    }

    private Button CreateTrailerCard(TrailerCard trailer)
    {
        var content = new Grid { Background = Resource<Brush>("SurfaceBrush"), CornerRadius = new(8) };
        if (trailer.PreviewUri is { } preview)
        {
            var image = new Image { Source = new BitmapImage(preview), Stretch = Stretch.UniformToFill };
            image.ImageFailed += (_, _) => image.Source = null; content.Children.Add(image);
        }
        content.Children.Add(new Border { Width = 42, Height = 42, CornerRadius = new(21), Background = Resource<Brush>("AccentBrush"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Child = new FontIcon { Glyph = "\uE768", FontSize = 22, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) } });
        var caption = new StackPanel { Spacing = 2, Padding = new(10), VerticalAlignment = VerticalAlignment.Bottom };
        var fade = new LinearGradientBrush { StartPoint = new(0, 1), EndPoint = new(0, 0) }; fade.GradientStops.Add(new() { Color = Windows.UI.Color.FromArgb(180, 0, 0, 0), Offset = 0 }); fade.GradientStops.Add(new() { Color = Microsoft.UI.Colors.Transparent, Offset = 1 }); caption.Background = fade;
        caption.Children.Add(new TextBlock { Text = trailer.KindLabel, FontFamily = new FontFamily("Consolas"), FontSize = 9, CharacterSpacing = 155, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(204, 255, 255, 255)) });
        if (!string.IsNullOrWhiteSpace(trailer.Video.Name)) caption.Children.Add(new TextBlock { Text = trailer.Video.Name, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) });
        content.Children.Add(caption);
        var button = new Button { Content = content, Padding = new(0), CornerRadius = new(8), BorderThickness = new(0.5), HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        var title = string.IsNullOrWhiteSpace(trailer.Video.Name) ? trailer.KindLabel : trailer.Video.Name;
        AutomationProperties.SetName(button, title); ToolTipService.SetToolTip(button, title);
        button.Click += (_, _) => OpenBrowser(trailer.NavigateUri); return button;
    }
}
