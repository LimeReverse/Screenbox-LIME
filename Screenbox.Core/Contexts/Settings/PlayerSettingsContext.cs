using System;
using System.Collections.Generic;
using System.Globalization;
using Screenbox.Core.Enums;
using Screenbox.Core.Helpers;
using Screenbox.Core.Services;

namespace Screenbox.Core.Contexts;

/// <summary>
/// Observable state holder for media player UI presentation, transport controls, seek intervals,
/// touch and pointer gestures, frame capture location, Lively audio visualizer, video upscaling,
/// and LibVLC engine configuration.
/// </summary>
public sealed partial class PlayerSettingsContext : SettingsContextBase<PlayerSettingsContext>
{
    private const string AutoResizeKey = "Player/AutoResize";
    private const string ShowControlsKey = "Player/ShowControls";
    private const string ControlsHideDelayKey = "Player/ControlsHideDelay";
    private const string HideTitleBarButtonsKey = "Player/HideTitleBarButtons";
    private const string HideControlsOnPointerExitKey = "Player/HideControlsOnPointerExit";
    private const string KillSwitchEnabledKey = "Player/KillSwitch/Enabled";
    private const string KillSwitchActionKey = "Player/KillSwitch/Action";
    private const string KillSwitchUseEscapeKey = "Player/KillSwitch/UseEscape";
    private const string KillSwitchUseBacktickKey = "Player/KillSwitch/UseBacktick";
    private const string KillSwitchLegacyCustomKeyKey = "Player/KillSwitch/CustomKey";
    private const string KillSwitchCustomTrigger1Key = "Player/KillSwitch/CustomTrigger1";
    private const string KillSwitchCustomTrigger2Key = "Player/KillSwitch/CustomTrigger2";
    private const string ShowChaptersKey = "Player/ShowChapters";
    private const string ScrollToZoomKey = "Player/ScrollToZoom";
    private const string ShowShuffleButtonKey = "Player/ShowShuffleButton";
    private const string ShowRepeatButtonKey = "Player/ShowRepeatButton";
    private const string ShowAudioAndCaptionButtonKey = "Player/ShowAudioAndCaptionButton";
    private const string ShowZoomModeButtonKey = "Player/ShowZoomModeButton";
    private const string ShowPinButtonKey = "Player/ShowPinButton";
    private const string ShowFullscreenButtonKey = "Player/ShowFullscreenButton";
    private const string ShowOpenFilesButtonKey = "Player/ShowOpenFilesButton";
    private const string ShowAddToPlaylistButtonKey = "Player/ShowAddToPlaylistButton";
    private const string ShowOpenWithButtonKey = "Player/ShowOpenWithButton";
    private const string ShowOpenInExplorerButtonKey = "Player/ShowOpenInExplorerButton";
    private const string ShowPropertiesButtonKey = "Player/ShowPropertiesButton";
    private const string ShowPlaybackSpeedButtonKey = "Player/ShowPlaybackSpeedButton";
    private const string ShowSaveFrameButtonKey = "Player/ShowSaveFrameButton";
    private const string ShowCastButtonKey = "Player/ShowCastButton";
    private const string ShowAspectRatioButtonKey = "Player/ShowAspectRatioButton";
    private const string PersistentShowRemainingTimeKey = "Values/ShowRemainingTime";
    private const string RewindStepKey = "Player/RewindStep";
    private const string FastForwardStepKey = "Player/FastForwardStep";
    private const string GeneralFrameCaptureFolderTokenKey = "General/FrameCaptureFolderToken";
    private const string GestureTapKey = "Player/Gesture/Tap";
    private const string GestureSwipeUpKey = "Player/Gesture/SwipeUp";
    private const string GestureSwipeDownKey = "Player/Gesture/SwipeDown";
    private const string GestureSwipeLeftKey = "Player/Gesture/SwipeLeft";
    private const string GestureSwipeRightKey = "Player/Gesture/SwipeRight";
    private const string GestureSlideVerticalKey = "Player/Gesture/SlideVertical";
    private const string GestureSlideHorizontalKey = "Player/Gesture/SlideHorizontal";
    private const string GesturePressAndHoldKey = "Player/Gesture/PressAndHold";
    private const string LivelyPathKey = "Player/Lively/Path";
    private const string AdvancedModeKey = "Advanced/IsEnabled";
    private const string AdvancedVideoUpscaleKey = "Advanced/VideoUpscale";
    private const string GlobalArgumentsKey = "Values/GlobalArguments";

