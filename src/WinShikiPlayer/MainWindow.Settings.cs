using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using WinShikiPlayer.Core;

namespace WinShikiPlayer;

public sealed partial class MainWindow
{
    private static UIElement SettingsToggleRow(ToggleSwitch toggle)
    {
        var title = toggle.Header?.ToString() ?? ""; toggle.Header = null; toggle.OnContent = toggle.OffContent = ""; toggle.MinWidth = 40; toggle.Width = 40;
        var row = new Grid { ColumnSpacing = 16, Padding = new(0, 4, 0, 4) }; row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.Children.Add(new TextBlock { Text = title, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap }); Grid.SetColumn(toggle, 1); row.Children.Add(toggle); return row;
    }
    private async void Settings_Click(object sender, RoutedEventArgs e) { if (_ready) await RunAsync(ShowSettingsAsync); }

    private static StackPanel VideoHostEditor(TextBox field)
    {
        var editor = new StackPanel { Spacing = 6 };
        editor.Children.Add(field);
        var presets = new Controls.FlowPanel { Spacing = 6 };
        foreach (var domain in AppSettings.KodikHostPresets)
        {
            var button = new Button { Content = domain, Style = Resource<Style>("ChipButton") };
            button.Click += (_, _) => field.Text = AppSettings.ValidateHost(domain);
            presets.Children.Add(button);
        }
        editor.Children.Add(presets);
        return editor;
    }

