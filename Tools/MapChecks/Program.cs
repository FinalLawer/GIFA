using Gifa.Bearing;

const int n = BearingFrame.Edge;
var matcher = new MapMatcher();
var random = new Random(42);
var terrain = new byte[256, 256];
for (int y = 0; y < 256; y++)
for (int x = 0; x < 256; x++)
    terrain[x, y] = (byte)random.Next(20, 210);

RgbaSquare Image(int dx, int dy, bool game = false, bool striped = false)
{
    var data = new byte[BearingFrame.Bytes];
    for (int y = 0; y < n; y++)
    for (int x = 0; x < n; x++)
    {
        int u = x + 80 - dx, v = y + 80 - dy;
        int c = (terrain[u / 9, v / 9] + terrain[u / 4, v / 4] + terrain[u / 6, v / 6]) / 3;
        if (game) c = c * 9 / 10 + 16 + random.Next(-5, 6);
        if (game ? x > y && x + y > n : x < y && x + y < n) c += (255 - c) / 5;
        if ((x - 48) * (x - 48) + (y - 48) * (y - 48) < 64) c = game ? 20 : 250;
        if (striped) c = x % 12 < 6 ? 50 : 200;
        var i = (y * n + x) * 4;
        data[i] = data[i + 1] = data[i + 2] = (byte)c;
        data[i + 3] = 255;
    }
    return new(data, n);
}

int checks = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    checks++;
}

var video = Image(0, 0);
var atlas = new byte[3 * BearingFrame.Bytes];
video.Pixels.CopyTo(atlas, 2 * BearingFrame.Bytes);
var decoded = BearingFrame.DecodePixels("\"" + Convert.ToBase64String(atlas) + "\"", 3)!;
var crop = new RgbaSquare(decoded, n, n * 4, 2 * BearingFrame.Bytes);
foreach (var (x, y) in new[] { (0, 0), (9, -13), (-16, 22), (21, 17), (-27, -11), (46, 0), (0, -45) })
{
    var result = matcher.Match(crop, Image(x, y, true));
    Check(result == new MapOffset(x, y), $"Expected {x},{y}, got {result}");
}
// A tutorial can be zoomed and covered by labels while the game has a red arrow.
var annotated = new RgbaSquare(new byte[BearingFrame.Bytes], n);
var live = Image(0, -8, true);
for (int y = 0; y < n; y++)
for (int x = 0; x < n; x++)
{
    var u = (int)Math.Round((x - 47.5) * .85 + 47.5);
    var v = (int)Math.Round((y - 47.5) * .85 + 47.5);
    var index = annotated.At(x, y);
    Array.Copy(video.Pixels, video.At(u, v), annotated.Pixels, index, 4);
    if (x is > 16 and < 34 && y is > 23 and < 42 || x is > 58 and < 71 && y is > 13 and < 24)
        Array.Fill(annotated.Pixels, (byte)255, index, 3);
    if (x is > 44 and < 51 && y is > 3 and < 36)
    {
        live.Pixels[index] = 245;
        live.Pixels[index + 1] = live.Pixels[index + 2] = 40;
    }
}
Check(matcher.Match(annotated, live) == new MapOffset(0, -8), "zoom and different icons");
Check(matcher.Scale == .85, "video zoom");
Check(matcher.Match(video, Image(9, -13, true)) == new MapOffset(9, -13), "return to normal zoom");
Check(matcher.Match(video, Image(70, 60)) == null, "unrelated terrain");
Check(matcher.Match(video, new(new byte[BearingFrame.Bytes], n)) == null, "blank");
var stripes = Image(0, 0, striped: true);
Check(matcher.Match(stripes, stripes) == null, "ambiguous stripes");
Check(FrameArea.Map(new(.2, .3, .1), 1920, 1080) is { } area &&
    Math.Abs(area.Width * 1920 - area.Height * 1080) < .001, "square crop");
Check(FrameArea.Map(new(.01, .3, .1), 1920, 1080) == null, "outside video");
var folder = Directory.CreateTempSubdirectory("gifa-layout-");
try
{
    var layouts = new BearingPreferences(folder.FullName, message => throw new Exception(message));
    void CheckLayout(double x, double y, double radius)
    {
        var area = layouts.PositionArea(1920, 1080)!.Value;
        Check(Math.Abs((area.X + area.Width / 2) * 1920 - x) < .001 &&
              Math.Abs((area.Y + area.Height / 2) * 1080 - y) < .001 &&
              Math.Abs(area.Width * 1920 / FrameArea.MapSpan - radius) < .001, layouts.Active.Name);
    }
    CheckLayout(282, 266, 276);
    Check(layouts.Select("pangolin"), "switch to pangolin");
    CheckLayout(258, 284, 260);
    Check(layouts.Create("custom", new(.2, .3, .1)), "create custom layout");
    var id = layouts.Active.Id;
    CheckLayout(384, 324, 192);
    Check(layouts.Select("builtin"), "return to builtin");
    CheckLayout(282, 266, 276);
    Check(layouts.Select(id), "restore custom");
    CheckLayout(384, 324, 192);
}
finally { folder.Delete(); }
Console.WriteLine($"{checks} checks passed");
