using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace WinShikiPlayer;

public sealed partial class MainWindow
{
    private UIElement Anime365Settings() => Anime365Editor(null);

    private async Task<bool> ConnectAnime365Async()
    {
        if (_dialogOpen) return false;
        _dialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = "Подключить Anime365", XamlRoot = Root.XamlRoot,
                RequestedTheme = Root.RequestedTheme, CloseButtonText = "Отмена"
            };
            var connected = false;
            dialog.Content = Anime365Editor(() => { connected = true; dialog.Hide(); });
            await dialog.ShowAsync();
            return connected;
        }
        finally { _dialogOpen = false; }
    }

    private StackPanel Anime365Editor(Action? onConnected)
    {
        var client = _services.Anime365;
        var panel = new StackPanel { Spacing = 8 };
        var token = new PasswordBox { Header = "Токен Anime365", PlaceholderText = "Вставьте новый токен" };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var connect = new Button();
        var check = new Button { Content = "Проверить подписку" };
        var disconnect = new Button { Content = "Отключить" };
        var buttons = new Controls.FlowPanel { Spacing = 6 };
        buttons.Children.Add(connect);
        buttons.Children.Add(check);
        if (onConnected == null) buttons.Children.Add(disconnect);
        panel.Children.Add(new TextBlock
        {
            Text = "Войдите на Anime365 и получите токен. Для просмотра нужна подписка. Изменения подключения применяются сразу.",
            TextWrapping = TextWrapping.Wrap
        });
        var links = new Controls.FlowPanel { Spacing = 6 };
        foreach (var (title, path) in new[] { ("Войти", "users/login"), ("Получить токен", "api/accessToken?app=app-57bab1aa36c3c55e0315233c"), ("Подписка", "support") })
            links.Children.Add(new HyperlinkButton { Content = title, NavigateUri = new($"https://smotret-anime.org/{path}") });
        panel.Children.Add(links);
        panel.Children.Add(token);
        panel.Children.Add(buttons);
        panel.Children.Add(status);

        void Refresh()
        {
            var saved = client.Connected;
            connect.Content = saved ? "Заменить токен" : "Подключить";
            check.Visibility = disconnect.Visibility = saved ? Visibility.Visible : Visibility.Collapsed;
            status.Text = saved ? "Токен сохранён в хранилище Windows." : "Anime365 не подключён.";
        }

        CancellationTokenSource? pending = null;
        panel.Unloaded += (_, _) => { pending?.Cancel(); token.Password = ""; };
        async Task VerifyAsync(bool replace)
        {
            if (pending != null) return;
            using var request = new CancellationTokenSource();
            pending = request;
            token.IsEnabled = connect.IsEnabled = check.IsEnabled = disconnect.IsEnabled = false;
            status.Text = "Проверяем подписку…";
            try
            {
                if (replace) await client.ConnectAsync(token.Password, request.Token);
                else if (!await client.CheckAsync(request.Token))
                {
                    status.Text = "Проверьте токен и подписку Anime365.";
                    return;
                }
                request.Token.ThrowIfCancellationRequested();
                token.Password = "";
                Refresh();
                status.Text = "Подписка Anime365 активна.";
                onConnected?.Invoke();
            }
            catch (OperationCanceledException) { }
            catch (UnauthorizedAccessException) { status.Text = "Проверьте токен и подписку Anime365."; }
            catch (ArgumentException) { status.Text = "Введите токен Anime365."; }
            catch (Exception) { status.Text = "Не удалось проверить подключение Anime365."; }
            finally
            {
                pending = null;
                token.IsEnabled = connect.IsEnabled = check.IsEnabled = disconnect.IsEnabled = true;
            }
        }

        connect.Click += async (_, _) => await VerifyAsync(true);
        check.Click += async (_, _) => await VerifyAsync(false);
        disconnect.Click += (_, _) =>
        {
            try { client.Disconnect(); token.Password = ""; Refresh(); }
            catch (Exception) { status.Text = "Не удалось удалить токен Anime365."; }
        };
        Refresh();
        return panel;
    }
}
