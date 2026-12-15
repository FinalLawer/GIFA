using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Gifa.UI;
using Forms = System.Windows.Forms;

namespace Gifa.Bearing;

internal sealed class MarkerPlacementEditor : Window
{
    private readonly BearingMarker marker = new(placing: true);
    private readonly TextBlock radius = SettingsRows.Text(string.Empty, muted: true, size: 12);
    private readonly System.Drawing.Rectangle workArea;
    private readonly System.Drawing.Rectangle? target;

    internal MarkerPlacement Placement { get; private set; }
    internal bool Locked { get; private set; }

    internal MarkerPlacementEditor(Window launcher, MarkerPlacement initial, System.Drawing.Rectangle? gameScreen)
    {
        Placement = initial;
        target = gameScreen;
        workArea = gameScreen is { } screen ? Forms.Screen.FromRectangle(screen).WorkingArea : Forms.Screen.FromHandle(new WindowInteropHelper(launcher).Handle).WorkingArea;
        Title = "摆放方位标记";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;

        var body = new StackPanel();
        var heading = new DockPanel();
        radius.Margin = new Thickness(16, 0, 0, 0);
        radius.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(radius, Dock.Right);
        heading.Children.Add(radius);
        var title = SettingsRows.Text(Title, size: 13);
        title.FontWeight = FontWeights.SemiBold;
        heading.Children.Add(title);
        body.Children.Add(heading);
        var hint = SettingsRows.Text("点击圆环后可按 Enter 锁定、Esc 取消 · 滚轮调大小", muted: true, size: 12);
        hint.Margin = new Thickness(0, 4, 0, 9);
        hint.ToolTip = "在圆环上按 Enter 锁定、Esc 取消；方向键微调。";
        body.Children.Add(hint);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var reset = SettingsRows.Button("恢复默认", style: "QuietButton");
        var cancel = SettingsRows.Button("取消", style: "QuietButton");
        var apply = SettingsRows.Button("锁定位置", style: "PrimaryButton");
        reset.ToolTip = "恢复默认位置和大小；锁定后才保存。";
        reset.Click += (_, _) => Change(MarkerPlacement.Default);
        cancel.Click += (_, _) => Close();
        apply.Click += (_, _) => Lock();
        apply.Margin = new Thickness(6, 0, 0, 0);
        actions.Children.Add(reset);
        actions.Children.Add(cancel);
        actions.Children.Add(apply);
        body.Children.Add(actions);
        var frame = new Border
        {
            Child = body, Padding = new Thickness(12, 8, 12, 8), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1)
        };
        frame.SetResourceReference(Border.BackgroundProperty, "DialogBrush");
        frame.SetResourceReference(Border.BorderBrushProperty, "StrongBorderBrush");
        Content = frame;
        marker.PlacementChanged += Change;
        marker.PreviewKeyDown += PlacementKeyDown;
        PreviewKeyDown += PlacementKeyDown;
        Loaded += (_, _) => PositionToolbar();
        SizeChanged += (_, _) => { if (IsLoaded) PositionToolbar(); };
        RefreshSize();
    }

    internal void ShowPlacement()
    {
        marker.Draw(Placement, null, null);
        Show();
        PositionToolbar();
    }

    private void Change(MarkerPlacement next)
    {
        if (target is { } area)
            next = next with
            {
                X = Math.Clamp(next.X ?? area.Left + 260, area.Left, area.Right - 1),
                Y = Math.Clamp(next.Y ?? area.Top + 260, area.Top, area.Bottom - 1)
            };
        if (next == Placement || !next.Valid) return;
        Placement = next;
        marker.Draw(Placement, null, null);
        RefreshSize();
    }

    private void RefreshSize() => radius.Text = $"半径 {Placement.Radius} px";

    private void Lock()
    {
        Locked = true;
        Close();
    }

    private void PlacementKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape) { args.Handled = true; Close(); return; }
        if (args.Key == Key.Enter && args.OriginalSource is not Button) { args.Handled = true; Lock(); return; }
        var direction = args.Key switch
        {
            Key.Left => new Vector(-1, 0), Key.Right => new Vector(1, 0),
            Key.Up => new Vector(0, -1), Key.Down => new Vector(0, 1), _ => new Vector()
        };
        if (direction.LengthSquared == 0) return;
        var step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 10 : 1;
        var point = MarkerDesktop.Constrain(MarkerDesktop.Locate(Placement) + direction * step);
        args.Handled = true;
        Change(Placement with { X = (int)point.X, Y = (int)point.Y });
    }

    private void PositionToolbar()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out var bounds)) return;
        var gap = (int)Math.Round(Math.Max(96u, GetDpiForWindow(handle)) * 16d / 96);
        var left = workArea.Left + Math.Max(0, (workArea.Width - (bounds.Right - bounds.Left)) / 2);
        var top = Math.Max(workArea.Top, workArea.Bottom - (bounds.Bottom - bounds.Top) - gap);
        SetWindowPos(handle, new IntPtr(-1), left, top, 0, 0, 0x0011);
    }

    protected override void OnClosed(EventArgs args)
    {
        marker.Close();
        base.OnClosed(args);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PixelRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32")] private static extern bool GetWindowRect(IntPtr window, out PixelRect bounds);
    [DllImport("user32")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int left, int top, int width, int height, uint flags);
}
