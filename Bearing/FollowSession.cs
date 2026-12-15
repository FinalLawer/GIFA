using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Gifa.Core;
using Gifa.Input;
using Gifa.Playback;

namespace Gifa.Bearing;

internal sealed partial class BearingLayer
{
    // State belongs to the dispatcher. Workers own immutable inputs, a cancellable
    // capture and one old or current history, never a reference to the UI.
    private readonly DispatcherTimer followTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
    private FollowCapture? capture;
    private CancellationTokenSource? followLifetime;
    private FollowMatcher history = new();
    private bool busy, searching;
    private long nextRead, lastGameAt, expires, offerId, lastFix;
    private string? revision;
    private string gameIssue = "", guideIssue = "", lastObservation = "";
    private bool expiredGame;
    private string gameQuality = "", terrainQuality = "";
    private int baselineWins;
    private TaskCompletionSource? validating;
    private int guideCount;
    private nint gameWindow;
    private byte[]? queryMap;
    private byte[]? lastGame;
    private Vector? candidate, offset;
    private double[] choices = [];
    internal bool Following => followLifetime != null;
    internal event Action? FollowChanged;
    internal string FollowStatus { get; private set; } = "";
    internal string RewindStatus { get; private set; } = "";
    internal IReadOnlyList<double> Choices => choices;

    internal static string At(double time) => $"{(int)time/60}:{(int)time%60:00}";
    private void FollowNote(string message)
    {
        if (FollowStatus == message) return;
        FollowStatus = message;
        FollowChanged?.Invoke();
    }

    private void ClearOffer(string message = "")
    {
        ++offerId;
        queryMap = null;
        expires = 0;
        choices = [];
        RewindStatus = message;
        FollowChanged?.Invoke();
    }

    private void LoseFix()
    {
        baselineWins=0;
        candidate = null;
        if (offset == null) return;
        offset = null;
        ShowMarker();
    }

    private void ExpireOffset(long now)
    {
        if (candidate!=null && now-lastFix>1900) LoseFix();
    }

    private void ReleaseGame()
    {
        capture?.Dispose();
        capture = null;
        LoseFix();
    }

    private void ResetFollow()
    {
        if (!Following) return;
        followLifetime!.Cancel();
        followLifetime.Dispose();
        followLifetime = new();
        ReleaseGame();
        revision = null;
        gameWindow = 0;
        history = new();
        guideCount = 0;
        expiredGame = false;
        lastObservation = gameIssue = guideIssue = "";
        lastGame = null;
        nextRead = 0;
        ClearOffer();
        FollowNote("等待重新定位");
    }

    private void EnableFollow(bool on)
    {
        if (Following == on || on && !FollowAvailable) return;
        if (on)
        {
            followLifetime = new();
            followTimer.Tick += FollowTick;
            followTimer.Start();
            FollowNote("请播放攻略，再切回原神");
        }
        else
        {
            followTimer.Stop();
            followTimer.Tick -= FollowTick;
            ResetFollow();
            followLifetime!.Dispose();
            followLifetime = null;
            FollowNote("");
        }
        FollowChanged?.Invoke();
    }

    private bool FollowReady => Following && !disposed && !LanHost && !LanClient && !samplingGame &&
        !hidden && !IsPlacingMarker && eligible && player is { Visible:true, Current: { Ready: >= 2, Seeking:false, Ended:false } live }
        && player.Video == video && sample?.Url == live.Url && live.Width == sample.Width && live.Height == sample.Height;

    internal sealed record GuideMap(double Time, string Stamp, byte[]? Patch, byte[]? Baseline=null);

