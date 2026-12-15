using System.IO;
using System.Text.Json;
using Gifa.Input;

namespace Gifa.Gamepad;

internal sealed record GamepadChoice(PlayerAction? Action, string Id, string Title, string ShortTitle);

internal sealed class GamepadBindings
{
    internal static readonly (string Id, string Title)[] Directions =
        [("e", "东"), ("se", "东南"), ("s", "南"), ("sw", "西南"), ("w", "西"), ("nw", "西北"), ("n", "北"), ("ne", "东北")];

    internal static readonly GamepadChoice[] Choices =
    [
        new(null, "", "未绑定", "未绑定"),
        new(PlayerAction.TogglePlay, "togglePlay", "播放 / 暂停", "暂停"),
        new(PlayerAction.SeekBack, "seekBack", "后退", "后退"),
        new(PlayerAction.SeekForward, "seekFwd", "前进", "快进"),
        new(PlayerAction.PreviousPart, "prevPart", "上一分 P", "上一P"),
        new(PlayerAction.NextPart, "nextPart", "下一分 P", "下一P"),
        new(PlayerAction.ToggleVisible, "toggleVisible", "浮窗显隐", "显隐"),
        new(PlayerAction.TogglePassThrough, "togglePass", "鼠标穿透", "穿透"),
        new(PlayerAction.ToggleOpacity, "toggleOpacity", "半透明", "透明"),
        new(PlayerAction.ToggleImmersion, "toggleImmersion", "纯视频沉浸", "沉浸"),
        new(PlayerAction.CycleRate, "cycleSpeed", "循环倍速", "倍速"),
        new(PlayerAction.ToggleDualScreen, "dualScreen", "双屏 / 浮窗", "双屏"),
        new(PlayerAction.ToggleBearing, "marker", "方向标记", "方向"),
        new(PlayerAction.HoldRate, "holdSpeed", "长按临时倍速", "加速")
    ];

    private readonly PlayerAction?[] bindings;

    private GamepadBindings(PlayerAction?[] bindings) => this.bindings = bindings;

    internal PlayerAction? this[int direction] => bindings[direction];

    internal static GamepadBindings Defaults() => new(
        [PlayerAction.SeekForward, PlayerAction.ToggleOpacity, PlayerAction.NextPart, PlayerAction.TogglePassThrough,
            PlayerAction.SeekBack, PlayerAction.TogglePlay, PlayerAction.PreviousPart, PlayerAction.CycleRate]);

    internal static int ChoiceIndex(PlayerAction? action) => Math.Max(0, Array.FindIndex(Choices, choice => choice.Action == action));

    internal GamepadBindings With(int direction, PlayerAction? action)
    {
        var next = (PlayerAction?[])bindings.Clone();
        next[direction] = action;
        return new(next);
    }

    internal static GamepadBindings Load(string directory)
    {
        var map = Defaults();
        try
        {
            using var stream = new FileStream(Path.Combine(directory, "gamepad.json"), FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            if (stream.Length is <= 0 or > 16_384) return map;
            using var json = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 8 });
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("map", out var source) || source.ValueKind != JsonValueKind.Object)
                return map;
            for (var sector = 0; sector < Directions.Length; sector++)
            {
                if (!source.TryGetProperty(Directions[sector].Id, out var item) || item.ValueKind != JsonValueKind.String)
                    continue;
                var id = item.GetString();
                if (Array.Find(Choices, choice => choice.Id == id) is { } binding)
                    map.bindings[sector] = binding.Action;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
        catch (InvalidOperationException) { }
        return map;
    }

    internal void Save(string directory)
    {
        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, "gamepad.json");
        var temporary = Path.Combine(directory, $".gamepad-{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
                {
                    json.WriteStartObject();
                    json.WriteStartObject("map");
                    for (var sector = 0; sector < Directions.Length; sector++)
                        json.WriteString(Directions[sector].Id, Choices[ChoiceIndex(bindings[sector])].Id);
                    json.WriteEndObject();
                    json.WriteEndObject();
                }
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, destination, overwrite: true);
            created = false;
        }
        finally
        {
            if (created)
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
