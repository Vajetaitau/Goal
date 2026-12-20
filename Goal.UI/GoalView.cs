using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Goal.UI;

public sealed class GoalView : Border
{
    public GoalView()
    {
        Background = Brushes.White;
        Padding = new Thickness(24);
        Child = new TextBlock
        {
            Text = "What is your goal?",
            FontSize = 28,
            Foreground = Brushes.Black,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
    }
}
