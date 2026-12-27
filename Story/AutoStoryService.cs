using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Gifa.Story;

internal sealed class AutoStoryService : IDisposable
{
    private static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(30);
    private static readonly TimeSpan SearchInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan IdleInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan TaskInterval = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan TaskSettleDelay = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan ExpeditionExitDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan TaskTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TaskCooldown = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaximumFrameAge = TimeSpan.FromMilliseconds(150);
    private readonly DispatcherTimer timer = new(DispatcherPriority.Background) { Interval = SampleInterval };
    private readonly Lazy<DialogueDetector> detector = new(() => new DialogueDetector());
    private readonly Action<string> status;
    private int generation;
    private bool sampling;
    private bool reportedCaptureFailure;
    private bool reportedInputFailure;
    private StoryStep step;
    private StoryTarget stepTarget;
    private long stepStarted;
    private long dailyStarted;
    private long expeditionStarted;

    internal AutoStoryService(Action<string> status)
    {
        this.status = status;
        timer.Tick += Sample;
    }

    internal void SetEnabled(bool enabled)
    {
        if (timer.IsEnabled == enabled) return;
        generation++;
        reportedCaptureFailure = reportedInputFailure = false;
        step = StoryStep.Dialogue;
        dailyStarted = expeditionStarted = 0;
        if (enabled)
        {
            timer.Interval = SampleInterval;
            timer.Start();
        }
        else timer.Stop();
    }

    private async void Sample(object? sender, EventArgs args)
    {
        if (sampling || !timer.IsEnabled) return;
        if (StoryWindow.ForegroundGame() is not { } target)
        {
            step = StoryStep.Dialogue;
            timer.Interval = IdleInterval;
            return;
        }

        if (step != StoryStep.Dialogue)
        {
            var elapsed = Stopwatch.GetElapsedTime(stepStarted);
            if (target != stepTarget || elapsed > TaskTimeout)
                step = StoryStep.Dialogue;
            else if (elapsed < (step == StoryStep.ExpeditionExit ? ExpeditionExitDelay : TaskSettleDelay))
                return;
        }

        sampling = true;
        var currentGeneration = generation;
        var currentStep = step;
        var dailyAvailable = TaskAvailable(dailyStarted);
        var expeditionAvailable = TaskAvailable(expeditionStarted);
        var started = Stopwatch.GetTimestamp();
        try
        {
            var action = await Task.Run(async () => currentStep == StoryStep.Dialogue
                ? await detector.Value.Detect(target, dailyAvailable, expeditionAvailable)
                : detector.Value.DetectTask(target, currentStep));
            if (currentGeneration != generation) return;
            reportedCaptureFailure = false;
            timer.Interval = currentStep != StoryStep.Dialogue
                ? TaskInterval
                : action.HasValue ? SampleInterval : SearchInterval;
            if (action is not { } next || Stopwatch.GetElapsedTime(started) > MaximumFrameAge ||
                StoryWindow.ForegroundGame() != target)
                return;

            switch (StoryWindow.Execute(target, next))
            {
                case StoryInputResult.Sent:
                    reportedInputFailure = false;
                    if (next.Next != currentStep)
                    {
                        step = next.Next;
                        stepTarget = target;
                        stepStarted = Stopwatch.GetTimestamp();
                        if (step == StoryStep.DailyReward) dailyStarted = stepStarted;
                        if (step == StoryStep.ExpeditionCollect) expeditionStarted = stepStarted;
                        timer.Interval = step == StoryStep.Dialogue ? SampleInterval : TaskInterval;
                    }
                    break;
                case StoryInputResult.Blocked when !reportedInputFailure:
                    reportedInputFailure = true;
                    status("自动剧情未能发送输入。如果游戏以管理员身份运行，可在「快捷键」页以管理员身份重启 GIFA。");
                    break;
            }
        }
        catch (ExternalException)
        {
            if (currentGeneration != generation) return;
            timer.Interval = currentStep == StoryStep.Dialogue ? SearchInterval : TaskInterval;
            if (!reportedCaptureFailure)
            {
                reportedCaptureFailure = true;
                status("自动剧情暂时无法读取游戏画面。");
            }
        }
        finally
        {
            sampling = false;
        }
    }

    private static bool TaskAvailable(long started) =>
        started == 0 || Stopwatch.GetElapsedTime(started) >= TaskCooldown;

    public void Dispose()
    {
        SetEnabled(false);
        timer.Tick -= Sample;
    }
}
