using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Gifa.Bearing;

internal abstract class BearingDialog : Window
{
    protected StackPanel Body { get; } = new() { Margin = new Thickness(14) };
    protected TextBlock Hint { get; } = new() { Margin = new Thickness(0, 6, 0, 6), TextWrapping = TextWrapping.Wrap };

    protected BearingDialog(Window owner, string title)
    {
        Owner = owner;
        Title = title;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = 560;
        SetResourceReference(BackgroundProperty, "BackgroundBrush");
        Hint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        Content = Body;
    }

    protected void AddButtons(Func<bool> commit)
    {
        Body.Children.Add(Hint);
        var row = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var save = new Button { Content = "保存", IsDefault = true };
        save.Click += (_, _) => { if (commit()) DialogResult = true; };
        row.Children.Add(save);
        row.Children.Add(new Button { Content = "取消", IsCancel = true });
        Body.Children.Add(row);
    }
}

internal sealed class BearingRoiEditor : BearingDialog
{
    private readonly Canvas preview;
    private readonly Image image = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
    private FrameArea displayArea = FrameArea.Entire;
    private readonly Ellipse ring = new() { Stroke = Brushes.LightSeaGreen, StrokeThickness = 2, IsHitTestVisible = false };
    private readonly Ellipse center = new() { Width = 5, Height = 5, Fill = Brushes.White, IsHitTestVisible = false };
    private readonly TextBox centerX = new() { Width = 67, MaxLength = 16 };
    private readonly TextBox centerY = new() { Width = 67, MaxLength = 16 };
    private readonly TextBox radius = new() { Width = 67, MaxLength = 16 };
    private readonly int videoWidth;
    private readonly int videoHeight;
    private readonly string help;
    private bool writing;
    internal BearingRoi Roi { get; private set; }