    private static bool IsXbox => SystemInformation.IsXbox;

    public PlayerAutoResizeOption AutoResize
    {
        get => Get(AutoResizeKey, PlayerAutoResizeOption.Never);
        set => Set(AutoResizeKey, value);
    }

    public bool ShowControls
    {
        get => Get(ShowControlsKey, true);
        set => Set(ShowControlsKey, value);
    }

    public int ControlsHideDelay
    {
        get => Get(ControlsHideDelayKey, 3);
        set => Set(ControlsHideDelayKey, value);
    }

    public bool HideTitleBarButtonsWhenControlsHidden
    {
        get => Get(HideTitleBarButtonsKey, true);
        set => Set(HideTitleBarButtonsKey, value);
    }

    public bool HideControlsOnPointerExit
    {
        get => Get(HideControlsOnPointerExitKey, true);
        set => Set(HideControlsOnPointerExitKey, value);
    }

    public bool KillSwitchEnabled
    {
        get => Get(KillSwitchEnabledKey, false);
        set => Set(KillSwitchEnabledKey, value);
    }

    public KillSwitchAction KillSwitchAction
    {
        get => Get(KillSwitchActionKey, KillSwitchAction.StopAndHide);
        set => Set(KillSwitchActionKey, value);
    }

    public bool KillSwitchUseEscape
    {
        get => Get(KillSwitchUseEscapeKey, true);
        set => Set(KillSwitchUseEscapeKey, value);
    }

    public bool KillSwitchUseBacktick
    {
        get => Get(KillSwitchUseBacktickKey, true);
        set => Set(KillSwitchUseBacktickKey, value);
    }

    public string KillSwitchCustomTrigger1
    {
        get
        {
            string value = Get(KillSwitchCustomTrigger1Key, string.Empty);
            if (string.IsNullOrEmpty(value))
            {
                int legacyKey = Storage.GetValue(KillSwitchLegacyCustomKeyKey, 0);
                if (legacyKey > 0 && legacyKey < 255)
                {
                    string migrated = legacyKey.ToString(CultureInfo.InvariantCulture);
                    Set(KillSwitchCustomTrigger1Key, migrated);
                    Storage.SetValue(KillSwitchLegacyCustomKeyKey, 0);
                    return migrated;
                }
            }

            return value;
        }
        set => Set(KillSwitchCustomTrigger1Key, value ?? string.Empty);
    }

    public string KillSwitchCustomTrigger2
    {
        get => Get(KillSwitchCustomTrigger2Key, string.Empty);
        set => Set(KillSwitchCustomTrigger2Key, value ?? string.Empty);
    }

    /// <summary>
    /// Returns the distinct active trigger specifications (single virtual-key codes or <c>'+'</c>-joined combos)
    /// configured for the global kill switch.
    /// </summary>
    public IReadOnlyList<string> GetActiveKillSwitchTriggers()
    {
        List<string> triggers = new(4);
        HashSet<string> seen = new(StringComparer.Ordinal);

        void AddIfValid(string? spec)
        {
            string normalized = NormalizeKillSwitchTriggerSpec(spec);
            if (normalized.Length > 0 && seen.Add(normalized))
            {
                triggers.Add(normalized);
            }
        }

        if (KillSwitchUseEscape)
        {
            AddIfValid("27");
        }

        if (KillSwitchUseBacktick)
        {
            AddIfValid("192");
        }

        AddIfValid(KillSwitchCustomTrigger1);
        AddIfValid(KillSwitchCustomTrigger2);

        return triggers;
    }