    internal async Task<GuideMap?> GuideMapAsync(BrowserPlayer source, VideoSample media, CancellationToken token)
    {
        var roi = preferences.Active.Roi;
        if (!roi.Valid || media.Width <= 0 || media.Height <= 0) return null;
        object Area(BearingRoi circle)
        {
            double r=circle.Radius, ry=r*media.Width/media.Height;
            return new { x=circle.CenterX-r, y=circle.CenterY-ry, width=2*r, height=2*ry, edge=160 };
        }
        var reference = BuiltInGuideRoi is { Valid:true } other && other!=roi ? Area(other) : null;
        var raw = await source.CommandAsync("followFrame",new {media.Url,media.Width,media.Height,area=Area(roi),reference})
            .WaitAsync(TimeSpan.FromSeconds(1),token);
        if (raw.Length > (reference==null ? 240000 : 480000)) return null;
        using var data = JsonDocument.Parse(raw);
        var root = data.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("time", out var time) ||
            !time.TryGetDouble(out var seconds) || !double.IsFinite(seconds) || seconds < 0 ||
            !root.TryGetProperty("revision",out var rev) || rev.GetString() is not { Length: >0 and <64 } stamp) return null;
        byte[]? Read(string key) => root.TryGetProperty(key,out var pixels) && pixels.ValueKind==JsonValueKind.String &&
            pixels.TryGetBytesFromBase64(out var bytes) && bytes.Length==160*160*4 ?
            MapPatch.Normalize(new RgbaSquare(bytes,160)) : null;
        return new(seconds,stamp,Read("pixels"),reference==null ? null : Read("baseline"));
    }

    private string NotReadyReason() =>
        !Following ? "请先开启显示博主位置" :
        hidden ? "方位标记已隐藏，请先恢复显示" :
        IsPlacingMarker || samplingGame ? "请先完成游戏标定" :
        player is not {Visible:true} ? "请打开攻略并保持播放窗可见" :
        player.Current is {Ended:true} ? "攻略已结束，请选择要跟跑的片段" :
        player.Current is {Seeking:true} ? "请等攻略跳转完成" : "正在等待攻略画面";

    private void Observe(string message)
    {
        lastObservation = message + $"\n游戏 · {(gameIssue.Length>0 ? gameIssue : "已读到小地图")}{gameQuality}\n" +
            $"攻略 · {GuideLayoutLabel} · {(guideIssue.Length>0 ? guideIssue : "地图清晰")}（缓存 {guideCount} 帧）" + terrainQuality;
        FollowNote(lastObservation);
    }

    private string NoPosition() => expiredGame ? "游戏位置已过期，请切回原神重新定位" :
        gameIssue.Length>0 ? gameIssue : "请切回原神，在探索画面停留两秒";

    private void PauseSampling()
    {
        ReleaseGame();
        var paused = lastObservation.Length>0 ? "切出游戏，已暂停取样" : NoPosition();
        if (expiredGame) paused=NoPosition();
        else if (lastGame!=null) paused="已暂停取样，可用切出前的位置查找";
        FollowNote(lastObservation.Length==0 ? paused : paused+"\n上次取样 · "+lastObservation);
    }

    private async Task<GuideMap?> TryGuideAsync(BrowserPlayer source, VideoSample media, CancellationToken token)
    {
        try { return await GuideMapAsync(source,media,token); }
        catch (Exception e) when (e is TimeoutException or JsonException or InvalidOperationException
            or System.Runtime.InteropServices.COMException) { return null; }
    }

    private async void FollowTick(object? sender, EventArgs args)
    {
        if (!Following) return;
        var now=Environment.TickCount64;
        if (expires != 0 && now >= expires) ClearOffer("候选已过期，请重新查找");
        if (validating==null && now-lastGameAt > 15000 && lastGame != null)
        {
            lastGame = null;
            expiredGame = true;
            if (queryMap != null) ClearOffer("位置已过期，请切回原神再查找");
        }
        ExpireOffset(now);
        if (!FollowReady)
        {
            if (capture != null || revision != null || lastGame != null) ResetFollow();
            FollowNote(NotReadyReason());
            return;
        }
        var hwnd = GameForeground.GetForegroundWindow();
        if (!GameForeground.IsActive(hwnd))
        {
            PauseSampling();
            return;
        }
        if (gameWindow != 0 && gameWindow != hwnd) ResetFollow();
        gameWindow = hwnd;
        if (busy || now < nextRead) return;
        if (!MatchesScreen(gameScreen,DisplayTarget.Connected(),settings.ScreenMode))
        {
            ResetFollow();
            nextRead=now+1200;
            FollowNote(gameIssue = "请重新选择游戏屏");
            return;
        }
        var placement = preferences.Placement;
        if (placement.X == null || placement.Y == null)
        {
            ReleaseGame();
            FollowNote(gameIssue = "请先自动对齐或摆放方位标记");
            return;
        }
        busy=true;
        var token=followLifetime!.Token;
        nextRead=now+450;
        var input = capture ??= new();
        var bounds = gameScreen?.Bounds;
        bool Current() => !token.IsCancellationRequested && FollowReady && capture==input &&
            GameForeground.IsActive(hwnd) && preferences.Placement==placement;
        try
        {
            var frameTask = TryGuideAsync(player!,player!.Current!,token);
            var gameTask = Task.Run(()=>input.Read(hwnd,placement,bounds,token),token);
            await ReadPairAsync(frameTask,gameTask,()=>input.LastIssue,now,Current,token,()=> (input.RimScore,input.WeakRim));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!Current()) return;
            ReleaseGame();
            lastGame=null;
            ClearOffer();
            nextRead = Environment.TickCount64+2000;
            expiredGame=false;
            gameIssue=input.LastIssue.Length>0 ? input.LastIssue : ex is InvalidOperationException ? ex.Message : "取样失败，请检查游戏窗口和视频";
            lastObservation="";
            FollowNote(gameIssue);
        }
        finally { busy=false; }
    }

    private async Task ReadPairAsync(Task<GuideMap?> frameTask, Task<byte[]?> gameTask, Func<string> issue,
        long now, Func<bool> current, CancellationToken token, Func<(double Rim,bool Weak)>? quality=null)
    {
        // Publish an independently verified game sample as soon as it arrives.
        // The renderer can be slow or unavailable without invalidating that location.
        byte[]? game;
        try { game = await gameTask; }
        catch (InvalidOperationException ex)
        {
            if (!current()) { await frameTask; return; }
            // An unavailable capture backend cannot invalidate the guide frame.
            game = null;
            issue = () => ex.Message;
            nextRead = Environment.TickCount64+2000;
        }
        catch { await frameTask; throw; }
        if (!current()) { await frameTask; return; }
        expiredGame = false;
        gameIssue=game==null ? issue() : "";
        if (game==null && gameIssue.Length==0) gameIssue="未读到游戏小地图";
        var (rim,weak)=quality?.Invoke() ?? (0d,false);
        weak &= game!=null;
        gameQuality=rim>0 ? $" · 外圈 {rim:F2}" : "";
        terrainQuality="";
        // A provisional position must never be used for rewind before corroboration.
        if (weak)
        {
            gameIssue="外圈偏淡，等待地形验证";
            lastGameAt=-1;
            validating=new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        else PublishGame(game,now);
        if (game==null) LoseFix();

        try
        {
            await CompareAsync(frameTask,game,now,current,token,weak);
        }
        finally
        {
            if (weak)
            {
                if (lastGameAt!=now && !token.IsCancellationRequested) PublishGame(null,now);
                validating!.TrySetResult();
                validating=null;
            }
        }
    }

    private async Task CompareAsync(Task<GuideMap?> frameTask,byte[]? game,long now,
        Func<bool> current,CancellationToken token,bool weak)
    {
        var frame = await frameTask;
        if (!current()) return;
        if (frame != null && revision != null && revision != frame.Stamp) { ResetFollow(); return; }
        if (frame != null) revision=frame.Stamp;
        guideIssue=frame==null ? "未取得画面，请检查分 P 或重开攻略" :
            frame.Patch==null ? "未读到小地图，请检查视频布局" : "";
        bool timely=Environment.TickCount64-now<=750;
        var bank=history;
        var (match,count,score,baseline)=await Task.Run(() =>
        {
            int count;
            lock (bank)
            {
                if (frame?.Patch is { } patch) bank.Add(frame.Time,patch);
                count=bank.Count;
            }
            double? score=null;
            var match=timely && game!=null && frame?.Patch is { } map ? FollowMatcher.Match(game,map,out score) : null;
            var baseline=timely && game!=null && frame?.Baseline is { } other ? FollowMatcher.Match(game,other) : null;
            return (match,count,score,baseline);
        },token);
        if (!current()) return;
        guideCount=count;
        bool fresh=timely && Environment.TickCount64-now<=1150;
        if (fresh && game!=null && frame!=null)
        {
            terrainQuality="\n地形 · "+(score.HasValue ? $"{score:F2}" : "无可靠分数")+
                (match==null && score.HasValue ? "（未通过）" : "");
            if (baseline is { } alt) terrainQuality+=$" · 作者内置 {alt.Score:F2}";
        }
        bool preferBuiltIn=fresh && baseline is { Score:>=.60 } better &&
            (match==null || better.Score>match.Value.Score+.10);
        int wins=preferBuiltIn ? Math.Min(2,baselineWins+1) : 0;
        if (match is not { } hit || !fresh || weak && hit.Score<.60)
        {
            LoseFix();
            baselineWins=wins;
            Observe(wins>=2 ? "作者内置布局匹配更好，请在视频布局中切回内置" :
                game==null || frame?.Patch==null ? "等待两边的小地图" :
                !fresh ? "两边取样间隔过长，正在重试" :
                weak ? "外圈偏淡且地形未通过验证，正在重试" : "未找到共同地形，请检查北向、缩放和距离");
            return;
        }
        baselineWins=wins;
        if (wins>=2) terrainQuality+=" · 建议切回作者内置布局";
        var point=new Vector(hit.X,hit.Y);
        if (weak && Stable(point,now))
        {
            gameIssue="外圈偏淡，地形已验证";
            PublishGame(game,now);
        }
        AcceptOffset(point,now);
    }

    // One bounded correlation (~2 ms) on the dispatcher, only while searching
    // or awaiting confirmation. Never expose an unchecked position between awaits.
    private void PublishGame(byte[]? game, long now)
    {
        if (queryMap is { } reference)
        {
            var shift = game==null ? null : FollowMatcher.Match(reference,game);
            if (shift is not { } move || move.X*move.X+move.Y*move.Y > 100)
                ClearOffer("位置已变化，请重新查找");
        }
        lastGame = game;
        lastGameAt = now;
    }

    private bool Stable(Vector point,long now) =>
        candidate is Vector previous && (point-previous).Length <= 24 && now-lastFix < 1900;

    private void AcceptOffset(Vector point, long now)
    {
        bool stable=Stable(point,now);
        candidate = point;
        lastFix = now;
        offset = stable ? point : null;
        ShowMarker();
        Observe(!stable ? "正在确认位置" : markerFailed ? "无法显示标记，请重新开启方位提示" :
            point.Length <= 4 ? "金环 · 两处位置接近" : "金色菱形 · 已定位博主位置");
    }

    internal async Task FindRewindAsync()
    {
        var session=followLifetime;
        while (validating is { } pending) await pending.Task;
        if (searching || session!=followLifetime) return;
        if (!FollowReady || revision == null || lastGame is not { } query || Environment.TickCount64-lastGameAt > 15000)
        {
            ClearOffer(!FollowReady ? NotReadyReason() :
                lastGame==null ? NoPosition() : Environment.TickCount64-lastGameAt>15000 ? "游戏位置已过期，请切回原神重新定位" :
                guideIssue.Length>0 ? guideIssue : "等待攻略画面，请稍后重试");
            player?.ShowFeedback(Following ? RewindStatus : "请到「小地图与跟跑」开启「显示博主位置」");
            return;
        }
        searching=true;
        ClearOffer("正在查找相似位置…");
        queryMap=query;
        var request=offerId;
        var token=followLifetime!.Token;
        var bank=history;
        var position=player!.Current!.Position;
        try
        {
            bool available=false;
            var results=await Task.Run(() =>
            {
                lock (bank)
                {
                    available=bank.HasEarlier(position);
                    return bank.Suggest(query,position,token);
                }
            },token);
            while (validating is { } checking) await checking.Task;
            if (request!=offerId || token.IsCancellationRequested) return;
            if (!FollowReady || lastGame==null || Environment.TickCount64-lastGameAt>15000)
            {
                ClearOffer("画面已变化，请重新查找");
                return;
            }
            if (results.Length==0) queryMap=null;
            choices=results.Select(result=>result.Seconds).ToArray();
            expires=choices.Length==0 ? 0 : Environment.TickCount64+15000;
            RewindStatus=choices.Length>0 ? "请在位置过期前选择时间确认回退" : !available ?
                (guideCount==0 ? "暂无攻略地图，请检查视频布局" : "暂无三秒前的攻略地图，请继续播放") :
                "近期没有相似位置，可手动后退";
            player?.ShowFeedback(choices.Length>0 ? $"候选 {At(choices[0])} · 请确认回退" : RewindStatus);
            FollowChanged?.Invoke();
        }
        catch (OperationCanceledException) { }
        finally { searching=false; }
    }

    internal async Task ConfirmRewindAsync(int index)
    {
        if (!FollowReady || revision == null || index<0 || index>=choices.Length ||
            expires<=Environment.TickCount64 || lastGame==null || Environment.TickCount64-lastGameAt>15000)
        {
            player?.ShowFeedback("请先查找回退位置");
            return;
        }
        var source=player!;
        var target=choices[index];
        var token=followLifetime!.Token;
        var url=sample!.Url;
        var stamp=revision;
        // Consume the buttons once, but retain the search origin until commit.
        choices=[];
        RewindStatus="正在确认回退…";
        long expected=offerId;
        FollowChanged?.Invoke();
        try
        {
            // Wait for the renderer before committing. A disabled session or busy
            // renderer must not leave a long-lived seek queued for a new session.
            var valid=await source.CommandAsync("followReady",new {url,stamp})
                .WaitAsync(TimeSpan.FromSeconds(1),token);
            while (validating is { } pending) await pending.Task;
            if (token.IsCancellationRequested || player!=source) return;
            if (!FollowReady || revision!=stamp || expected!=offerId || expires<=Environment.TickCount64 ||
                lastGame==null || Environment.TickCount64-lastGameAt>15000)
            {
                source.ShowFeedback("位置或画面已变化，请重新查找");
                return;
            }
            ClearOffer();
            if (valid!="true") { source.ShowFeedback("画面已变化，请重新查找"); return; }
            var request=new {url,stamp,time=target,deadline=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()+350};
            var accepted=await source.CommandAsync("followBack",request).WaitAsync(TimeSpan.FromSeconds(1))=="true";
            if (token.IsCancellationRequested || player!=source) return;
            source.ShowFeedback(accepted ? $"已请求回退至 {At(target)}" : "未能回退，请重新查找");
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (!token.IsCancellationRequested) status("未确认跳转，请检查当前播放进度。"); }
        finally { if (expected==offerId) ClearOffer(); }
    }
}
