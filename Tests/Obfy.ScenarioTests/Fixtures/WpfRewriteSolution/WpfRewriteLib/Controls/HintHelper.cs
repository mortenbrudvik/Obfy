using System.Windows;

namespace WpfRewriteLib.Controls;

public static class HintHelper
{
    public static readonly DependencyProperty TagHintProperty =
        DependencyProperty.RegisterAttached(
            "TagHint",
            typeof(string),
            typeof(HintHelper),
            new PropertyMetadata(string.Empty));

    public static string GetTagHint(DependencyObject element) =>
        (string)element.GetValue(TagHintProperty);

    public static void SetTagHint(DependencyObject element, string value) =>
        element.SetValue(TagHintProperty, value);

    public static string FormatTag(string value) => $"[{value}]";
}
