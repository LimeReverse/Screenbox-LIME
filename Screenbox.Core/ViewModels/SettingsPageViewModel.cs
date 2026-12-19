using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.WinUI;
using Microsoft.Extensions.Logging;
using Screenbox.Core.Contexts;
using Screenbox.Core.Coordinators;
using Screenbox.Core.Enums;
using Screenbox.Core.Helpers;
using Screenbox.Core.Messages;
using Screenbox.Core.Services;
using Windows.Devices.Enumeration;
using Windows.Storage;
using Windows.System;
using Windows.UI.Xaml;

namespace Screenbox.Core.ViewModels;

public sealed partial class SettingsPageViewModel : ObservableRecipient
{
    public PlayerSettingsContext PlayerSettings { get; }
    public LibrarySettingsContext LibrarySettings { get; }
    public PlaybackSettingsContext PlaybackSettings { get; }
    public GeneralSettingsContext GeneralSettings { get; }

    [ObservableProperty] public partial string Language { get; set; }
    [ObservableProperty] public partial bool ShowRecent { get; set; }
    [ObservableProperty] public partial bool SearchRemovableStorage { get; set; }
    [ObservableProperty] public partial bool AdvancedMode { get; set; }
    [ObservableProperty] public partial int VideoUpscaling { get; set; }
    [ObservableProperty] public partial string GlobalArguments { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsRelaunchRequired { get; set; }
    [ObservableProperty] public partial StorageFolder? FrameCaptureFolder { get; set; }
    [ObservableProperty] public partial bool KillSwitchEnabled { get; set; }
    [ObservableProperty] public partial KillSwitchAction KillSwitchAction { get; set; }
    [ObservableProperty] public partial bool KillSwitchUseEscape { get; set; }
    [ObservableProperty] public partial bool KillSwitchUseBacktick { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KillSwitchCustomKeyLabel))]
    [NotifyPropertyChangedFor(nameof(HasKillSwitchCustomKey))]
    public partial int KillSwitchCustomKey { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PickKillSwitchKeyButtonLabel))]
    public partial bool IsPickingKillSwitchKey { get; set; }

    [ObservableProperty] public partial IReadOnlyList<StorageFolder> MusicLocations { get; set; } = [];

    [ObservableProperty] public partial IReadOnlyList<StorageFolder> VideoLocations { get; set; } = [];

    [ObservableProperty] public partial IReadOnlyList<StorageFolder> RemovableStorageFolders { get; set; } = [];

    public IReadOnlyList<PlayerAutoResizeOption> PlayerAutoResizeOptions { get; } = Enum.GetValues<PlayerAutoResizeOption>();

    public IReadOnlyList<int> VolumeBoostOptions { get; } = _volumeOptions;

    public IReadOnlyList<int> PlayerSeekStepOptions { get; } = new[] { 5, 10, 15, 20, 30 };

    public IReadOnlyList<int> PlayerControlsHideDelayOptions { get; } = new[] { 0, 1, 2, 3, 4, 5 };

    public IReadOnlyList<KillSwitchAction> KillSwitchActionOptions { get; } = Enum.GetValues<KillSwitchAction>();

    public IReadOnlyList<PlaybackActionKind> GestureOptions { get; } = Enum.GetValues<PlaybackActionKind>();

    public bool HasKillSwitchCustomKey => KillSwitchCustomKey > 0;

    public string KillSwitchCustomKeyLabel => FormatVirtualKeyName(KillSwitchCustomKey);

    public string PickKillSwitchKeyButtonLabel => IsPickingKillSwitchKey ? "Press any key..." : "Pick key...";

    private static readonly int[] _volumeOptions = [100, 125, 150, 200];

    private readonly IWindowService _windowService;
    private readonly IFilesService _filesService;
    private readonly LibraryContext _libraryContext;
    private readonly ILibraryCoordinator _libraryCoordinator;
    private readonly IRecentMediaCoordinator _recentMediaCoordinator;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly DispatcherQueueTimer _storageDeviceRefreshTimer;
    private readonly DeviceWatcher? _portableStorageDeviceWatcher;
    private readonly IPlaybackProgressTracker _playbackProgressTracker;
    private readonly ILogger<SettingsPageViewModel> _logger;
    private readonly bool _isInitialized;
    private static InitialValues? _initialValues;
    private StorageLibrary? _videosLibrary;
    private StorageLibrary? _musicLibrary;

    private record InitialValues(string GlobalArguments, bool AdvancedMode, int VideoUpscaling, string Language)
    {
        public string GlobalArguments { get; } = GlobalArguments;
        public bool AdvancedMode { get; } = AdvancedMode;
        public int VideoUpscaling { get; } = VideoUpscaling;
        public string Language { get; } = Language;
    }

    public SettingsPageViewModel(
        PlayerSettingsContext playerSettings,
        LibrarySettingsContext librarySettings,
        PlaybackSettingsContext playbackSettings,
        GeneralSettingsContext generalSettings,
        IWindowService windowService,
        IFilesService filesService,
        LibraryContext libraryContext,
        ILibraryCoordinator libraryCoordinator,
        IRecentMediaCoordinator recentMediaCoordinator,
        IPlaybackProgressTracker playbackProgressTracker,
        ILogger<SettingsPageViewModel> logger)
    {
        PlayerSettings = playerSettings;
        LibrarySettings = librarySettings;
        PlaybackSettings = playbackSettings;
        GeneralSettings = generalSettings;
        _windowService = windowService;
        _filesService = filesService;
        _libraryContext = libraryContext;
        _libraryCoordinator = libraryCoordinator;
        _recentMediaCoordinator = recentMediaCoordinator;
        _playbackProgressTracker = playbackProgressTracker;
        _logger = logger;
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        _storageDeviceRefreshTimer = _dispatcherQueue.CreateTimer();

        if (SystemInformation.IsXbox)
        {
            _portableStorageDeviceWatcher = DeviceInformation.CreateWatcher(DeviceClass.PortableStorageDevice);
            _portableStorageDeviceWatcher.Updated += OnPortableStorageDeviceChanged;
            _portableStorageDeviceWatcher.Removed += OnPortableStorageDeviceChanged;
            _portableStorageDeviceWatcher.Start();
        }

        // Load values
        Language = GeneralSettings.Language;
        ShowRecent = GeneralSettings.ShowRecent;
        SearchRemovableStorage = LibrarySettings.SearchRemovableStorage;
        AdvancedMode = PlayerSettings.AdvancedMode;
        VideoUpscaling = (int)PlayerSettings.VideoUpscale;
        GlobalArguments = PlayerSettings.GlobalArguments;
        KillSwitchEnabled = PlayerSettings.KillSwitchEnabled;
        KillSwitchAction = PlayerSettings.KillSwitchAction;
        KillSwitchUseEscape = PlayerSettings.KillSwitchUseEscape;
        KillSwitchUseBacktick = PlayerSettings.KillSwitchUseBacktick;
        KillSwitchCustomKey = PlayerSettings.KillSwitchCustomKey;
        _isInitialized = true;

        // Setting initial values for relaunch check
        _initialValues ??= new InitialValues(GlobalArguments, AdvancedMode, VideoUpscaling, Language);
        CheckForRelaunch();
    }

    partial void OnLanguageChanged(string value)
    {
        GeneralSettings.Language = value;
        CheckForRelaunch();
    }

    partial void OnShowRecentChanged(bool value)
    {
        GeneralSettings.ShowRecent = value;
    }

    partial void OnSearchRemovableStorageChanged(bool value)
    {
        LibrarySettings.SearchRemovableStorage = value;
        if (SystemInformation.IsXbox && RemovableStorageFolders.Count > 0)
        {
            _dispatcherQueue.TryEnqueue(async () => await RefreshLibrariesAsync());
        }
    }

    partial void OnAdvancedModeChanged(bool value)
    {
        PlayerSettings.AdvancedMode = value;
        CheckForRelaunch();
    }

    partial void OnVideoUpscalingChanged(int value)
    {
        PlayerSettings.VideoUpscale = (VideoUpscaleOption)value;
        CheckForRelaunch();
    }

    partial void OnGlobalArgumentsChanged(string value)
    {
        string sanitized = VlcArgumentHelper.SanitizeArguments(value);
        if (sanitized != value)
        {
            GlobalArguments = sanitized;
            return;
        }

        PlayerSettings.GlobalArguments = sanitized;
        CheckForRelaunch();
    }

    partial void OnKillSwitchEnabledChanged(bool value)
    {
        if (!_isInitialized) return;
        PlayerSettings.KillSwitchEnabled = value;
        if (!value)
        {
            IsPickingKillSwitchKey = false;
        }

        SyncKillSwitch();
    }

    partial void OnKillSwitchActionChanged(KillSwitchAction value)
    {
        if (!_isInitialized) return;
        PlayerSettings.KillSwitchAction = value;
        SyncKillSwitch();
    }

    partial void OnKillSwitchUseEscapeChanged(bool value)
    {
        if (!_isInitialized) return;
        PlayerSettings.KillSwitchUseEscape = value;
        SyncKillSwitch();
    }

    partial void OnKillSwitchUseBacktickChanged(bool value)
    {
        if (!_isInitialized) return;
        PlayerSettings.KillSwitchUseBacktick = value;
        SyncKillSwitch();
    }

    partial void OnKillSwitchCustomKeyChanged(int value)
    {
        if (!_isInitialized) return;
        PlayerSettings.KillSwitchCustomKey = value;
        SyncKillSwitch();
    }

    [RelayCommand]
    private void TogglePickKillSwitchKey()
    {
        IsPickingKillSwitchKey = !IsPickingKillSwitchKey;
    }

    [RelayCommand]
    private void ClearKillSwitchCustomKey()
    {
        IsPickingKillSwitchKey = false;
        KillSwitchCustomKey = 0;
    }

    /// <summary>
    /// Captures a virtual key press while custom kill-switch key picking mode is active.
    /// </summary>
    /// <param name="key">The pressed virtual key.</param>
    /// <returns><see langword="true"/> if the key was captured; otherwise, <see langword="false"/>.</returns>
    public bool TryCaptureKillSwitchKey(VirtualKey key)
    {
        if (!IsPickingKillSwitchKey) return false;

        int vk = (int)key;
        if (vk <= 0 || vk >= 255) return false;

        IsPickingKillSwitchKey = false;
        KillSwitchCustomKey = vk;
        return true;
    }

    [RelayCommand]
    private async Task RefreshLibrariesAsync()
    {
        await Task.WhenAll(RefreshMusicLibrary(), RefreshVideosLibrary());
    }

    [RelayCommand]
    private async Task AddVideosFolderAsync()
    {
        if (_videosLibrary == null) return;
        await _videosLibrary.RequestAddFolderAsync();
    }

    [RelayCommand]
    private async Task RemoveVideosFolderAsync(StorageFolder folder)
    {
        if (_videosLibrary == null) return;
        try
        {
            await _videosLibrary.RequestRemoveFolderAsync(folder);
        }
        catch (Exception)
        {
            // System.Exception: The remote procedure call was cancelled.
            // pass
        }
    }

    [RelayCommand]
    private async Task AddMusicFolderAsync()
    {
        if (_musicLibrary == null) return;
        await _musicLibrary.RequestAddFolderAsync();
    }

    [RelayCommand]
    private async Task RemoveMusicFolderAsync(StorageFolder folder)
    {
        if (_musicLibrary == null) return;
        try
        {
            await _musicLibrary.RequestRemoveFolderAsync(folder);
        }
        catch (Exception)
        {
            // System.Exception: The remote procedure call was cancelled.
            // pass
        }
    }

    [RelayCommand]
    private async Task ChangeFrameCaptureLocationAsync()
    {
        StorageFolder? folder = await _filesService.PickFolderAsync();
        if (folder is null) return;

        PlayerSettings.FrameCaptureFolderToken =
            _filesService.SetFrameCaptureFolder(folder, PlayerSettings.FrameCaptureFolderToken);
        FrameCaptureFolder = folder;
    }

    [RelayCommand]
    private async Task OpenFrameCaptureFolderAsync()
    {
        try
        {
            await LoadFrameCaptureFolderAsync();
            if (FrameCaptureFolder is not null)
            {
                await _filesService.OpenFolderAsync(FrameCaptureFolder);
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to open the frame capture folder.");
        }
    }

    [RelayCommand]
    private async Task ClearRecentHistory()
    {
        await _recentMediaCoordinator.ClearAsync();
    }

    [RelayCommand]
    private async Task ClearPlaybackPositionHistoryAsync()
    {
        try
        {
            _playbackProgressTracker.ClearAll();
            await _playbackProgressTracker.SaveToDiskAsync();
        }
        catch (Exception)
        {
            // pass
        }
    }

    public void OnNavigatedFrom()
    {
        IsPickingKillSwitchKey = false;
        if (SystemInformation.IsXbox)
            _portableStorageDeviceWatcher?.Stop();
    }

    public async Task LoadLibraryLocations()
    {
        if (_videosLibrary == null)
        {
            _videosLibrary = _libraryContext.VideosStorageLibrary;
            if (_videosLibrary != null)
            {
                _videosLibrary.DefinitionChanged += LibraryOnDefinitionChanged;
            }
        }

        if (_musicLibrary == null)
        {
            _musicLibrary = _libraryContext.MusicStorageLibrary;
            if (_musicLibrary != null)
            {
                _musicLibrary.DefinitionChanged += LibraryOnDefinitionChanged;
            }
        }

        UpdateLibraryLocations();
        await UpdateRemovableStorageFoldersAsync();
    }

    public async Task LoadFrameCaptureFolderAsync()
    {
        try
        {
            FrameCaptureFolder = await _filesService.GetFrameCaptureFolderAsync(PlayerSettings.FrameCaptureFolderToken);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to load the frame capture folder.");
        }
    }

    private void LibraryOnDefinitionChanged(StorageLibrary sender, object args)
    {
        _dispatcherQueue.TryEnqueue(UpdateLibraryLocations);
    }

    private void OnPortableStorageDeviceChanged(DeviceWatcher sender, DeviceInformationUpdate args)
    {
        async void RefreshAction() => await UpdateRemovableStorageFoldersAsync();
        _storageDeviceRefreshTimer.Debounce(RefreshAction, TimeSpan.FromMilliseconds(500));
    }

    private void UpdateLibraryLocations()
    {
        if (_videosLibrary != null)
        {
            VideoLocations = _videosLibrary.Folders.ToArray();
        }

        if (_musicLibrary != null)
        {
            MusicLocations = _musicLibrary.Folders.ToArray();
        }
    }

    private async Task UpdateRemovableStorageFoldersAsync()
    {
        if (SystemInformation.IsXbox)
        {
            if (SystemInformation.IsKnownFolderRequestAccessSupported)
            {
                var accessStatus = await KnownFolders.RequestAccessAsync(KnownFolderId.RemovableDevices);
                if (accessStatus != KnownFoldersAccessStatus.Allowed)
                {
                    RemovableStorageFolders = [];
                    return;
                }
            }

            RemovableStorageFolders = (await KnownFolders.RemovableDevices.GetFoldersAsync()).ToArray();
        }
    }

    private async Task RefreshMusicLibrary()
    {
        try
        {
            await _libraryCoordinator.FetchMusicAsync(false);
        }
        catch (UnauthorizedAccessException)
        {
            Messenger.Send(new NotificationMessage(NotificationLevel.Error, NotificationKind.MusicLibraryAccessDenied));
        }
        catch (Exception e)
        {
            Messenger.Send(new NotificationMessage(NotificationLevel.Error, NotificationKind.None, message: e.Message));
            _logger.LogError(e, "Failed to refresh the music library from settings.");
        }
    }

    private async Task RefreshVideosLibrary()
    {
        try
        {
            await _libraryCoordinator.FetchVideosAsync(false);
        }
        catch (UnauthorizedAccessException)
        {
            Messenger.Send(new NotificationMessage(NotificationLevel.Error, NotificationKind.VideosLibraryAccessDenied));
        }
        catch (Exception e)
        {
            Messenger.Send(new NotificationMessage(NotificationLevel.Error, NotificationKind.None, message: e.Message));
            _logger.LogError(e, "Failed to refresh the videos library from settings.");
        }
    }

    private void SyncKillSwitch()
    {
        _ = _windowService.SyncKillSwitchAsync(
            PlayerSettings.KillSwitchEnabled,
            PlayerSettings.KillSwitchAction,
            PlayerSettings.GetActiveKillSwitchKeys());
    }

    private static string FormatVirtualKeyName(int vk)
    {
        if (vk <= 0) return "None";

        return vk switch
        {
            0x08 => "Backspace",
            0x09 => "Tab",
            0x0D => "Enter",
            0x10 => "Shift",
            0x11 => "Ctrl",
            0x12 => "Alt",
            0x13 => "Pause",
            0x14 => "Caps Lock",
            0x1B => "Esc",
            0x20 => "Space",
            0x21 => "Page Up",
            0x22 => "Page Down",
            0x23 => "End",
            0x24 => "Home",
            0x25 => "Left",
            0x26 => "Up",
            0x27 => "Right",
            0x28 => "Down",
            0x2C => "Print Screen",
            0x2D => "Insert",
            0x2E => "Delete",
            >= 0x30 and <= 0x39 => ((char)vk).ToString(),
            >= 0x41 and <= 0x5A => ((char)vk).ToString(),
            >= 0x60 and <= 0x69 => $"Num {vk - 0x60}",
            0x6A => "Num *",
            0x6B => "Num +",
            0x6D => "Num -",
            0x6E => "Num .",
            0x6F => "Num /",
            >= 0x70 and <= 0x87 => $"F{vk - 0x6F}",
            0x90 => "Num Lock",
            0x91 => "Scroll Lock",
            0xBA => ";",
            0xBB => "=",
            0xBC => ",",
            0xBD => "-",
            0xBE => ".",
            0xBF => "/",
            0xC0 => "` (~)",
            0xDB => "[",
            0xDC => "\\",
            0xDD => "]",
            0xDE => "'",
            _ => Enum.IsDefined((VirtualKey)vk)
                ? ((VirtualKey)vk).ToString()
                : $"Key 0x{vk:X2}"
        };
    }

    private void CheckForRelaunch()
    {
        if (_initialValues == null) return;

        // Check if upscaling mode has been changed
        bool upscalingChanged = _initialValues.VideoUpscaling != VideoUpscaling;

        // Check if app language has been changed
        bool languageChanged = _initialValues.Language != Language;

        // Check if global arguments have been changed
        bool argsChanged = _initialValues.GlobalArguments != GlobalArguments;

        // Check if advanced mode has been changed
        bool modeChanged = _initialValues.AdvancedMode != AdvancedMode;

        // Check if there are any global arguments set
        bool hasArgs = GlobalArguments.Length > 0;

        // Check if advanced mode is on, and if global arguments are set
        bool whenOn = modeChanged && AdvancedMode && hasArgs;

        // Check if advanced mode is off, and if global arguments are set or have been removed
        bool whenOff = modeChanged && !AdvancedMode && ((!hasArgs && argsChanged) || hasArgs);

        // Require relaunch when advanced mode is on and global arguments have been changed
        bool whenOnAndChanged = AdvancedMode && argsChanged;

        // Combine everything
        IsRelaunchRequired = upscalingChanged || languageChanged || whenOn || whenOff || whenOnAndChanged;
    }
}
