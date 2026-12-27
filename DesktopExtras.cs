using Gifa.Bearing;
using Gifa.Core;
using Gifa.Gamepad;
using Gifa.Overlays;
using Gifa.Playback;
using Gifa.Update;
using Gifa.Input;

namespace Gifa;

internal sealed partial class DesktopSession
{
    private ProjectionLayer? projections;
    private BearingLayer? bearings;
    internal BearingLayer? BearingTools => bearings;
    private GamepadLayer? gamepads;
    private UpdatePanel? updates;

    partial void AttachExtras(Launcher window)
    {
        projections ??= new ProjectionLayer(Settings, SaveSoon, Status);
        if (bearings is null)
        {
            var waitingForLan = LanHost || LanClient || Settings.LanRole != "local";
            bearings = new BearingLayer(directory, Settings, SaveSoon, Status, restoringLan: waitingForLan);
            if (LanHost || LanClient) bearings.SetLanMode(LanHost,LanClient);
            bearings.LayoutChanged += SyncPlayerLayouts;
            bearings.AlignmentFailed += message =>
            {
                if (disposed || exiting || tray is not { Visible: true }) return;
                try { tray.ShowBalloonTip(5000, "GIFA · 未对齐游戏小地图", message, System.Windows.Forms.ToolTipIcon.Info); }
                catch (System.ComponentModel.Win32Exception) { /* The launcher still displays the result. */ }
            };
        }
        gamepads ??= new GamepadLayer(directory, Settings, SaveSoon, Status, (action, phase) => _ = RunActionAsync(action, phase, gamepad: true))
        {
            SuppressInput = () => launcher?.SuppressesHotkeys == true || bearings?.IsPlacingMarker == true || LoginBrowser is not null || (Settings.GameOnlyHotkeys && !GameForeground.IsActive())
        };
        var update = updates = new UpdatePanel(Status);
        update.UpdateAvailableChanged += window.SetUpdateAvailable;
        window.Closed += (_, _) => { if (ReferenceEquals(updates, update)) { updates.Dispose(); updates = null; } };
        bearings.SetGameScreen(Layout.Game);
        window.BindProjectionSettings(projections.SettingsPanel());
        window.BindBearingSettings(bearings.SettingsPanel());
        window.BindGamepadSettings(gamepads.SettingsPanel());
        window.BindUpdateSettings(update.CreateView());
        UpdateExtraVisibility();
    }

    private void SyncPlayerLayouts()
    {
        if (bearings is { } layer) player?.SetLayoutOptions(layer.LayoutOptions, layer.ActiveLayoutId, Settings.ShowBearingLayoutPicker);
    }

    partial void PartOpened(BiliVideo video, BiliMetadata? metadata) => projections?.Select(video, metadata);

    partial void DrawExtras(VideoSample media, BiliVideo video)
    {
        projections?.Update(player, media);
        bearings?.Update(player, media);
    }

    partial void UpdateExtraVisibility()
    {
        projections?.Update(player, player?.Current);
        bearings?.Update(player, player?.Current);
        RefreshPad();
    }

    partial void ReleaseExtras()
    {
        gamepads?.Dispose();
        projections?.Dispose();
        bearings?.Dispose();
        updates?.Dispose();
        gamepads = null;
        projections = null;
        bearings = null;
        updates = null;
    }
}
