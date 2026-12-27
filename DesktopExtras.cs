using Gifa.Bearing;
using Gifa.Core;
using Gifa.Gamepad;
using Gifa.Overlays;
using Gifa.Playback;
using Gifa.Update;

namespace Gifa;

internal sealed partial class DesktopSession
{
    private ProjectionLayer? projections;
    private BearingLayer? bearings;
    private GamepadLayer? gamepads;
    private UpdatePanel? updates;

    partial void AttachExtras(Launcher window)
    {
        projections ??= new ProjectionLayer(Settings, SaveSoon, Status);
        if (bearings is null)
        {
            bearings = new BearingLayer(directory, Settings, SaveSoon, Status);
        bearings.GuidePosition.Metadata = MetadataAsync;
            bearings.LayoutChanged += SyncPlayerLayouts;
        }
        gamepads ??= new GamepadLayer(directory, Settings, SaveSoon, Status, (action, phase) => _ = RunActionAsync(action, phase, gamepad: true))
        {
            SuppressInput = () => launcher?.SuppressesHotkeys == true || bearings?.IsPlacingMarker == true || LoginBrowser is not null
        };
        var update = updates = new UpdatePanel(Status);
        update.UpdateAvailableChanged += window.SetUpdateAvailable;
        window.Closed += (_, _) => { if (ReferenceEquals(updates, update)) { updates.Dispose(); updates = null; } };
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
        gamepads?.Update(player);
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
