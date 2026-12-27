using System;
using System.IO;
using System.Linq;
using Gifa.Bearing;
using Gifa.Core;

namespace Gifa.Tests;

internal static class LayoutChecks
{
    internal static void Run(string temp)
    {
        static void Check(bool condition, string reason)
        {
            if (!condition) throw new InvalidOperationException(reason);
        }

        var folder = Directory.CreateDirectory(Path.Combine(temp, "guide-layouts")).FullName;
        // The old settings file makes no distinction between manual and automatic saves.
        const string legacy = "11111111111111111111111111111111";
        File.WriteAllText(Path.Combine(folder, "bearing.json"), $$"""
            {
              "version": 1,
              "layouts": [
                { "id": "{{legacy}}", "name": "旧布局", "roi": { "centerX": 0.22, "centerY": 0.3, "radius": 0.2 } }
              ],
              "videos": { "pang": "{{legacy}}", "ying": "{{legacy}}", "other": "{{legacy}}" }
            }
            """);
        BearingLayer Load() => new(folder, new AppSettings { EnableFollow = false }, () => { }, _ => { });
        const long pang = 484281260, ying = 431073645;
        var pangRoi = new BearingRoi(258d / 1920, 284d / 1080, 260d / 1920);
        var trialRoi = new BearingRoi(.15, .25, .14);
        string trial;
        using (var layer = Load())
        {
            layer.OpenGuide("pang", 0, null);
            Check(layer.ActiveLayoutId == legacy && layer.BuiltInGuideRoi == null, "legacy unknown author");
            layer.OpenGuide("pang", pang, null);
            Check(layer.ActiveLayoutId == "pangolin" && layer.BuiltInGuideRoi == pangRoi, "late UID corrects legacy crop");
            layer.OpenGuide("pang", 0, "你的影月月");
            Check(layer.ActiveLayoutId == "pangolin", "part without UID does not replace known UID");
            layer.OpenGuide("ying", 0, "你的影月月");
            Check(layer.ActiveLayoutId == "builtin", "known name overrides legacy custom preset");
            layer.OpenGuide("pang", pang, null);
            Check(layer.TryAutoLayout("自动标定 1", trialRoi), "create trial");
            trial = layer.ActiveLayoutId;
            layer.OpenGuide("pang", pang, null);
            Check(layer.TryingLayout && layer.ActiveLayoutId == trial && layer.GuideLayoutLabel.Contains("试用")
                && layer.BuiltInGuideRoi == pangRoi, "trial across parts retains reference crop");
        }
        using (var layer = Load())
        {
            layer.OpenGuide("pang", pang, null);
            Check(layer.ActiveLayoutId == "pangolin" && layer.LayoutOptions.Any(x => x.Id == trial)
                && layer.LayoutOptions.Any(x => x.Id == legacy), "trial saved as option only");
            layer.OpenGuide("other", 123, null);
            Check(layer.ActiveLayoutId == legacy, "unknown author mapping survives unrelated save");
            layer.OpenGuide("pang", pang, null);
            layer.UsePreset(trial);
            Check(layer.TryAutoLayout("自动标定 2", trialRoi), "second trial");
            layer.RemoveLayout();
            Check(layer.ActiveLayoutId == trial && !layer.TryingLayout, "remove trial restores manual choice");
            layer.OpenGuide("late", 0, null);
            layer.UsePreset(layer.ActiveLayoutId);
            layer.OpenGuide("late", pang, null);
            Check(layer.ActiveLayoutId == "builtin", "explicit same selection before metadata");
            layer.OpenGuide("ying", ying, null);
            Check(layer.TryAutoLayout("自动标定 3", trialRoi), "create trial for explicit confirmation");
            layer.UsePreset(layer.ActiveLayoutId);
            Check(!layer.TryingLayout, "explicit confirmation ends trial");
        }
        using (var layer = Load())
        {
            layer.OpenGuide("ying", ying, null);
            Check(layer.GuideLayoutLabel.Contains("自动标定 3") && !layer.TryingLayout, "same selection survives restart");
            layer.OpenGuide("pang", pang, null);
            Check(layer.ActiveLayoutId == trial && layer.BuiltInGuideRoi == pangRoi, "manual override survives restart");
            layer.RemoveLayout();
            Check(layer.ActiveLayoutId == "pangolin", "remove override restores author layout");
            layer.UsePreset(legacy);
            Check(layer.ActiveLayoutId == legacy, "legacy custom preset still selectable");
        }
        Console.WriteLine("PASS guide layout selection, trial and recovery");
    }
}
