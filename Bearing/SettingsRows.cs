using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Gifa.UI;

internal enum SettingsIcon { Target, Compass, Update }

internal static class SettingsRows
{
    private static readonly ControlTemplate SwitchTemplate = CreateSwitchTemplate();
    private static readonly ControlTemplate SectionDisclosure = CreateDisclosureTemplate(section: true);
    private static readonly ControlTemplate SmallDisclosure = CreateDisclosureTemplate(section: false);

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

    internal static Border Rule(FrameworkElement content, double minHeight = 0, Thickness padding = default)
    {
        var border = new Border { Child = content, MinHeight = minHeight, BorderThickness = new Thickness(0, 0, 0, 1), Padding = padding };
        border.SetResourceReference(Border.BorderBrushProperty, "SeparatorBrush");
        return border;
    }

    internal static Border Heading(string title, SettingsIcon icon, Button? action = null)
    {
        var header = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        if (action is not null)
        {
            DockPanel.SetDock(action, Dock.Right);
            action.Margin = new Thickness(8, 0, 0, 0);
            header.Children.Add(action);
        }
        header.Children.Add(Title(title, icon));
        return Rule(header, 34, new Thickness(0, 0, 0, 7));
    }

    internal static Border Row(string title, FrameworkElement control, string? subtitle = null)
    {
        var layout = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(control, Dock.Right);
        control.VerticalAlignment = VerticalAlignment.Center;
        control.Margin = new Thickness(10, 0, 0, 0);
        layout.Children.Add(control);
        layout.Children.Add(Caption(title, subtitle is null ? null : Text(subtitle, muted: true, size: 12)));
        return Rule(layout, 46, new Thickness(2, 7, 2, 7));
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

    internal static Border SwitchRow(string title, TextBlock subtitle, out CheckBox toggle)
    {
        toggle = Switch(title, subtitle);
        return Rule(toggle, 46);
    }

    internal static Expander Details(string title, FrameworkElement content, SettingsIcon? icon = null)
    {
        var details = new Expander
        {
            Header = icon is { } kind ? Title(title, kind) : Text(title, muted: true, size: 12),
            Content = content, Template = icon is null ? SmallDisclosure : SectionDisclosure
        };
        AutomationProperties.SetName(details, title);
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

    private static DockPanel Title(string title, SettingsIcon icon)
    {
        var row = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        var glyph = new Path
        {
            Width = 17, Height = 17, Stretch = Stretch.Uniform, StrokeThickness = 1.25,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center,
            Data = Geometry.Parse(icon switch
            {
                SettingsIcon.Target => "M 12,4.5 A 7.5,7.5 0 1 1 12,19.5 A 7.5,7.5 0 1 1 12,4.5 M 12,2.5 V 6.5 M 12,17.5 V 21.5 M 2.5,12 H 6.5 M 17.5,12 H 21.5",
                SettingsIcon.Compass => "M 12,3 A 9,9 0 1 1 12,21 A 9,9 0 1 1 12,3 M 15.6,8.4 L 13.5,13.5 L 8.4,15.6 L 10.5,10.5 Z",
                _ => "M 20,10 A 8,8 0 0 0 5.5,7 M 4,14 A 8,8 0 0 0 18.5,17 M 20,5 V 10 H 15 M 4,19 V 14 H 9"
            })
        };
        glyph.SetResourceReference(Shape.StrokeProperty, "MutedBrush");
        DockPanel.SetDock(glyph, Dock.Left);
        row.Children.Add(glyph);
        var text = Text(title);
        text.FontWeight = FontWeights.SemiBold;
        text.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(text);
        return row;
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

    private static ControlTemplate CreateDisclosureTemplate(bool section)
    {
        var headerFrame = new FrameworkElementFactory(typeof(Border), "Frame");
        headerFrame.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        headerFrame.SetValue(Border.BorderThicknessProperty, section ? new Thickness(0, 0, 0, 1) : new Thickness(1));
        if (section) headerFrame.SetResourceReference(Border.BorderBrushProperty, "SeparatorBrush");
        headerFrame.SetValue(Border.PaddingProperty, section ? new Thickness(0, 5, 0, 7) : new Thickness(0, 2, 0, 2));
        var header = new FrameworkElementFactory(typeof(DockPanel));
        header.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        var indicator = new FrameworkElementFactory(typeof(Path), "Chevron");
        indicator.SetValue(DockPanel.DockProperty, section ? Dock.Right : Dock.Left);
        indicator.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        indicator.SetValue(FrameworkElement.MarginProperty, section ? new Thickness(8, 0, 6, 0) : new Thickness(0, 0, 5, 0));
        indicator.SetValue(UIElement.RenderTransformOriginProperty, new Point(.5, .5));
        indicator.SetValue(Path.DataProperty, Geometry.Parse(section ? "M 1,1 L 5,5 L 1,9" : "M 1,0 L 6,3.5 L 1,7 Z"));
        if (section)
        {
            indicator.SetResourceReference(Shape.StrokeProperty, "MutedBrush");
            indicator.SetValue(Shape.StrokeThicknessProperty, 1.5d);
        }
        else indicator.SetResourceReference(Shape.FillProperty, "MutedBrush");
        header.AppendChild(indicator);
        header.AppendChild(PresentContent());
        headerFrame.AppendChild(header);
        var headerTemplate = new ControlTemplate(typeof(ToggleButton)) { VisualTree = headerFrame };
        var expanded = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
        expanded.Setters.Add(new Setter(UIElement.RenderTransformProperty, new RotateTransform(90), "Chevron"));
        headerTemplate.Triggers.Add(expanded);
        AddFocusAndDisabled(headerTemplate);

        var layout = new FrameworkElementFactory(typeof(DockPanel));
        var button = new FrameworkElementFactory(typeof(ToggleButton), "HeaderSite");
        button.SetValue(DockPanel.DockProperty, Dock.Top);
        button.SetValue(FrameworkElement.MinHeightProperty, section ? 34d : 22d);
        button.SetValue(FrameworkElement.MarginProperty, new Thickness(0));
        button.SetValue(FrameworkElement.CursorProperty, Cursors.Hand);
        if (!section) button.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
        button.SetValue(Control.TemplateProperty, headerTemplate);
        button.SetBinding(ContentControl.ContentProperty, new Binding(nameof(Expander.Header)) { RelativeSource = RelativeSource.TemplatedParent });
        button.SetBinding(ToggleButton.IsCheckedProperty, new Binding(nameof(Expander.IsExpanded))
        { Mode = BindingMode.TwoWay, RelativeSource = RelativeSource.TemplatedParent });
        button.SetBinding(AutomationProperties.NameProperty, new Binding
        { Path = new PropertyPath("(0)", AutomationProperties.NameProperty), RelativeSource = RelativeSource.TemplatedParent });
        layout.AppendChild(button);
        var body = PresentContent("ExpandSite");
        body.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
        layout.AppendChild(body);
        var template = new ControlTemplate(typeof(Expander)) { VisualTree = layout };
        var open = new Trigger { Property = Expander.IsExpandedProperty, Value = true };
        open.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "ExpandSite"));
        template.Triggers.Add(open);
        return template;
    }

    private static FrameworkElementFactory PresentContent(string? name = null)
    {
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter), name);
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
