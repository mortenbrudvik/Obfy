using System.Windows;
using System.Windows.Controls;

namespace WpfRewriteLib.Controls;

public class StatusBadge : UserControl
{
    public static readonly DependencyProperty BadgeTextProperty =
        DependencyProperty.Register(
            "BadgeText",
            typeof(string),
            typeof(StatusBadge),
            new PropertyMetadata(string.Empty));

    public static readonly RoutedEvent BadgeClickedEvent =
        EventManager.RegisterRoutedEvent(
            "BadgeClicked",
            RoutingStrategy.Bubble,
            typeof(RoutedEventHandler),
            typeof(StatusBadge));

    public string BadgeText
    {
        get => (string)GetValue(BadgeTextProperty);
        set => SetValue(BadgeTextProperty, value);
    }

    public event RoutedEventHandler BadgeClicked
    {
        add => AddHandler(BadgeClickedEvent, value);
        remove => RemoveHandler(BadgeClickedEvent, value);
    }

    public void RaiseBadgeClicked()
    {
        RaiseEvent(new RoutedEventArgs(BadgeClickedEvent, this));
    }
}