    private async Task ShowSettingsAsync()
    {
        if (_dialogOpen) return;
        _loginCts?.Cancel();
        _dialogOpen = true;
        try
        {
            var settings = _services.Settings;
            var clientId = new TextBox { Header = "Shikimori Client ID", Text = settings.ClientId };
            var secret = new PasswordBox { Header = "Shikimori Client Secret", Password = _services.Secrets.Read("client-secret") ?? "" };
            var token = new PasswordBox { Header = "API-токен Kodik", Password = _services.Secrets.Read("kodik-token") ?? "" };
            var host = new TextBox { Header = "Домен Shikimori", Text = settings.ShikimoriHost };
            var agent = new TextBox { Header = "Имя OAuth-приложения (User-Agent)", Text = settings.UserAgent };
            var redirect = new ComboBox { Header = "Redirect URI", HorizontalAlignment = HorizontalAlignment.Stretch };
            redirect.Items.Add("winshikiplayer://oauth"); redirect.Items.Add(AuthService.RedirectUri);
            redirect.SelectedItem = settings.RedirectUri;
            var kodik = new TextBox { Header = "Домен API Kodik", Text = settings.KodikHost };
            var theme = new ComboBox { Header = "Оформление", HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var (label, value) in AppPalette.All.Select(x => (x.Name, x.Id)).Concat(new[] { ("Авто · Otaku", "auto.otaku"), ("Авто · Plum", "auto.plum"), ("Своя пара", "auto.custom") }))
                theme.Items.Add(new ComboBoxItem { Content = label, Tag = value });
            var themeId = settings.Theme switch { "Dark" => "midnight", "Light" => "paper", "System" => "auto.otaku", _ => settings.Theme };
            theme.SelectedItem = theme.Items.Cast<ComboBoxItem>().FirstOrDefault(x => Equals(x.Tag, themeId)) ?? theme.Items[0];
            ComboBox PaletteChoice(bool dark, string selected)
            {
                var palettes = AppPalette.All.Where(x => x.Dark == dark).ToArray();
                return new ComboBox { Header = dark ? "Тёмная тема" : "Светлая тема", ItemsSource = palettes,
                    DisplayMemberPath = "Name", SelectedItem = palettes.FirstOrDefault(x => x.Id == selected) ?? palettes[0] };
            }
            var light = PaletteChoice(false, settings.LightTheme);
            var dark = PaletteChoice(true, settings.DarkTheme);
            var romaji = new ToggleSwitch { Header = "Предпочитать ромадзи русским названиям", IsOn = settings.PreferRomaji };
            var sync = new ComboBox { Header = "Синхронизация с Shikimori", HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var (key, label) in new[] { ("manual", "Вручную"), ("listedOnly", "Только для моих списков"), ("addWhileWatching", "Добавлять при просмотре") })
                sync.Items.Add(new ComboBoxItem { Tag = key, Content = label });
            sync.SelectedItem = sync.Items.Cast<ComboBoxItem>().FirstOrDefault(x => Equals(x.Tag, settings.ProgressSync)) ?? sync.Items[0];
            var gaps = new ToggleSwitch { Header = "Хранить серии после пропуска на этом компьютере", IsOn = settings.KeepEpisodeGaps };
            var autoNext = new ToggleSwitch { Header = "Следующая серия автоматически", IsOn = settings.AutoNext };
            var autoSkip = new ToggleSwitch { Header = "Автопропуск опенинга и эндинга", IsOn = settings.AutoSkipChapters };
            var preferredQuality = new ComboBox { Header = "Качество по умолчанию", ItemsSource = new[] { "auto", "1080", "720", "480", "360" }, SelectedItem = settings.PreferredQuality };
            var subtitleLanguage = new ComboBox { Header = "Язык субтитров", ItemsSource = new[] { "auto", "subru", "suben", "off" }, SelectedItem = settings.SubtitleLanguage };
            var studioStyle = new ToggleSwitch { Header = "Студийное оформление ASS (libass)", IsOn = settings.SubtitleStudioStyle };
            var subtitleFont = new TextBox { Header = "Шрифт собственных субтитров", Text = settings.SubtitleFont };
            var subtitleSize = new NumberBox { Header = "Размер субтитров", Minimum = 12, Maximum = 72, Value = settings.SubtitleSize };
            var subtitlePosition = new NumberBox { Header = "Положение по вертикали (0.1–0.98)", Minimum = 0.1, Maximum = 0.98, SmallChange = 0.02, Value = settings.SubtitleVerticalPosition };
            var panel = new StackPanel { Spacing = 24, Width = 470 };
            panel.Children.Add(new TextBlock { Text = "Оформление", FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.Bold });
            var themeCards = new Controls.FlowPanel { Spacing = 8 };
            var autoThemes = new Controls.FlowPanel { Spacing = 8 };
            foreach (var palette in AppPalette.All)
            {
                var sample = new StackPanel { Spacing = 8 };
                var color = Windows.UI.Color.FromArgb(255, (byte)(palette.Background >> 16), (byte)(palette.Background >> 8), (byte)palette.Background);
                var accentColor = Windows.UI.Color.FromArgb(255, (byte)(palette.Accent >> 16), (byte)(palette.Accent >> 8), (byte)palette.Accent);
                sample.Children.Add(new Border { Height = 26, CornerRadius = new(5), Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(color), Child = new Border { Width = 24, Height = 6, HorizontalAlignment = HorizontalAlignment.Left, Margin = new(8, 0, 0, 0), CornerRadius = new(3), Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(accentColor) } });
                sample.Children.Add(new TextBlock { Text = palette.Id == "midnight" ? "Midnight" : palette.Id == "plum" ? "Plum" : palette.Id == "paper" ? "Paper" : "Slate", FontSize = 12 });
                var card = new Button { Content = sample, Width = 110, Padding = new(10), Tag = palette.Id, BorderBrush = Resource<Microsoft.UI.Xaml.Media.Brush>(palette.Id == themeId ? "AccentBrush" : "LineBrush") };
                card.Click += (_, _) => { theme.SelectedItem = theme.Items.Cast<ComboBoxItem>().First(x => Equals(x.Tag, palette.Id)); foreach (var sibling in themeCards.Children.OfType<Button>()) sibling.BorderBrush = Resource<Microsoft.UI.Xaml.Media.Brush>(Equals(sibling.Tag, palette.Id) ? "AccentBrush" : "LineBrush"); foreach (var item in autoThemes.Children.OfType<Button>()) item.Background = Resource<Microsoft.UI.Xaml.Media.Brush>("SurfaceBrush"); };
                themeCards.Children.Add(card);
            }
            panel.Children.Add(themeCards);
            foreach (var (title, id) in new[] { ("Авто · Otaku", "auto.otaku"), ("Авто · Plum", "auto.plum"), ("Своя пара", "auto.custom") })
            {
                var button = new Button { Content = title, Tag = id, Style = Resource<Style>("ChipButton"), Background = Resource<Microsoft.UI.Xaml.Media.Brush>(id == themeId ? "AccentBrush" : "SurfaceBrush") };
                button.Click += (_, _) => { theme.SelectedItem = theme.Items.Cast<ComboBoxItem>().First(x => Equals(x.Tag, id)); foreach (var card in themeCards.Children.OfType<Button>()) card.BorderBrush = Resource<Microsoft.UI.Xaml.Media.Brush>("LineBrush"); foreach (var item in autoThemes.Children.OfType<Button>()) item.Background = Resource<Microsoft.UI.Xaml.Media.Brush>(Equals(item.Tag, id) ? "AccentBrush" : "SurfaceBrush"); };
                autoThemes.Children.Add(button);
            }
            panel.Children.Add(autoThemes);
            var pair = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            pair.Children.Add(light); pair.Children.Add(dark);
            void ShowPair() => pair.Visibility = SelectedTag(theme) == "auto.custom" ? Visibility.Visible : Visibility.Collapsed;
            theme.SelectionChanged += (_, _) => ShowPair();
            ShowPair();
            panel.Children.Add(pair);
            panel.Children.Add(SettingsToggleRow(romaji));
            var playback = new StackPanel { Spacing = 14 }; playback.Children.Add(SettingsToggleRow(autoNext)); playback.Children.Add(SettingsToggleRow(autoSkip)); playback.Children.Add(preferredQuality); playback.Children.Add(sync); playback.Children.Add(SettingsToggleRow(gaps));
            panel.Children.Add(SidebarSection("Плеер", playback, true));
            var subtitleOptions = new StackPanel { Spacing = 14 };
            foreach (var control in new UIElement[] { subtitleLanguage, studioStyle, subtitleFont, subtitleSize, subtitlePosition }) subtitleOptions.Children.Add(control is ToggleSwitch toggle ? SettingsToggleRow(toggle) : control);
            var subtitleStyle = new Services.SubtitleStyleEditor(settings); subtitleOptions.Children.Add(subtitleStyle.Panel);
            panel.Children.Add(SidebarSection("Субтитры", subtitleOptions, false));
            var connection = new StackPanel { Spacing = 14 };
            connection.Children.Add(new TextBlock { Text = "Параметры Shikimori и Kodik. Секреты сохраняются в диспетчере учётных данных Windows.", FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Resource<Microsoft.UI.Xaml.Media.Brush>("MutedBrush") });
            foreach (var control in new UIElement[] { host, VideoHostEditor(kodik), token, clientId, secret, redirect, agent }) connection.Children.Add(control);
            var defaultApps = new Button { Content = "Настроить открытие OAuth-ссылок" };
            defaultApps.Click += (_, _) => { Services.ProtocolActivation.Register(); Services.ProtocolActivation.OpenDefaultApps(); }; connection.Children.Add(defaultApps);
            connection.Children.Add(new HyperlinkButton { Content = "Приложение OAuth Shikimori ↗", NavigateUri = new("https://shikimori.io/oauth/applications") });
            panel.Children.Add(SidebarSection("Подключение", connection, false));
            panel.Children.Add(Anime365Settings());
            var logging = new ToggleSwitch { Header = "Сетевой журнал в памяти", IsOn = settings.NetworkLogsEnabled };
            panel.Children.Add(JournalPanel(logging));
            panel.Children.Add(TransferPanel(settings, data =>
            {
                if (data.Appearance is { } a)
                {
                    var id = a.Theme switch { "Dark" => "midnight", "Light" => "paper", "System" => "auto.otaku", _ => a.Theme };
                    theme.SelectedItem = theme.Items.Cast<ComboBoxItem>().First(x => Equals(x.Tag, id));
                    foreach (var card in themeCards.Children.OfType<Button>()) card.BorderBrush = Resource<Microsoft.UI.Xaml.Media.Brush>(Equals(card.Tag, id) ? "AccentBrush" : "LineBrush");
                    foreach (var item in autoThemes.Children.OfType<Button>()) item.Background = Resource<Microsoft.UI.Xaml.Media.Brush>(Equals(item.Tag, id) ? "AccentBrush" : "SurfaceBrush");
                    light.SelectedItem = AppPalette.All.First(x => x.Id == a.Light);
                    dark.SelectedItem = AppPalette.All.First(x => x.Id == a.Dark);
                    romaji.IsOn = a.Romaji;
                }
                if (data.Playback is { } p)
                {
                    gaps.IsOn = p.KeepEpisodeGaps; autoNext.IsOn = p.AutoNext; autoSkip.IsOn = p.AutoSkip; preferredQuality.SelectedItem = p.Quality;
                    sync.SelectedItem = sync.Items.Cast<ComboBoxItem>().First(x => Equals(x.Tag, p.Sync));
                }
                if (data.Captions is { } c)
                {
                    subtitleLanguage.SelectedItem = c.Language; studioStyle.IsOn = c.Studio; subtitleFont.Text = c.Font;
                    subtitleSize.Value = c.Size; subtitlePosition.Value = c.Position;
                    if (c.Style is { } style) subtitleStyle.Load(style);
                }
            }));
            var clearCache = new Button { Content = "Очистить кэш данных" };
            clearCache.Click += async (_, _) => await RunAsync(async () => { await _services.Cache.ClearAsync(); clearCache.Content = "Кэш очищен ✓"; });
            panel.Children.Add(clearCache);
            panel.Children.Add(HelpPanel());
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Resource<Microsoft.UI.Xaml.Media.Brush>("AccentBrush") };
            panel.Children.Add(error);
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme, Title = "Настройки", PrimaryButtonText = "Сохранить", CloseButtonText = "Отмена",
                DefaultButton = ContentDialogButton.Primary, PrimaryButtonStyle = Resource<Style>("PrimaryButton"), CloseButtonStyle = Resource<Style>("QuietButton"),
                Content = new ScrollViewer { Content = panel, MaxHeight = 580, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }
            };
            dialog.Resources["DefaultButtonStyle"] = Resource<Style>("PrimaryButton");
            dialog.Background = Resource<Microsoft.UI.Xaml.Media.Brush>("SurfaceBrush");
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                var deferral = args.GetDeferral();
                try
                {
                    var shikiHost = AppSettings.ValidateHost(host.Text);
                    var kodikHost = AppSettings.ValidateHost(kodik.Text);
                    var id = clientId.Text.Trim();
                    var changedAccount = shikiHost != settings.ShikimoriHost || id != settings.ClientId;
                    var updated = settings with { ShikimoriHost = shikiHost, KodikHost = kodikHost, ClientId = id,
                        Theme = SelectedTag(theme) ?? "Dark", AutoNext = autoNext.IsOn, RedirectUri = (string)redirect.SelectedItem, UserAgent = agent.Text.Trim() };
                    updated.LightTheme = ((AppPalette)light.SelectedItem).Id;
                    updated.DarkTheme = ((AppPalette)dark.SelectedItem).Id;
                    updated.KeepEpisodeGaps = gaps.IsOn;
                    updated.ProgressSync = SelectedTag(sync) ?? "manual";
                    updated.NetworkLogsEnabled = logging.IsOn;
                    updated.PreferRomaji = romaji.IsOn;
                    updated.AutoSkipChapters = autoSkip.IsOn; updated.PreferredQuality = (string)preferredQuality.SelectedItem;
                    updated.SubtitleLanguage = (string)subtitleLanguage.SelectedItem; updated.SubtitleStudioStyle = studioStyle.IsOn;
                    updated.SubtitleFont = subtitleFont.Text.Trim(); updated.SubtitleSize = subtitleSize.Value;
                    updated.SubtitleVerticalPosition = subtitlePosition.Value;
                    subtitleStyle.ReadInto(updated);
                    if (!double.IsFinite(updated.SubtitleSize) || !double.IsFinite(updated.SubtitleVerticalPosition) || updated.SubtitleFont.Length == 0) throw new ArgumentException("Проверьте параметры субтитров.");
                    if (string.IsNullOrWhiteSpace(updated.UserAgent) || updated.UserAgent.Contains('\r') || updated.UserAgent.Contains('\n')) throw new ArgumentException("Укажите имя OAuth-приложения.");
                    await _services.Store.WriteAsync("settings", updated);
                    _services.Secrets.Write("client-secret", secret.Password.Trim());
                    _services.Secrets.Write("kodik-token", token.Password.Trim());
                    if (changedAccount) { _services.Auth.SignOut(); _services.User = null; await _services.Cache.ClearAsync(); }
                    settings.ShikimoriHost = updated.ShikimoriHost; settings.KodikHost = updated.KodikHost;
                    settings.ClientId = updated.ClientId; settings.Theme = updated.Theme; settings.AutoNext = updated.AutoNext;
                    settings.LightTheme = updated.LightTheme; settings.DarkTheme = updated.DarkTheme;
                    settings.KeepEpisodeGaps = updated.KeepEpisodeGaps;
                    settings.ProgressSync = updated.ProgressSync; settings.PreferRomaji = updated.PreferRomaji;
                    settings.NetworkLogsEnabled = updated.NetworkLogsEnabled;
                    settings.RedirectUri = updated.RedirectUri; settings.UserAgent = updated.UserAgent;
                    settings.AutoSkipChapters = updated.AutoSkipChapters; settings.PreferredQuality = updated.PreferredQuality;
                    settings.SubtitleLanguage = updated.SubtitleLanguage; settings.SubtitleStudioStyle = updated.SubtitleStudioStyle;
                    settings.SubtitleFont = updated.SubtitleFont; settings.SubtitleSize = updated.SubtitleSize; settings.SubtitleVerticalPosition = updated.SubtitleVerticalPosition;
                    subtitleStyle.ReadInto(settings);
                    ApplyTheme(); UpdateAccount();
                }
                catch (Exception ex) { error.Text = ex.Message; args.Cancel = true; }
                finally { deferral.Complete(); }
            };
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
            {
                await StopPlaybackAsync();
                await LoadSectionAsync();
            }
        }
        finally { _dialogOpen = false; }
    }

    private async void Account_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready || _dialogOpen) return;
        await RunAsync(async () =>
        {
            if (_loginCts is not null) { _loginCts.Cancel(); return; }
            if (_services.Auth.IsSignedIn)
            {
                await ShowProfileAsync(); return;
            }
            if (string.IsNullOrWhiteSpace(_services.Settings.ClientId) || string.IsNullOrWhiteSpace(_services.Secrets.Read("client-secret")))
                await ShowSettingsAsync();
            if (string.IsNullOrWhiteSpace(_services.Settings.ClientId) || string.IsNullOrWhiteSpace(_services.Secrets.Read("client-secret"))) return;
            if (_services.Settings.RedirectUri == "winshikiplayer://oauth")
            {
                Services.ProtocolActivation.Register();
                if (!Services.ProtocolActivation.IsDefaultHandler())
                {
                    Notice.Title = "Назначьте приложение для ссылок WINSHIKIPLAYER";
                    Notice.Message = "В параметрах Windows выберите WinShikiPlayer для типа ссылки WINSHIKIPLAYER, затем повторите вход.";
                    Notice.Severity = InfoBarSeverity.Warning; Notice.IsOpen = true;
                    var chooseApp = new Button { Content = "Открыть параметры Windows" };
                    chooseApp.Click += (_, _) => Services.ProtocolActivation.OpenDefaultApps(); Notice.ActionButton = chooseApp;
                    Services.ProtocolActivation.OpenDefaultApps(); return;
                }
            }
            _loginCts = new();
            Notice.Title = "Вход в Shikimori";
            Notice.Message = "Завершите вход в браузере. Нажмите кнопку аккаунта ещё раз, чтобы отменить.";
            Notice.Severity = InfoBarSeverity.Informational; Notice.IsOpen = true;
            Notice.ActionButton = null;
            try
            {
                var attempt = _services.Auth.BeginLogin();
                if (_services.Settings.RedirectUri == "winshikiplayer://oauth") Services.ProtocolActivation.Register();
                await _services.Auth.ListenAndLoginAsync(attempt, OpenBrowser, _loginCts.Token);
                await CurrentUserAsync();
                Notice.IsOpen = false;
                await ResumeAfterLoginAsync();
            }
            finally { _loginCts.Dispose(); _loginCts = null; Notice.ActionButton = null; if (Notice.Severity == InfoBarSeverity.Informational) Notice.IsOpen = false; }
        });
    }

    private static UIElement HelpPanel()
    {
        var version = typeof(MainWindow).Assembly.GetName().Version!;
        var label = $"WinShikiPlayer {version.ToString(version.Revision == 0 ? 3 : 4)}";
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = label, FontSize = 18 });
        var actions = new Controls.FlowPanel { Spacing = 8 };
        var report = new Button { Content = "Сообщить об ошибке" };
        var copy = new Button { Content = "Скопировать версию" };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        report.Click += async (_, _) =>
        {
            try
            {
                var opened = await Windows.System.Launcher.LaunchUriAsync(new Uri("https://github.com/korenskoy/WinShikiPlayer/issues"));
                status.Text = opened ? "" : "Не удалось открыть GitHub Issues.";
            }
            catch { status.Text = "Не удалось открыть GitHub Issues."; }
        };
        copy.Click += (_, _) =>
        {
            try
            {
                var data = new DataPackage();
                data.SetText(label);
                Clipboard.SetContent(data);
                status.Text = "Версия скопирована.";
            }
            catch { status.Text = "Буфер обмена недоступен. Попробуйте ещё раз."; }
        };
        actions.Children.Add(report);
        actions.Children.Add(copy);
        panel.Children.Add(actions);
        panel.Children.Add(status);
        return panel;
    }

    private UIElement JournalPanel(ToggleSwitch logging)
    {
        var panel = new StackPanel { Spacing = 10 };
        var rows = new TextBox { IsReadOnly = true, AcceptsReturn = true, MaxHeight = 210, Text = NetworkJournalHandler.Snapshot(), PlaceholderText = "Нет записей" };
        var refresh = new Button { Content = "Обновить" };
        var clear = new Button { Content = "Очистить журнал" };
        refresh.Click += (_, _) => rows.Text = NetworkJournalHandler.Snapshot();
        clear.Click += (_, _) => { NetworkJournalHandler.Clear(); rows.Text = ""; };
        panel.Children.Add(SettingsToggleRow(logging));
        panel.Children.Add(new TextBlock { Text = "После сохранения доступны последние 100 запросов без адресов, заголовков и содержимого.", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(rows); panel.Children.Add(refresh); panel.Children.Add(clear);
        return SidebarSection("Сетевой журнал", panel, false);
    }

    private UIElement TransferPanel(AppSettings settings, Action<PortableSettings> apply)
    {
        var panel = new StackPanel { Spacing = 8 };
        var appearance = new CheckBox { Content = "Оформление и названия", IsChecked = true };
        var playback = new CheckBox { Content = "Автопереход, пропуск, качество и синхронизация", IsChecked = true };
        var captions = new CheckBox { Content = "Субтитры и их оформление", IsChecked = true };
        var export = new Button { Content = "Экспорт сохранённых настроек…" };
        var import = new Button { Content = "Открыть файл для импорта…" };
        var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var accept = new Button { Content = "Применить к форме", Visibility = Visibility.Collapsed };
        PortableSettings? pending = null;
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        export.Click += async (_, _) =>
        {
            accept.Visibility = Visibility.Collapsed;
            try
            {
                var json = PortableSettings.Create(settings, appearance.IsChecked == true, playback.IsChecked == true, captions.IsChecked == true).Export();
                var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = "WinShikiPlayer" };
                picker.FileTypeChoices.Add("JSON", new List<string> { ".json" });
                WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
                var file = await picker.PickSaveFileAsync();
                if (file is null) return;
                await Windows.Storage.FileIO.WriteTextAsync(file, json);
                preview.Text = "Настройки экспортированы.";
            }
            catch { preview.Text = "Не удалось экспортировать настройки. Выберите хотя бы один раздел и проверьте доступ к файлу."; }
        };
        import.Click += async (_, _) =>
        {
            accept.Visibility = Visibility.Collapsed;
            preview.Text = "";
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                picker.FileTypeFilter.Add(".json");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
                var file = await picker.PickSingleFileAsync();
                if (file is null) return;
                if ((await file.GetBasicPropertiesAsync()).Size > 65536) throw new InvalidDataException();
                pending = PortableSettings.Parse(await Windows.Storage.FileIO.ReadTextAsync(file));
                var lines = new List<string> { "Будут заменены следующие настройки" };
                static string Yes(bool value) => value ? "да" : "нет";
                if (pending.Appearance is { } a) lines.Add($"Тема {a.Theme} ({a.Light} / {a.Dark}), ромадзи — {Yes(a.Romaji)}");
                if (pending.Playback is { } p) lines.Add($"Качество {p.Quality}, автопереход — {Yes(p.AutoNext)}, пропуск — {Yes(p.AutoSkip)}, синхронизация — {p.Sync}, учёт пропусков — {Yes(p.KeepEpisodeGaps)}");
                if (pending.Captions is { } c) lines.Add($"Субтитры {c.Language}, ASS — {Yes(c.Studio)}, {c.Font} {c.Size}, позиция {c.Position}");
                if (pending.Captions?.Style is { } style)
                {
                    lines.Add($"Насыщенность {style.FontWeight}, текст {style.TextColor}, обводка {style.OutlineColor} шириной {style.OutlineWidth}, тень — {Yes(style.ShadowEnabled)}");
                    lines.Add($"Фон {style.BackgroundStyle}, непрозрачность {style.BackgroundOpacity:P0}, максимум строк — {style.MaxLines}");
                }
                preview.Text = string.Join(Environment.NewLine, lines);
                accept.Visibility = Visibility.Visible;
            }
            catch { preview.Text = "Не удалось прочитать файл настроек. Проверьте формат, версию и размер (до 64 КБ)."; }
        };
        accept.Click += (_, _) =>
        {
            if (pending is null) return;
            apply(pending);
            accept.Visibility = Visibility.Collapsed;
            preview.Text = "Проверьте параметры и нажмите «Сохранить» или «Отмена».";
        };
        foreach (var element in new UIElement[] { appearance, playback, captions, export, import, preview, accept }) panel.Children.Add(element);
        return SidebarSection("Перенос настроек", panel, false);
    }
}
