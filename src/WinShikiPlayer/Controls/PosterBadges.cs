using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using WinShikiPlayer.Core;

namespace WinShikiPlayer.Controls;

public sealed class PosterBadges : Grid
{
    public PosterBadges()
    {
        DataContextChanged += (_, args) => Render(args.NewValue as AnimeCard);
    }

    private static Brush Brush(string key) => App.Resource<Brush>(key);

    private void Render(AnimeCard? card)
    {
        Children.Clear();
        if (card is null) return;
        var row = Tag as string == "row";
        var schedule = Tag as string == "calendar";
        var release = card.IsRelease && card.EpisodeBadge is not null;
        var padding = row ? 3 : 6;
        if (!row) AddCounter(card.Score, Brush(schedule ? "TextBrush" : "ScoreBrush"),
            release ? HorizontalAlignment.Left : HorizontalAlignment.Right, padding);
        if (card.EpisodeBadge is { } episodes)
            AddCounter(episodes, Brush(card.HasNewEpisodes ? "AccentBrush" : "TextBrush"),
                release ? HorizontalAlignment.Right : HorizontalAlignment.Left, padding);
        if (card.ListStatus is not { } status) return;

        var color = status switch
        {
            "watching" or "rewatching" => Brush("AccentBrush"),
            "completed" => Brush("GoodBrush"),
            "planned" => new SolidColorBrush(ColorHelper.FromArgb(255, 164, 125, 245)),
            "on_hold" => Brush("ScoreBrush"),
            _ => Brush("MutedBrush")
        };
        var dot = new Ellipse { Width = 10, Height = 10, Fill = color, VerticalAlignment = VerticalAlignment.Center };
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        content.Children.Add(dot);
        var label = new TextBlock { Text = MainWindow.StatusLabel(status), Foreground = Brush("TextBrush"),
            FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed };
        content.Children.Add(label);
        var badge = new Border { Child = content, CornerRadius = new(12), Height = 20, Padding = new(5, 0, 5, 0),
            Margin = new(padding), Background = Brush("CanvasBrush"), HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom };
        AutomationProperties.SetName(badge, label.Text);
        badge.PointerEntered += (_, _) => label.Visibility = Visibility.Visible;
        badge.PointerExited += (_, _) => label.Visibility = Visibility.Collapsed;
        Children.Add(badge);
    }

    private void AddCounter(string text, Brush color, HorizontalAlignment side, int padding)
    {
        var label = new TextBlock { Text = text, FontSize = padding == 3 ? 10 : 11,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = color };
        Children.Add(new Border { Background = Brush("CanvasBrush"), Opacity = 0.94, CornerRadius = new(5),
            HorizontalAlignment = side, VerticalAlignment = VerticalAlignment.Top, Margin = new(padding),
            Padding = new(5, 2, 5, 2), IsHitTestVisible = false, Child = label });
    }
}