    internal BearingRoiEditor(Window owner, BearingRoi initial, RgbaSquare? frame, int videoWidth, int videoHeight,
        Func<BearingRoi, Task<(RgbaSquare? Frame, int Width, int Height, FrameArea Area)>> captureZoom, FrameArea? patch = null)
        : base(owner, "校准视频小地图")
    {
        Roi = initial;
        this.videoWidth = videoWidth;
        this.videoHeight = videoHeight;
        var aspect = videoWidth > 0 && videoHeight > 0 ? (double)videoWidth / videoHeight : 16d / 9;
        if (patch.HasValue) { aspect = 1; displayArea = patch.Value; }
        var w = Math.Min(500, 296 * aspect);
        var h = w / aspect;
        preview = new Canvas { Width = w, Height = h, ClipToBounds = true, Background = Brushes.DimGray,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 10) };
        var overview = frame is { } rgba ? ToImage(rgba) : null;
        image.Source = overview;
        image.Width = w;
        image.Height = h;
        preview.Children.Add(image);
        preview.Children.Add(ring);
        preview.Children.Add(center);
        ToolTipService.SetToolTip(preview, "单击或拖动圆心；滚轮改变半径");
        preview.MouseLeftButtonDown += (_, args) =>
        {
            MoveCenter(args.GetPosition(preview));
            preview.CaptureMouse();
            args.Handled = true;
        };
        preview.MouseMove += (_, args) =>
        {
            if (preview.IsMouseCaptured && args.LeftButton == MouseButtonState.Pressed) MoveCenter(args.GetPosition(preview));
        };
        preview.MouseLeftButtonUp += (_, _) => preview.ReleaseMouseCapture();
        preview.MouseWheel += (_, args) =>
        {
            var step = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? .0005 : .005;
            Roi = Roi with { Radius = Math.Clamp(Roi.Radius + Math.Sign(args.Delta) * step, .01, .5) };
            WriteFields();
            args.Handled = true;
        };
        Body.Children.Add(preview);
        if (overview is not null && patch is null)
        {
            var zoom = new Button { Content = "放大圆心", HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 7) };
            zoom.Click += async (_, _) =>
            {
                if (displayArea != FrameArea.Entire)
                {
                    Display(overview, FrameArea.Entire, w, h);
                    zoom.Content = "放大圆心";
                    return;
                }
                zoom.IsEnabled = false;
                try
                {
                    var (closeup, width, height, area) = await captureZoom(Roi);
                    if (!IsVisible) return;
                    if (closeup is not { } result || area == FrameArea.Entire || (width, height) != (videoWidth, videoHeight))
                    {
                        Hint.Text = "无法读取圆心近景；可直接输入百分比。";
                        return;
                    }
                    Display(ToImage(result), area, h, h);
                    zoom.Content = "返回整帧";
                }
                finally { zoom.IsEnabled = true; }
            };
            Body.Children.Add(zoom);
        }
        var fields = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
        AddField(fields, "圆心 X (%)", centerX);
        AddField(fields, "圆心 Y (%)", centerY);
        AddField(fields, "半径 / 宽度 (%)", radius);
        Body.Children.Add(fields);
        help = frame is null ? "没有可读的视频预览。可输入百分比；播放视频并启用一个标记后可查看视频像素。" :
            "对准小地图真实圆心；滚轮调半径，Ctrl + 滚轮微调。预览为低分辨率视频像素。";
        if (patch != null)
            help = "已定位左上角小地图。拖动圆心、滚轮调大小。保存为新布局，仅关联当前攻略，取消会保留原设置。";
        Hint.Text = help;
        AddButtons(Commit);
        WriteFields();
    }

    private void AddField(WrapPanel fields, string name, TextBox input)
    {
        fields.Children.Add(new TextBlock { Text = name, Margin = new Thickness(10, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center });
        AutomationProperties.SetName(input, name);
        input.TextChanged += (_, _) =>
        {
            if (!writing && TryFields(out var value)) { Roi = value; RenderRoi(); }
        };
        fields.Children.Add(input);
    }

    private void Display(BitmapSource bitmap, FrameArea area, double width, double height)
    {
        displayArea = area;
        preview.Width = image.Width = width;
        preview.Height = image.Height = height;
        image.Source = bitmap;
        ring.Visibility = area == FrameArea.Entire ? Visibility.Visible : Visibility.Hidden;
        RenderRoi();
    }

    private void MoveCenter(Point point)
    {
        Roi = Roi with
        {
            CenterX = Math.Clamp(displayArea.X + point.X / preview.Width * displayArea.Width, .0001, .9999),
            CenterY = Math.Clamp(displayArea.Y + point.Y / preview.Height * displayArea.Height, .0001, .9999)
        };
        WriteFields();
    }

    private void WriteFields()
    {
        writing = true;
        centerX.Text = (Roi.CenterX * 100).ToString("0.#####", CultureInfo.CurrentCulture);
        centerY.Text = (Roi.CenterY * 100).ToString("0.#####", CultureInfo.CurrentCulture);
        radius.Text = (Roi.Radius * 100).ToString("0.#####", CultureInfo.CurrentCulture);
        writing = false;
        RenderRoi();
    }

    private void RenderRoi()
    {
        var point = new Point((Roi.CenterX - displayArea.X) / displayArea.Width * preview.Width,
            (Roi.CenterY - displayArea.Y) / displayArea.Height * preview.Height);
        var pixels = Roi.Radius / displayArea.Width * preview.Width;
        ring.Width = ring.Height = 2 * pixels;
        Canvas.SetLeft(ring, point.X - pixels);
        Canvas.SetTop(ring, point.Y - pixels);
        Canvas.SetLeft(center, point.X - center.Width / 2);
        Canvas.SetTop(center, point.Y - center.Height / 2);
        Hint.Text = help;
    }

    private bool Commit()
    {
        if (!TryFields(out var next)) { Hint.Text = "圆心坐标需在 0–100% 之间，半径需为视频宽度的 1–50%。"; return false; }
        if (videoWidth >= 64 && videoHeight >= 64 && FrameArea.Around(next, videoWidth, videoHeight, view: false) is null)
        { Hint.Text = "圆心离画面边缘太近，无法取样。"; return false; }
        Roi = next;
        return true;
    }

    private bool TryFields(out BearingRoi result)
    {
        result = default;
        if (!Parse(centerX.Text, out var horizontal) || !Parse(centerY.Text, out var vertical) || !Parse(radius.Text, out var size))
            return false;
        result = new(horizontal / 100, vertical / 100, size / 100);
        return result.Valid;
    }

    private static bool Parse(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value) ||
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static BitmapSource ToImage(RgbaSquare rgba)
    {
        var colors = new byte[rgba.Edge * rgba.Edge * 4];
        for (var pixel = 0; pixel < rgba.Edge * rgba.Edge; pixel++)
        {
            var index = pixel * 4;
            var source = rgba.At(pixel % rgba.Edge, pixel / rgba.Edge);
            colors[index] = rgba.Pixels[source + 2];
            colors[index + 1] = rgba.Pixels[source + 1];
            colors[index + 2] = rgba.Pixels[source];
            colors[index + 3] = rgba.Pixels[source + 3];
        }
        var bitmap = BitmapSource.Create(rgba.Edge, rgba.Edge, 96, 96, PixelFormats.Bgra32, null, colors, rgba.Edge * 4);
        bitmap.Freeze();
        return bitmap;
    }
}
