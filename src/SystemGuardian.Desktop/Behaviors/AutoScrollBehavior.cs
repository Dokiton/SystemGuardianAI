using System.Windows;
using System.Windows.Controls;

namespace SystemGuardian.Desktop.Behaviors;

/// <summary>
/// Attached property for a ScrollViewer: scrolls to the bottom whenever its content grows
/// (new chat message or streamed text), so the view needs no code-behind.
/// Usage: &lt;ScrollViewer b:AutoScrollBehavior.IsEnabled="True"&gt;
/// </summary>
public static class AutoScrollBehavior
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(AutoScrollBehavior), new PropertyMetadata(false, OnChanged));

    public static bool GetIsEnabled(DependencyObject d) => (bool)d.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject d, bool value) => d.SetValue(IsEnabledProperty, value);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer sv) return;
        sv.ScrollChanged -= OnScrollChanged;
        if ((bool)e.NewValue) sv.ScrollChanged += OnScrollChanged;
    }

    private static void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange > 0) ((ScrollViewer)sender).ScrollToEnd();
    }
}