    internal static string NormalizeKillSwitchTriggerSpec(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return string.Empty;
        }

        string[] parts = spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return string.Empty;
        }

        List<int> modifiers = new(3);
        List<int> others = new(parts.Length);
        HashSet<int> seen = new();

        foreach (string part in parts)
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int vk))
            {
                return string.Empty;
            }

            vk = NormalizeModifierVk(vk);
            if (vk <= 0 || vk >= 255 || !seen.Add(vk))
            {
                continue;
            }

            if (vk is 0x10 or 0x11 or 0x12)
            {
                modifiers.Add(vk);
            }
            else
            {
                others.Add(vk);
            }
        }

        if (modifiers.Count == 0 && others.Count == 0)
        {
            return string.Empty;
        }

        modifiers.Sort(static (a, b) => GetModifierOrder(a).CompareTo(GetModifierOrder(b)));

        List<string> ordered = new(modifiers.Count + others.Count);
        foreach (int mod in modifiers)
        {
            ordered.Add(mod.ToString(CultureInfo.InvariantCulture));
        }

        foreach (int key in others)
        {
            ordered.Add(key.ToString(CultureInfo.InvariantCulture));
        }

        return string.Join('+', ordered);
    }

    private static int NormalizeModifierVk(int vk) => vk switch
    {
        0xA0 or 0xA1 => 0x10,
        0xA2 or 0xA3 => 0x11,
        0xA4 or 0xA5 => 0x12,
        _ => vk
    };

    private static int GetModifierOrder(int vk) => vk switch
    {
        0x11 => 0, // Ctrl
        0x12 => 1, // Alt
        0x10 => 2, // Shift
        _ => 3
    };

    public bool ShowChapters
    {
        get => Get(ShowChaptersKey, true);
        set => Set(ShowChaptersKey, value);
    }

    public bool ScrollToZoom
    {
        get => Get(ScrollToZoomKey, false);
        set => Set(ScrollToZoomKey, value);
    }

    public bool ShowShuffleButton
    {
        get => Get(ShowShuffleButtonKey, true);
        set => Set(ShowShuffleButtonKey, value);
    }

    public bool ShowRepeatButton
    {
        get => Get(ShowRepeatButtonKey, true);
        set => Set(ShowRepeatButtonKey, value);
    }

    public bool ShowAudioAndCaptionButton
    {
        get => Get(ShowAudioAndCaptionButtonKey, true);
        set => Set(ShowAudioAndCaptionButtonKey, value);
    }

    public bool ShowZoomModeButton
    {
        get => Get(ShowZoomModeButtonKey, true);
        set => Set(ShowZoomModeButtonKey, value);
    }

    public bool ShowPinButton
    {
        get => Get(ShowPinButtonKey, true);
        set => Set(ShowPinButtonKey, value);
    }

    public bool ShowFullscreenButton
    {
        get => Get(ShowFullscreenButtonKey, true);
        set => Set(ShowFullscreenButtonKey, value);
    }

    public bool ShowOpenFilesButton
    {
        get => Get(ShowOpenFilesButtonKey, false);
        set => Set(ShowOpenFilesButtonKey, value);
    }

    public bool ShowAddToPlaylistButton
    {
        get => Get(ShowAddToPlaylistButtonKey, false);
        set => Set(ShowAddToPlaylistButtonKey, value);
    }

    public bool ShowOpenWithButton
    {
        get => Get(ShowOpenWithButtonKey, false);
        set => Set(ShowOpenWithButtonKey, value);
    }

    public bool ShowOpenInExplorerButton
    {
        get => Get(ShowOpenInExplorerButtonKey, false);
        set => Set(ShowOpenInExplorerButtonKey, value);
    }

    public bool ShowPropertiesButton
    {
        get => Get(ShowPropertiesButtonKey, false);
        set => Set(ShowPropertiesButtonKey, value);
    }

    public bool ShowPlaybackSpeedButton
    {
        get => Get(ShowPlaybackSpeedButtonKey, false);
        set => Set(ShowPlaybackSpeedButtonKey, value);
    }

    public bool ShowSaveFrameButton
    {
        get => Get(ShowSaveFrameButtonKey, false);
        set => Set(ShowSaveFrameButtonKey, value);
    }

    public bool ShowCastButton
    {
        get => Get(ShowCastButtonKey, false);
        set => Set(ShowCastButtonKey, value);
    }

    public bool ShowAspectRatioButton
    {
        get => Get(ShowAspectRatioButtonKey, false);
        set => Set(ShowAspectRatioButtonKey, value);
    }

    public bool ShowRemainingTime
    {
        get => Get(PersistentShowRemainingTimeKey, false);
        set => Set(PersistentShowRemainingTimeKey, value);
    }

    public int RewindStep
    {
        get => Get(RewindStepKey, 5);
        set => Set(RewindStepKey, value);
    }

    public int FastForwardStep
    {
        get => Get(FastForwardStepKey, 5);
        set => Set(FastForwardStepKey, value);
    }

    public string FrameCaptureFolderToken
    {
        get => Get(GeneralFrameCaptureFolderTokenKey, string.Empty);
        set => Set(GeneralFrameCaptureFolderTokenKey, value);
    }

    public PlaybackActionKind GestureTap
    {
        get => Get(GestureTapKey, IsXbox ? PlaybackActionKind.None : PlaybackActionKind.PlayPause);
        set => Set(GestureTapKey, value);
    }

    public PlaybackActionKind GestureSwipeUp
    {
        get => Get(GestureSwipeUpKey, IsXbox ? PlaybackActionKind.None : PlaybackActionKind.IncreaseVolume);
        set => Set(GestureSwipeUpKey, value);
    }

    public PlaybackActionKind GestureSwipeDown
    {
        get => Get(GestureSwipeDownKey, IsXbox ? PlaybackActionKind.None : PlaybackActionKind.DecreaseVolume);
        set => Set(GestureSwipeDownKey, value);
    }

    public PlaybackActionKind GestureSwipeLeft
    {
        get => Get(GestureSwipeLeftKey, IsXbox ? PlaybackActionKind.None : PlaybackActionKind.Rewind);
        set => Set(GestureSwipeLeftKey, value);
    }

    public PlaybackActionKind GestureSwipeRight
    {
        get => Get(GestureSwipeRightKey, IsXbox ? PlaybackActionKind.None : PlaybackActionKind.FastForward);
        set => Set(GestureSwipeRightKey, value);
    }

    public bool GestureSlideVertical
    {
        get => Get(GestureSlideVerticalKey, !IsXbox);
        set => Set(GestureSlideVerticalKey, value);
    }

    public bool GestureSlideHorizontal
    {
        get => Get(GestureSlideHorizontalKey, !IsXbox);
        set => Set(GestureSlideHorizontalKey, value);
    }

    public bool GesturePressAndHold
    {
        get => Get(GesturePressAndHoldKey, !IsXbox);
        set => Set(GesturePressAndHoldKey, value);
    }

    public string LivelyActivePath
    {
        get => Get(LivelyPathKey, string.Empty);
        set => Set(LivelyPathKey, value);
    }

    public bool AdvancedMode
    {
        get => Get(AdvancedModeKey, false);
        set => Set(AdvancedModeKey, value);
    }

    public VideoUpscaleOption VideoUpscale
    {
        get => Get(AdvancedVideoUpscaleKey, VideoUpscaleOption.Linear);
        set => Set(AdvancedVideoUpscaleKey, value);
    }

    public string GlobalArguments
    {
        get => Get(GlobalArgumentsKey, string.Empty);
        set => Set(GlobalArgumentsKey, value);
    }

    public PlayerSettingsContext(ISettingsStorage storage) : base(storage)
    {
    }
}
