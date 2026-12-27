using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Gifa.UI;

internal static class SettingsRows
{
    private static readonly ControlTemplate SwitchTemplate = CreateSwitchTemplate();

    internal static TextBlock Text(string value, bool muted = false, double size = 13)
    {
        var text = new TextBlock { Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap };
        text.SetResourceReference(TextBlock.ForegroundProperty, muted ? "MutedBrush" : "TextBrush");
        return text;
    }

    internal static Button Button(string label, bool small = true, string? style = null)
    {
        var button = new Button
        {
            Content = label, MinHeight = small ? 28 : 31, FontSize = 12,
            Padding = new Thickness(small ? 9 : 11, 2, small ? 9 : 11, 2), Margin = new Thickness(0)
        };
        if (style is not null) button.SetResourceReference(FrameworkElement.StyleProperty, style);
        return button;
    }

    internal static Border Rule(FrameworkElement content, double minHeight = 0, Thickness padding = default, bool separator = true)
    {
        var border = new Border { Child = content, MinHeight = minHeight, BorderThickness = new Thickness(0, 0, 0, separator ? 1 : 0), Padding = padding };
        border.SetResourceReference(Border.BorderBrushProperty, "SeparatorBrush");
        return border;
    }

    internal static SettingsSection Section(string title, string symbol, FrameworkElement content, Button? action = null, bool expanded = true)
    {
        var section = new SettingsSection { Header = title, Tag = symbol, Content = content, HeaderAction = action, IsExpanded = expanded };
        section.SetResourceReference(FrameworkElement.StyleProperty, "SettingsSection");
        if (action is not null)
            action.Margin = new Thickness(0);
        return section;
    }

    internal static Border Row(string title, FrameworkElement control, string? subtitle = null, bool separator = true)
    {
        var layout = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(control, Dock.Right);
        control.VerticalAlignment = VerticalAlignment.Center;
        control.Margin = new Thickness(10, 0, 0, 0);
        layout.Children.Add(control);
        layout.Children.Add(Caption(title, subtitle is null ? null : Text(subtitle, muted: true, size: 12)));
        return Rule(layout, 46, new Thickness(2, 7, 2, 7), separator);
    }

    internal static CheckBox Switch(string title, TextBlock? subtitle = null)
    {
        var toggle = new CheckBox
        {
            Content = Caption(title, subtitle), Template = SwitchTemplate,
            Margin = new Thickness(0), MinHeight = subtitle is null ? 31 : 45, Cursor = Cursors.Hand
        };
        AutomationProperties.SetName(toggle, title);
        return toggle;
    }

    internal static Border SwitchRow(string title, TextBlock subtitle, out CheckBox toggle, bool separator = true)
    {
        toggle = Switch(title, subtitle);
        return Rule(toggle, 46, separator: separator);
    }

    internal static Expander Details(string title, FrameworkElement content)
    {
        var details = new Expander { Header = title, Content = content };
        details.SetResourceReference(FrameworkElement.StyleProperty, "HelpExpander");
        return details;
    }

    private static StackPanel Caption(string title, TextBlock? subtitle)
    {
        var caption = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var text = Text(title);
        text.FontWeight = FontWeights.Medium;
        caption.Children.Add(text);
        if (subtitle is not null)
        {
            subtitle.Margin = new Thickness(0, 2, 0, 0);
            caption.Children.Add(subtitle);
        }
        return caption;
    }

    private static ControlTemplate CreateSwitchTemplate()
    {
        var frame = new FrameworkElementFactory(typeof(Border), "Frame");
        frame.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        frame.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        frame.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        frame.SetValue(Border.PaddingProperty, new Thickness(1, 6, 1, 6));
        var layout = new FrameworkElementFactory(typeof(DockPanel));
        var track = new FrameworkElementFactory(typeof(Border), "Track");
        track.SetValue(DockPanel.DockProperty, Dock.Right);
        track.SetValue(FrameworkElement.WidthProperty, 32d);
        track.SetValue(FrameworkElement.HeightProperty, 18d);
        track.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        track.SetValue(FrameworkElement.MarginProperty, new Thickness(10, 0, 0, 0));
        track.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
        track.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        track.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
        track.SetResourceReference(Border.BackgroundProperty, "SwitchOffBrush");
        var thumb = new FrameworkElementFactory(typeof(Ellipse), "Thumb");
        thumb.SetValue(FrameworkElement.WidthProperty, 12d);
        thumb.SetValue(FrameworkElement.HeightProperty, 12d);
        thumb.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
        thumb.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        thumb.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 0, 2, 0));
        thumb.SetResourceReference(Shape.FillProperty, "SwitchThumbBrush");
        track.AppendChild(thumb);
        layout.AppendChild(track);
        layout.AppendChild(PresentContent());
        frame.AppendChild(layout);
        var template = new ControlTemplate(typeof(CheckBox)) { VisualTree = frame };
        var enabled = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
        enabled.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("SwitchOnBrush"), "Track"));
        enabled.Setters.Add(new Setter(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right, "Thumb"));
        enabled.Setters.Add(new Setter(Shape.FillProperty, new DynamicResourceExtension("SwitchThumbOnBrush"), "Thumb"));
        template.Triggers.Add(enabled);
        AddFocusAndDisabled(template);
        return template;
    }

    private static FrameworkElementFactory PresentContent()
    {
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetBinding(ContentPresenter.ContentProperty, new Binding(nameof(ContentControl.Content))
        { RelativeSource = RelativeSource.TemplatedParent });
        return presenter;
    }

    private static void AddFocusAndDisabled(ControlTemplate template)
    {
        var focused = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
        focused.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("FocusBrush"), "Frame"));
        template.Triggers.Add(focused);
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, .48d, "Frame"));
        template.Triggers.Add(disabled);
    }
}
