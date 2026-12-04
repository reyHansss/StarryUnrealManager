using Microsoft.UI.Xaml;

namespace StarryUnrealManager.Helpers;

/// <summary>
/// 页面在外壳顶栏显示的副标题和右侧操作。标题和图标取侧栏当前选中项，页面里不再放大标题。
/// </summary>
public static class PageHeader
{
    public static readonly DependencyProperty SubtitleProperty =
        DependencyProperty.RegisterAttached("Subtitle", typeof(string), typeof(PageHeader), new PropertyMetadata(null));

    public static readonly DependencyProperty ActionsProperty =
        DependencyProperty.RegisterAttached("Actions", typeof(UIElement), typeof(PageHeader), new PropertyMetadata(null));

    public static string? GetSubtitle(DependencyObject element) => (string?)element.GetValue(SubtitleProperty);

    public static void SetSubtitle(DependencyObject element, string? value) => element.SetValue(SubtitleProperty, value);

    public static UIElement? GetActions(DependencyObject element) => (UIElement?)element.GetValue(ActionsProperty);

    public static void SetActions(DependencyObject element, UIElement? value) => element.SetValue(ActionsProperty, value);
}
