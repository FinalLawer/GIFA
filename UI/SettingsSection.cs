using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;

namespace Gifa.UI;

public sealed class SettingsSection : Expander
{
    public static readonly DependencyProperty HeaderActionProperty = DependencyProperty.Register(
        nameof(HeaderAction), typeof(object), typeof(SettingsSection));

    public object? HeaderAction
    {
        get => GetValue(HeaderActionProperty);
        set => SetValue(HeaderActionProperty, value);
    }
}

public sealed class ExpanderReveal : Decorator
{
    public static readonly DependencyProperty IsExpandedProperty = DependencyProperty.Register(
        nameof(IsExpanded), typeof(bool), typeof(ExpanderReveal), new PropertyMetadata(false,
            (element, args) => ((ExpanderReveal)element).Change((bool)args.NewValue)));

    private static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        "Progress", typeof(double), typeof(ExpanderReveal), new FrameworkPropertyMetadata(
            0d, FrameworkPropertyMetadataOptions.AffectsMeasure,
            (element, args) => element.SetValue(ChevronAngleKey, 90 * (double)args.NewValue)));

    private static readonly DependencyPropertyKey ChevronAngleKey = DependencyProperty.RegisterReadOnly(
        nameof(ChevronAngle), typeof(double), typeof(ExpanderReveal), new PropertyMetadata(0d));

    public static readonly DependencyProperty ChevronAngleProperty = ChevronAngleKey.DependencyProperty;

    public ExpanderReveal()
    {
        ClipToBounds = true;
        IsHitTestVisible = false;
        Visibility = Visibility.Collapsed;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.None);
    }

    public bool IsExpanded
    {
        get => (bool)GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    public double ChevronAngle => (double)GetValue(ChevronAngleProperty);

    private void Change(bool expanded)
    {
        var from = (double)GetValue(ProgressProperty);
        var to = expanded ? 1d : 0d;
        if (expanded) Visibility = Visibility.Visible;
        IsHitTestVisible = expanded;
        KeyboardNavigation.SetTabNavigation(this, expanded ? KeyboardNavigationMode.Continue : KeyboardNavigationMode.None);

        if (!IsLoaded || !IsVisible || !SystemParameters.ClientAreaAnimation || Math.Abs(to - from) < .001)
        {
            BeginAnimation(ProgressProperty, null);
            SetValue(ProgressProperty, to);
            if (!expanded) Visibility = Visibility.Collapsed;
            return;
        }

        SetValue(ProgressProperty, to);
        var animation = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
            FillBehavior = FillBehavior.Stop
        };
        if (!expanded)
            animation.Completed += (_, _) =>
            {
                if (!IsExpanded && (double)GetValue(ProgressProperty) < .001) Visibility = Visibility.Collapsed;
            };
        BeginAnimation(ProgressProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child is not { } content) return default;
        // Keep the content at its natural height while its clipped viewport grows or shrinks.
        content.Measure(new Size(constraint.Width, double.PositiveInfinity));
        return new Size(content.DesiredSize.Width, content.DesiredSize.Height * (double)GetValue(ProgressProperty));
    }

    protected override Size ArrangeOverride(Size size)
    {
        if (Child is { } content) content.Arrange(new Rect(0, 0, size.Width, content.DesiredSize.Height));
        return size;
    }
}
