using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;

namespace StarryUnrealManager.Helpers;

/// <summary>
/// 按钮动效：按下时轻轻缩小、松开回弹；Lift 打开时悬停会上浮一点，用在主页磁贴这类卡片按钮上。
/// </summary>
public static class ButtonMotion
{
    private static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(150);
    private static readonly Vector3 PressedScale = new(0.96f, 0.96f, 1);
    private static readonly Vector3 LiftOffset = new(0, -3, 0);

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(ButtonMotion), new PropertyMetadata(false, OnIsEnabledChanged));

    public static readonly DependencyProperty LiftProperty = DependencyProperty.RegisterAttached(
        "Lift", typeof(bool), typeof(ButtonMotion), new PropertyMetadata(false));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    public static bool GetLift(DependencyObject element) => (bool)element.GetValue(LiftProperty);

    public static void SetLift(DependencyObject element, bool value) => element.SetValue(LiftProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element || e.NewValue is not true)
            return;

        element.ScaleTransition = new Vector3Transition { Duration = Duration };
        element.TranslationTransition = new Vector3Transition { Duration = Duration };
        element.SizeChanged += (_, args) =>
            element.CenterPoint = new Vector3((float)args.NewSize.Width / 2, (float)args.NewSize.Height / 2, 0);
        // 按钮会把按下、松开事件标成已处理，要连已处理的一起收
        element.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPressed), true);
        element.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnReleased), true);
        element.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnReleased), true);
        element.PointerEntered += OnEntered;
        element.PointerExited += OnExited;
    }

    private static void OnPressed(object sender, PointerRoutedEventArgs e) => ((UIElement)sender).Scale = PressedScale;

    private static void OnReleased(object sender, PointerRoutedEventArgs e) => ((UIElement)sender).Scale = Vector3.One;

    private static void OnEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is UIElement element && GetLift(element))
            element.Translation = LiftOffset;
    }

    private static void OnExited(object sender, PointerRoutedEventArgs e)
    {
        var element = (UIElement)sender;
        element.Scale = Vector3.One;
        if (GetLift(element))
            element.Translation = Vector3.Zero;
    }
}
