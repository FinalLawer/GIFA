using System.Text.Json;
using Gifa.Input;

namespace Gifa.Lan;

// Times are echoed to their origin. No clock synchronization between PCs is needed.
internal sealed record Request(long Sent, long Echo, long Media, string Op, double Hold = 0, int Delta = 0, long ExitId = 0)
{
    internal static bool ValidJump(int value) => value is 3 or 5 or 10 or 15 or 30;
    internal bool Allowed => (Hold == 0 || Hold is >= 1.25 and <= 3) && Op switch
    {
        "jump" => ValidJump(Delta) || ValidJump(-Delta),
        "sync" or "toggle" or "visible" or "hide" or "next" or "previous" or "cycle" or "fullscreen" => Delta == 0,
        _ => false
    };

    internal static string? Action(PlayerAction action) => action switch
    {
        PlayerAction.HoldRate => "sync",
        PlayerAction.TogglePlay => "toggle",
        PlayerAction.ToggleVisible => "visible",
        PlayerAction.SeekBack or PlayerAction.SeekForward => "jump",
        PlayerAction.NextPart => "next",
        PlayerAction.PreviousPart => "previous",
        PlayerAction.CycleRate => "cycle",
        PlayerAction.ToggleDualScreen => "fullscreen",
        _ => null
    };

    internal static T? Decode<T>(string message) where T : class
    {
        if (message.Length > 1024) return null;
        try { return JsonSerializer.Deserialize<T>(message); }
        catch (JsonException) { return null; }
    }
    internal static bool Fresh(long now, long stamp) => stamp > 0 && stamp <= now && now - stamp <= 650;
}

internal sealed record Report(long Echo, long At, long Media, int Part, bool Visible, bool Playing,
    double Position, double Rate, double? Arrow, double? View, long Ack)
{
    internal bool Valid(long now) => Request.Fresh(now, Echo) && At > 0 && Media > 0 && Part >= 0 &&
        Position is >= 0 and < 10000000 && Rate is >= 0 and <= 16 &&
        (Arrow is null or >= 0 and <= 360) && (View is null or >= 0 and <= 360);
}
