using System.Windows;
namespace Gifa.Bearing;

internal sealed partial class BearingLayer
{
    // Only called by --verify-dual. A paused real guide provides a known earlier
    // query. No capture timer is started and no real game is required.
    internal async Task VerifyFollowAsync(GuideMap earlier, GuideMap current)
    {
        if (Following || player == null || earlier.Patch == null)
            throw new InvalidOperationException("测试环境未就绪");
        followLifetime = new();
        try
        {
            var now = Environment.TickCount64;
            var earlierFrame=earlier with {Stamp=current.Stamp};
            Task Read(GuideMap? guide,byte[]? game,long start) =>
                ReadPairAsync(Task.FromResult(guide),Task.FromResult(game),()=>"未检测到游戏小地图",start,()=>true,default);
            await ReadPairAsync(Task.FromResult<GuideMap?>(earlierFrame),
                Task.FromException<byte[]?>(new InvalidOperationException("测试捕获被拒绝")),()=>"",now,()=>true,default);
            if (guideCount!=1 || !FollowStatus.Contains("测试捕获被拒绝"))
                throw new InvalidOperationException("捕获异常丢弃攻略样本");
            async Task Weak(GuideMap? map)
            {
                await ReadPairAsync(Task.FromResult(map),Task.FromResult<byte[]?>(earlier.Patch),() => "",
                    Environment.TickCount64,()=>true,default,()=> (.40083,true));
            }
            await Weak(earlierFrame);
            if (lastGame!=null || offset!=null) throw new InvalidOperationException("单次弱外圈误用");
            await Weak(earlierFrame);
            if (lastGame==null || offset==null || !FollowStatus.Contains("地形已验证"))
                throw new InvalidOperationException("连续弱外圈未验证");
            await FindRewindAsync();
            if (choices.Length!=1) throw new InvalidOperationException("弱外圈未找到回退");
            await Weak(earlierFrame);
            if (choices.Length!=1) throw new InvalidOperationException("稳定弱外圈丢弃回退");
            var poor=earlierFrame with { Patch=null, Baseline=earlier.Patch };
            await Weak(poor);
            ExpireOffset(Environment.TickCount64+2500);
            await Weak(poor);
            if (choices.Length!=0 || offset!=null || lastGame!=null || !FollowStatus.Contains("切回内置"))
                throw new InvalidOperationException("对照布局错误影响当前定位");
            await Read(earlierFrame,null,now);
            PauseSampling();
            await FindRewindAsync();
            if (guideCount!=1 || !FollowStatus.Contains("未检测到游戏小地图") ||
                !RewindStatus.Contains("未检测到游戏小地图"))
                throw new InvalidOperationException("切出后游戏诊断丢失");
            await Read(null,earlier.Patch,now);
            PauseSampling();
            if (lastGame==null || !FollowStatus.Contains("未取得画面"))
                throw new InvalidOperationException("攻略缺帧丢弃游戏样本");
            await FindRewindAsync();
            if (choices.Length!=1) throw new InvalidOperationException("缺帧后无法查找已有攻略");
            ClearOffer();
            await Read(earlierFrame,earlier.Patch,Environment.TickCount64-800);
            if (lastGame==null || offset!=null) throw new InvalidOperationException("过慢样本处理错误");
            await Read(earlierFrame,earlier.Patch,Environment.TickCount64);
            if (offset != null) throw new InvalidOperationException("单帧位置未被抑制");
            await Read(earlierFrame,earlier.Patch,Environment.TickCount64);
            if (offset is not Vector ring || ring.Length>4 || marker?.IsVisible!=true)
                throw new InvalidOperationException("金环未显示");
            await Read(earlierFrame,null,Environment.TickCount64);
            if (offset != null) throw new InvalidOperationException("地图消失后仍有位置");
            var shifted=new byte[160*160];
            for(int y=0;y<160;y++)
                Array.Copy(earlier.Patch,y*160,shifted,y*160+8,152);
            await Read(earlierFrame,shifted,Environment.TickCount64);
            if (offset != null) throw new InvalidOperationException("重新定位使用了旧样本");
            await Read(earlierFrame,shifted,Environment.TickCount64);
            if (offset is not Vector diamond || diamond.X!=8 || diamond.Y!=0 || marker?.IsVisible!=true) throw new InvalidOperationException("金色菱形未显示");
            PauseSampling();
            if (offset!=null || !FollowStatus.Contains("金色菱形")) throw new InvalidOperationException("失焦后状态错误");
            PublishGame(earlier.Patch,now);
            await FindRewindAsync();
            if (choices.Length!=1 || choices[0]!=earlier.Time || player.Current is not { Playing:false } state ||
                Math.Abs(state.Position-current.Time)>.4)
                throw new InvalidOperationException("回退候选或确认前播放状态错误 "+RewindStatus);
            var interrupted=ConfirmRewindAsync(0);
            PublishGame(new byte[160*160],now+1);
            await interrupted;
            if (choices.Length!=0 || player.Current is not {Playing:false,Seeking:false} unchanged ||
                Math.Abs(unchanged.Position-current.Time)>.4)
                throw new InvalidOperationException("位置变化后旧确认仍然生效");
            PublishGame(earlier.Patch,now+2);
            await FindRewindAsync();
            var confirming=ConfirmRewindAsync(0);
            PublishGame(earlier.Patch.ToArray(),now+3);
            await confirming;
            if (choices.Length!=0) throw new InvalidOperationException("候选未清理");
        }
        finally { EnableFollow(false); }
    }
}
