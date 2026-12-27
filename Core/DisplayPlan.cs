using System.Drawing;
using System.Runtime.InteropServices;
using Gifa.Bearing;
using Forms = System.Windows.Forms;

namespace Gifa.Core;

internal sealed record DisplayTarget(string Id, string Name, Rectangle Bounds, bool Primary)
{
    public override string ToString() => $"{Name}  ·  {Bounds.Width} × {Bounds.Height}{(Primary ? "  主屏" : "")}";

    internal static DisplayTarget[] Connected()
    {
        var screens = Forms.Screen.AllScreens;
        return screens.Select(screen =>
        {
            // The monitor interface path survives desktop rearrangement and DISPLAYn renumbering.
            var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
            string id = screen.DeviceName;
            if (EnumDisplayDevices(screen.DeviceName, 0, ref device, 1) && !string.IsNullOrEmpty(device.Id))
                id = device.Id;
            return new DisplayTarget(id, screen.DeviceName.Split('\\').Last().Replace("DISPLAY", "显示器 "),
                screen.Bounds, screen.Primary);
        }).OrderByDescending(s => s.Primary).ThenBy(s => s.Name).ToArray();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }
    [DllImport("user32.dll", EntryPoint = "EnumDisplayDevicesW", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string source, int index, ref DisplayDevice device, int flags);
}

internal sealed record DisplayPlan(DisplayTarget? Game, DisplayTarget? Video, string Status)
{
    internal bool Dual => Game != null && Video != null;
    internal static DisplayPlan Resolve(IReadOnlyList<DisplayTarget> screens, string mode, string gameId, string videoId)
    {
        if (mode == "single") return new(null, null, "单屏浮窗 · 保留原有穿透与沉浸设置");
        if (screens.Count < 2)
            return new(null, null, mode == "dual" ? "攻略屏未连接，暂用浮窗。连接后自动恢复。" : "当前使用浮窗，连接扩展屏后自动切换。");
        DisplayTarget? Find(string id) => screens.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
        var game = gameId == "" ? screens.FirstOrDefault(s => s.Primary) ?? screens[0] : Find(gameId);
        var video = videoId == "" ? screens.FirstOrDefault(s => s.Id != game?.Id) : Find(videoId);
        if (game == null || video == null) return new(null, null, "指定屏幕未连接，暂用浮窗。重新连接或更换选择即可恢复。");
        if (game.Id == video.Id || game.Bounds.IntersectsWith(video.Bounds))
            return new(null, null, "请选择两块不同的扩展屏，当前使用浮窗。");
        return new(game, video, $"{game.Name} 显示方向   ·   {video.Name} 全屏播放");
    }
}

// Store physical pixels relative to the game monitor, independently of single-screen placement.
internal sealed record ScreenAnchor(int Width, int Height, MarkerPlacement Local)
{
    internal static ScreenAnchor Capture(Rectangle area, MarkerPlacement point) => new(area.Width, area.Height,
        new((point.X ?? area.X + 260) - area.X, (point.Y ?? area.Y + 260) - area.Y, point.Radius));
    internal bool Valid => Width > 0 && Height > 0 && Local.Valid && Local.X >= 0 && Local.X < Width && Local.Y >= 0 && Local.Y < Height;
    internal MarkerPlacement Resolve(Rectangle area)
    {
        var scale = Math.Min(area.Width / (double)Width, area.Height / (double)Height);
        return new(area.X + Math.Clamp((int)Math.Round((Local.X ?? 260) * (double)area.Width / Width), 0, area.Width - 1),
            area.Y + Math.Clamp((int)Math.Round((Local.Y ?? 260) * (double)area.Height / Height), 0, area.Height - 1),
            (int)Math.Clamp(Math.Round(Local.Radius * scale), MarkerPlacement.MinRadius, MarkerPlacement.MaxRadius));
    }
}
