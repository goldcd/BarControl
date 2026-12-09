using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using BarControl.Core.Audio;
using BarControl.Core.Cec;
using BarControl.Core.Cec.Native;
using BarControl.Core.Config;
using BarControl.Core.Display;
using BarControl.Core.Engine;
using BarControl.Core.Logging;
using BarControl.Core.Startup;
using BarControl.Core.Tray;
using BarControl.Core.Update;

namespace BarControl.UI;

public class MainWindowViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly WindowRelocationEngine _engine;
    private readonly TrayIconService _trayService;
    private readonly AudioKeepAliveService? _audioService;
    private readonly CecService? _cecService;
    private readonly BitstreamVolumeProxyService? _bitstreamProxyService;
    private readonly AppSettings _settings;

    private bool _isGuardActive = true;

    public ObservableCollection<DisplayInfo> Displays { get; } = new();

    public bool IsGuardActive
    {
        get => _isGuardActive;
        set
        {
            if (_isGuardActive != value)
            {
                _isGuardActive = value;
                _settings.IsGuardEnabled = value;
                _trayService.SetGuardState(value);
                SyncConfiguration();
                SaveSettings();
                OnPropertyChanged();
            }
        }
    }

    public string AppVersion
    {
        get
        {
            var v = typeof(MainWindowViewModel).Assembly.GetName().Version;
            return v != null ? $"v{v.Major}.{v.Minor}.{Math.Max(v.Build, 0)}" : "v0.1.0";
        }
    }

    private readonly UpdateService _updateService = new();
    private UpdateInfo? _availableUpdate;
    private string? _lastNotifiedUpdateVersion;
    private bool _isDownloadingUpdate;
    private string _updateButtonText = "Update";
    private DateTime _lastUpdateCheckUtc = DateTime.MinValue;
    private CancellationTokenSource? _backgroundCts = new();
    private CancellationTokenSource? _displayRefreshCts;
    private readonly object _displayRefreshLock = new();
    private bool _isLoadingDisplays;
    private int _lastCecPowerStatus = LibCec.CEC_POWER_STATUS_UNKNOWN;
    private string _lastLoggedTopologySignature = string.Empty;
    private bool _isDisposed;

    public bool IsUpdateAvailable => _availableUpdate != null;
    public string? AvailableUpdateVersion => _availableUpdate?.Version;

    public bool IsDownloadingUpdate
    {
        get => _isDownloadingUpdate;
        set
        {
            if (_isDownloadingUpdate != value)
            {
                _isDownloadingUpdate = value;
                OnPropertyChanged();
            }
        }
    }

    public string UpdateButtonText
    {
        get => _updateButtonText;
        set
        {
            if (_updateButtonText != value)
            {
                _updateButtonText = value;
                OnPropertyChanged();
            }
        }
    }

    public async Task CheckForUpdatesAsync(bool force = false)
    {
        try
        {
            if (!force && (DateTime.UtcNow - _lastUpdateCheckUtc).TotalSeconds < 30)
                return;

            _lastUpdateCheckUtc = DateTime.UtcNow;
            var update = await _updateService.CheckForUpdateAsync();
            if (update != null)
            {
                Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    _availableUpdate = update;
                    UpdateButtonText = $"Update to {update.Version}";
                    OnPropertyChanged(nameof(IsUpdateAvailable));
                    OnPropertyChanged(nameof(AvailableUpdateVersion));

                    if (!string.Equals(_lastNotifiedUpdateVersion, update.Version, StringComparison.OrdinalIgnoreCase))
                    {
                        _lastNotifiedUpdateVersion = update.Version;
                        LogService.LogInfo($"Update: New version {update.Version} detected; showing tray notification.");
                        _trayService.ShowUpdateNotification(update.Version);
                    }
                });
            }
        }
        catch
        {
            // Silently ignore check failures
        }
    }

    public async Task ApplyUpdateAsync()
    {
        if (_availableUpdate == null || IsDownloadingUpdate)
            return;

        try
        {
            IsDownloadingUpdate = true;
            UpdateButtonText = "Downloading...";
            var progress = new Progress<double>(p =>
            {
                UpdateButtonText = $"Downloading... {p:P0}";
            });

            await _updateService.ApplyUpdateAsync(_availableUpdate, progress);
        }
        catch (Exception ex)
        {
            IsDownloadingUpdate = false;
            UpdateButtonText = "Update failed (retry)";
            MessageBox.Show($"Could not apply update:\n{ex.Message}", "Update Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public bool StartWithWindows
    {
        get => _settings.StartWithWindows;
        set
        {
            if (_settings.StartWithWindows != value)
            {
                _settings.StartWithWindows = value;
                StartupService.SetStartup(value);
                SaveSettings();
                OnPropertyChanged();
            }
        }
    }

    public bool StartMinimized
    {
        get => _settings.StartMinimized;
        set
        {
            if (_settings.StartMinimized != value)
            {
                _settings.StartMinimized = value;
                SaveSettings();
                OnPropertyChanged();
            }
        }
    }

    public MainWindowViewModel(
        WindowRelocationEngine engine,
        TrayIconService trayService,
        AudioKeepAliveService? audioService = null,
        CecService? cecService = null,
        BitstreamVolumeProxyService? bitstreamProxyService = null)
    {
        _engine = engine;
        _trayService = trayService;
        _audioService = audioService;
        _cecService = cecService;
        _bitstreamProxyService = bitstreamProxyService;
        _settings = ConfigService.Load();

        if (_audioService != null)
        {
            _audioService.IsEnabled = true;
        }

        if (_cecService != null)
        {
            _cecService.AutoPowerSyncEnabled = _settings.CecPowerSyncEnabled;
            _cecService.WakeOnStartupEnabled = _settings.CecWakeOnStartupEnabled;
            _cecService.StateChanged += OnCecStateChanged;
        }

        if (_bitstreamProxyService != null)
        {
            _bitstreamProxyService.IsEnabled = _settings.BitstreamVolumeProxyEnabled;
            _bitstreamProxyService.StateChanged += OnBitstreamProxyStateChanged;
        }

        if (_settings.StartWithWindows)
        {
            // Ensure the Windows Run registry entry points to the current executable path (e.g. after install)
            StartupService.SetStartup(true);
        }

        _isGuardActive = _settings.IsGuardEnabled;
        _trayService.SetGuardState(_isGuardActive);

        SystemEvents.DisplaySettingsChanged += OnSystemDisplaySettingsChanged;
        SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;

        LoadDisplays();

        // Schedule settle refreshes shortly after startup in case BarControl launched
        // before a DisplayPort monitor or HDMI soundbar finished handshake at Windows login.
        ScheduleDisplayRefresh(immediate: false);

        StartBackgroundUpdateLoop();
    }

    private void StartBackgroundUpdateLoop()
    {
        var token = _backgroundCts?.Token ?? CancellationToken.None;
        _ = Task.Run(async () =>
        {
            try
            {
                // Initial check after login/startup once network and shell notification tray settle
                await Task.Delay(TimeSpan.FromSeconds(5), token);
                await CheckForUpdatesAsync(force: true);

                // Retry once after 45s on cold boot in case Wi-Fi/Ethernet wasn't ready at 5s
                if (_availableUpdate == null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(45), token);
                    if (_availableUpdate == null)
                    {
                        await CheckForUpdatesAsync(force: true);
                    }
                }

                // Periodic check every 6 hours for always-on PCs
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromHours(6), token);
                    await CheckForUpdatesAsync(force: true);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, token);
    }

    private void OnSystemDisplaySettingsChanged(object? sender, EventArgs e)
    {
        ScheduleDisplayRefresh(immediate: true);
    }

    private void OnSystemPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            ScheduleDisplayRefresh(immediate: true);

            // Also check for updates after wake if we haven't checked in >4 hours
            if ((DateTime.UtcNow - _lastUpdateCheckUtc).TotalHours >= 4)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(10000);
                    await CheckForUpdatesAsync(force: true);
                });
            }
        }
    }

    /// <summary>
    /// Refreshes connected monitors and schedules delayed settle re-scans so slow DisplayPort link
    /// training (e.g. QD-OLED wake from sleep) and HDMI audio endpoint arrivals are reliably picked up.
    /// </summary>
    public void ScheduleDisplayRefresh(bool immediate = true)
    {
        if (_isDisposed) return;

        if (immediate)
        {
            Application.Current?.Dispatcher.InvokeAsync(LoadDisplays);
        }

        CancellationToken token;
        lock (_displayRefreshLock)
        {
            _displayRefreshCts?.Cancel();
            _displayRefreshCts?.Dispose();
            _displayRefreshCts = new CancellationTokenSource();
            token = _displayRefreshCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(850, token);
                Application.Current?.Dispatcher.InvokeAsync(LoadDisplays);

                await Task.Delay(1800, token);
                Application.Current?.Dispatcher.InvokeAsync(LoadDisplays);

                await Task.Delay(3000, token);
                Application.Current?.Dispatcher.InvokeAsync(LoadDisplays);
            }
            catch (OperationCanceledException)
            {
            }
        }, token);
    }

    private void OnBitstreamProxyStateChanged()
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            OnPropertyChanged(nameof(IsBitstreamProxyEnabled));
            OnPropertyChanged(nameof(IsBitstreamActive));
            OnPropertyChanged(nameof(BitstreamProxyStatusText));
            OnPropertyChanged(nameof(BitstreamProxySubtitleText));
            OnPropertyChanged(nameof(BitstreamProxyBadgeBackground));
            OnPropertyChanged(nameof(BitstreamProxyBadgeBorderBrush));
            OnPropertyChanged(nameof(BitstreamProxyBadgeForeground));
            OnPropertyChanged(nameof(BitstreamProxyCardBorderBrush));
        });
    }

    private void OnCecStateChanged()
    {
        int currentPower = _cecService?.PowerStatus ?? LibCec.CEC_POWER_STATUS_UNKNOWN;
        bool transitionedToOn = currentPower == LibCec.CEC_POWER_STATUS_ON &&
                                _lastCecPowerStatus != LibCec.CEC_POWER_STATUS_ON;
        _lastCecPowerStatus = currentPower;

        if (transitionedToOn)
        {
            // When the soundbar finishes powering on via HDMI-CEC, rescan after brief settle
            // so HDMI display HPD and WASAPI audio endpoints are picked up automatically.
            ScheduleDisplayRefresh(immediate: false);
        }

        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            OnPropertyChanged(nameof(IsCecConnected));
            OnPropertyChanged(nameof(CecPortName));
            OnPropertyChanged(nameof(SoundbarCecName));
            OnPropertyChanged(nameof(SoundbarVendor));
            NotifyPowerButtonState();
        });
    }

    private DisplayInfo? _selectedSoundbar;
    public DisplayInfo? SelectedSoundbar
    {
        get => _selectedSoundbar;
        set
        {
            if (_selectedSoundbar != value)
            {
                _selectedSoundbar = value;
                // Only persist the soundbar identifier on user selection (not transient re-enumerations)
                // and never overwrite saved soundbar preference with the OS primary monitor.
                if (!_isLoadingDisplays && value != null && !value.IsOsPrimary)
                {
                    _settings.SelectedSoundbarIdentifier = !string.IsNullOrEmpty(value.HardwareId) ? value.HardwareId : value.FriendlyName;
                    SaveSettings();
                }
                UpdateBitstreamProxyTarget();
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsPhantomDisplayGuardEnabled));
                OnPropertyChanged(nameof(CanEnablePhantomDisplayGuard));
                OnPropertyChanged(nameof(PhantomDisplayGuardToolTip));
                OnPropertyChanged(nameof(IsAudioKeepAliveEnabled));
            }
        }
    }

    public bool IsBitstreamProxyEnabled
    {
        get => _settings.BitstreamVolumeProxyEnabled;
        set
        {
            if (_settings.BitstreamVolumeProxyEnabled != value)
            {
                _settings.BitstreamVolumeProxyEnabled = value;
                if (_bitstreamProxyService != null)
                {
                    _bitstreamProxyService.IsEnabled = value;
                }
                SaveSettings();
                OnPropertyChanged();
                OnBitstreamProxyStateChanged();
            }
        }
    }

    public bool IsBitstreamActive => _bitstreamProxyService?.IsBitstreamActive ?? false;

    public string BitstreamProxyStatusText
    {
        get
        {
            if (!IsBitstreamProxyEnabled) return "DISABLED";
            return IsBitstreamActive ? "ATMOS / BITSTREAM ACTIVE" : "STANDBY (PCM)";
        }
    }

    public string BitstreamProxySubtitleText
    {
        get
        {
            if (IsBitstreamActive && _bitstreamProxyService != null)
            {
                string restoreHint = (_bitstreamProxyService.SavedWindowsVolume >= 0 && _bitstreamProxyService.SavedSoundbarVolume >= 0)
                    ? $" (will restore Win: {_bitstreamProxyService.SavedWindowsVolume}%, Bar: {_bitstreamProxyService.SavedSoundbarVolume}% when stream ends)"
                    : string.Empty;
                return $"Active: Keyboard & Windows volume controls are now directly driving your soundbar via HDMI-CEC{restoreHint}.";
            }
            return "Automatically detects Dolby Atmos / DTS streams, relays keyboard volume keys to your soundbar, and restores prior volume levels when playback stops.";
        }
    }

    public Brush BitstreamProxyBadgeBackground
    {
        get
        {
            if (!IsBitstreamProxyEnabled)
                return new SolidColorBrush(Color.FromRgb(38, 38, 43));
            if (IsBitstreamActive)
                return new SolidColorBrush(Color.FromRgb(6, 78, 59)); // Deep Emerald
            return new SolidColorBrush(Color.FromRgb(39, 39, 46));
        }
    }

    public Brush BitstreamProxyBadgeBorderBrush
    {
        get
        {
            if (!IsBitstreamProxyEnabled)
                return new SolidColorBrush(Color.FromRgb(56, 56, 64));
            if (IsBitstreamActive)
                return new SolidColorBrush(Color.FromRgb(16, 185, 129)); // Bright Emerald Border
            return new SolidColorBrush(Color.FromRgb(63, 63, 72));
        }
    }

    public Brush BitstreamProxyBadgeForeground
    {
        get
        {
            if (!IsBitstreamProxyEnabled)
                return new SolidColorBrush(Color.FromRgb(113, 113, 122));
            if (IsBitstreamActive)
                return new SolidColorBrush(Color.FromRgb(52, 211, 153)); // Bright Emerald Text
            return new SolidColorBrush(Color.FromRgb(161, 161, 170));
        }
    }

    public Brush BitstreamProxyCardBorderBrush =>
        (IsBitstreamProxyEnabled && IsBitstreamActive)
            ? new SolidColorBrush(Color.FromRgb(16, 185, 129))
            : new SolidColorBrush(Color.FromRgb(44, 44, 50));

    /// <summary>
    /// Safety Protection: The Windows Primary (or Target Primary) monitor can NEVER be guarded/excluded,
    /// preventing the user from accidentally moving all windows off their real monitor onto the phantom soundbar display.
    /// </summary>
    public bool CanEnablePhantomDisplayGuard =>
        SelectedSoundbar != null && !SelectedSoundbar.IsOsPrimary && !SelectedSoundbar.IsTargetPrimary;

    public string PhantomDisplayGuardToolTip
    {
        get
        {
            if (SelectedSoundbar == null)
                return "Select a soundbar display above.";
            if (SelectedSoundbar.IsOsPrimary || SelectedSoundbar.IsTargetPrimary)
                return "Safety Protection: Your primary monitor cannot be blocked by Phantom Display Guard.";
            return "Prevent windows and dialogs from getting lost on this phantom soundbar display.";
        }
    }

    public bool IsPhantomDisplayGuardEnabled
    {
        get => SelectedSoundbar != null && !SelectedSoundbar.IsOsPrimary && !SelectedSoundbar.IsTargetPrimary && SelectedSoundbar.IsExcluded;
        set
        {
            if (SelectedSoundbar == null) return;

            if (value && (SelectedSoundbar.IsOsPrimary || SelectedSoundbar.IsTargetPrimary))
            {
                MessageBox.Show(
                    "You cannot enable Phantom Display Guard on your primary monitor.\nPlease select your HDMI soundbar display in the dropdown above.",
                    "Primary Monitor Protected",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                OnPropertyChanged();
                return;
            }

            if (SelectedSoundbar.IsExcluded != value)
            {
                SetDisplayExcludedPreference(SelectedSoundbar, value);
                SelectedSoundbar.IsExcluded = value;
                if (value && !IsGuardActive)
                {
                    IsGuardActive = true;
                }
                SyncConfiguration();
                SaveSettings();
                OnPropertyChanged();
                if (value) SweepNow();
            }
        }
    }

    public bool IsAudioKeepAliveEnabled
    {
        get => SelectedSoundbar?.KeepAudioAlive ?? false;
        set
        {
            if (SelectedSoundbar != null && SelectedSoundbar.KeepAudioAlive != value)
            {
                SelectedSoundbar.KeepAudioAlive = value;
                OnDisplayAudioSettingChanged(SelectedSoundbar);
                OnPropertyChanged();
            }
        }
    }

    public bool IsCecConnected => _cecService?.IsConnected ?? false;
    public string CecPortName
    {
        get
        {
            if (_cecService == null) return "Not Found";
            if (_cecService.IsConnected && !string.IsNullOrEmpty(_cecService.AdapterPort))
                return _cecService.AdapterPort;
            return _cecService.IsConnecting ? "Scanning..." : "Not Found";
        }
    }
    public string SoundbarCecName => _cecService?.SoundbarName ?? "HDMI Soundbar";
    public string SoundbarVendor => (_cecService?.SoundbarVendor is { Length: > 0 } v && v != "Unknown") ? v : "";

    public int CecActualVolumePercent => _cecService?.VolumeController.ActualVolume ?? 0;
    public int CecRequestedVolumePercent => _cecService?.VolumeController.RequestedVolume ?? 0;
    public bool IsVolumeChasing => _cecService?.VolumeController.IsChasing ?? false;

    public string CecVolumeText
    {
        get
        {
            if (_cecService == null) return "Not Found";
            if (!_cecService.IsConnected)
                return _cecService.IsConnecting ? "Scanning..." : "Disconnected";

            var st = _cecService.AudioStatus;
            if (st.VolumePercent == 127) return "Vol: --";
            int actual = _cecService.VolumeController.ActualVolume;
            int requested = _cecService.VolumeController.RequestedVolume;
            bool chasing = _cecService.VolumeController.IsChasing;
            string muteSuffix = st.IsMuted ? " (Muted)" : "";

            if (chasing && Math.Abs(requested - actual) > 1)
            {
                return $"Vol: {actual}% → {requested}%{muteSuffix}";
            }
            return $"Vol: {actual}%{muteSuffix}";
        }
    }

    public Brush CecVolumeForeground =>
        IsCecConnected
            ? new SolidColorBrush(Color.FromRgb(52, 211, 153))   // Emerald Green (#34D399)
            : new SolidColorBrush(Color.FromRgb(251, 191, 36));  // Amber Warning (#FBBF24)

    public string PowerToggleButtonText
    {
        get
        {
            if (_cecService == null)
                return "Pulse-Eight USB-CEC Adapter Not Found";

            if (!_cecService.IsConnected)
            {
                return _cecService.IsConnecting
                    ? "Connecting to Pulse-Eight USB-CEC..."
                    : "Pulse-Eight USB-CEC Not Found — Waiting for USB...";
            }

            if (IsOperatingPower)
            {
                if (_cecService.PowerStatus == LibCec.CEC_POWER_STATUS_IN_TRANSITION_STANDBY_TO_ON)
                    return "Powering On...";
                if (_cecService.PowerStatus == LibCec.CEC_POWER_STATUS_IN_TRANSITION_ON_TO_STANDBY)
                    return "Entering Standby...";
                return "Please wait...";
            }

            return _cecService.PowerStatus switch
            {
                LibCec.CEC_POWER_STATUS_ON => "Turn Off",
                LibCec.CEC_POWER_STATUS_STANDBY => "Turn On",
                LibCec.CEC_POWER_STATUS_IN_TRANSITION_STANDBY_TO_ON => "Powering On...",
                LibCec.CEC_POWER_STATUS_IN_TRANSITION_ON_TO_STANDBY => "Entering Standby...",
                _ => "Turn On"
            };
        }
    }

    public bool CanTogglePower
    {
        get
        {
            if (_cecService == null || !_cecService.IsConnected || IsOperatingPower)
                return false;

            int pwr = _cecService.PowerStatus;
            if (pwr == LibCec.CEC_POWER_STATUS_IN_TRANSITION_STANDBY_TO_ON ||
                pwr == LibCec.CEC_POWER_STATUS_IN_TRANSITION_ON_TO_STANDBY)
                return false;

            return true;
        }
    }

    public Brush PowerToggleButtonBackground
    {
        get
        {
            if (!CanTogglePower)
                return new SolidColorBrush(Color.FromRgb(38, 38, 43));

            if (_cecService?.PowerStatus == LibCec.CEC_POWER_STATUS_ON)
                return new SolidColorBrush(Color.FromRgb(59, 46, 21));

            return new SolidColorBrush(Color.FromRgb(0, 120, 212));
        }
    }

    public Brush PowerToggleButtonBorderBrush
    {
        get
        {
            if (!CanTogglePower)
                return new SolidColorBrush(Color.FromRgb(63, 63, 70));

            if (_cecService?.PowerStatus == LibCec.CEC_POWER_STATUS_ON)
                return new SolidColorBrush(Color.FromRgb(102, 80, 34));

            return new SolidColorBrush(Color.FromRgb(26, 136, 224));
        }
    }

    public Brush PowerToggleButtonForeground
    {
        get
        {
            if (!CanTogglePower)
                return new SolidColorBrush(Color.FromRgb(161, 161, 170));

            if (_cecService?.PowerStatus == LibCec.CEC_POWER_STATUS_ON)
                return new SolidColorBrush(Color.FromRgb(251, 191, 36));

            return new SolidColorBrush(Colors.White);
        }
    }

    public bool IsPowerSyncEnabled
    {
        get => _settings.CecPowerSyncEnabled;
        set
        {
            if (_settings.CecPowerSyncEnabled != value)
            {
                _settings.CecPowerSyncEnabled = value;
                if (_cecService != null)
                {
                    _cecService.AutoPowerSyncEnabled = value;
                }
                SaveSettings();
                OnPropertyChanged();
            }
        }
    }

    public bool IsWakeOnStartupEnabled
    {
        get => _settings.CecWakeOnStartupEnabled;
        set
        {
            if (_settings.CecWakeOnStartupEnabled != value)
            {
                _settings.CecWakeOnStartupEnabled = value;
                if (_cecService != null)
                {
                    _cecService.WakeOnStartupEnabled = value;
                }
                SaveSettings();
                OnPropertyChanged();
            }
        }
    }

    private bool _isOperatingPower;
    public bool IsOperatingPower
    {
        get => _isOperatingPower;
        set
        {
            if (_isOperatingPower != value)
            {
                _isOperatingPower = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanTogglePower));
            }
        }
    }

    public bool IsUiActive
    {
        get => _cecService?.IsUiActive ?? true;
        set
        {
            if (_cecService != null)
            {
                _cecService.IsUiActive = value;
            }
        }
    }

    public bool CanControlVolume => IsCecConnected && _cecService?.PowerStatus == LibCec.CEC_POWER_STATUS_ON;

    private int _sliderVolumePercent;
    private bool _isUserDraggingSlider;
    private bool _isUpdatingSliderFromHardware;

    public int CecVolumeSliderValue
    {
        get => _sliderVolumePercent;
        set
        {
            if (_sliderVolumePercent != value)
            {
                _sliderVolumePercent = value;
                OnPropertyChanged();

                if (!_isUpdatingSliderFromHardware && _cecService != null && CanControlVolume)
                {
                    _cecService.VolumeController.RequestVolume(value);
                }
            }
        }
    }

    public void OnSliderDragStarted()
    {
        _isUserDraggingSlider = true;
        _cecService?.VolumeController.SetUserInteracting(true);
    }

    public Task OnSliderDragEndedAsync()
    {
        _isUserDraggingSlider = false;
        _cecService?.VolumeController.SetUserInteracting(false);
        if (_cecService != null && CanControlVolume)
        {
            _cecService.VolumeController.RequestVolume(_sliderVolumePercent);
        }
        return Task.CompletedTask;
    }

    public Task StepVolumeUpAsync()
    {
        if (_cecService != null && CanControlVolume)
        {
            _cecService.VolumeController.RequestStep(2);
            _isUpdatingSliderFromHardware = true;
            try
            {
                CecVolumeSliderValue = _cecService.VolumeController.RequestedVolume;
            }
            finally
            {
                _isUpdatingSliderFromHardware = false;
            }
        }
        return Task.CompletedTask;
    }

    public Task StepVolumeDownAsync()
    {
        if (_cecService != null && CanControlVolume)
        {
            _cecService.VolumeController.RequestStep(-2);
            _isUpdatingSliderFromHardware = true;
            try
            {
                CecVolumeSliderValue = _cecService.VolumeController.RequestedVolume;
            }
            finally
            {
                _isUpdatingSliderFromHardware = false;
            }
        }
        return Task.CompletedTask;
    }

    public void NotifyPowerButtonState()
    {
        OnPropertyChanged(nameof(IsOperatingPower));
        OnPropertyChanged(nameof(CanTogglePower));
        OnPropertyChanged(nameof(CanControlVolume));
        OnPropertyChanged(nameof(PowerToggleButtonText));
        OnPropertyChanged(nameof(PowerToggleButtonBackground));
        OnPropertyChanged(nameof(PowerToggleButtonBorderBrush));
        OnPropertyChanged(nameof(PowerToggleButtonForeground));
        OnPropertyChanged(nameof(CecVolumeText));
        OnPropertyChanged(nameof(CecVolumeForeground));
        OnPropertyChanged(nameof(CecActualVolumePercent));
        OnPropertyChanged(nameof(CecRequestedVolumePercent));
        OnPropertyChanged(nameof(IsVolumeChasing));

        if (!_isUserDraggingSlider && _cecService != null)
        {
            int targetVol = _cecService.VolumeController.RequestedVolume;
            if (targetVol >= 0 && targetVol <= 100)
            {
                _isUpdatingSliderFromHardware = true;
                try
                {
                    CecVolumeSliderValue = targetVol;
                }
                finally
                {
                    _isUpdatingSliderFromHardware = false;
                }
            }
        }
    }

    public async Task TogglePowerSoundbarAsync()
    {
        if (_cecService == null || !CanTogglePower) return;

        if (_cecService.PowerStatus == LibCec.CEC_POWER_STATUS_ON)
        {
            await StandbySoundbarAsync();
        }
        else
        {
            await PowerOnSoundbarAsync();
        }
    }

    public async Task PowerOnSoundbarAsync()
    {
        if (_cecService != null && !IsOperatingPower)
        {
            try
            {
                IsOperatingPower = true;
                NotifyPowerButtonState();
                await _cecService.PowerOnSoundbarAsync();
            }
            finally
            {
                IsOperatingPower = false;
                NotifyPowerButtonState();
            }
        }
    }

    public async Task StandbySoundbarAsync()
    {
        if (_cecService != null && !IsOperatingPower)
        {
            try
            {
                IsOperatingPower = true;
                NotifyPowerButtonState();
                await _cecService.StandbySoundbarAsync();
            }
            finally
            {
                IsOperatingPower = false;
                NotifyPowerButtonState();
            }
        }
    }

    public void LoadDisplays()
    {
        if (_isLoadingDisplays) return;

        bool shouldSweepAfterLoad = false;
        _isLoadingDisplays = true;
        try
        {
            var monitors = DisplayService.GetConnectedMonitors();

            foreach (var m in monitors)
            {
                // Restore saved settings — NEVER allow the currently active OS Primary monitor to be excluded
                // (e.g. if the main DisplayPort monitor is asleep and the soundbar is temporarily the sole active screen).
                if (!m.IsOsPrimary && MatchesSavedIdentifiers(m, _settings.ExcludedIdentifiers, monitors))
                {
                    m.IsExcluded = true;
                }

                if (m.HasAudioEndpoint)
                {
                    bool isDisabled = MatchesSavedIdentifiers(m, _settings.DisabledAudioKeepAliveMonitors, monitors) ||
                                      (!string.IsNullOrEmpty(m.AudioEndpointId) && _settings.DisabledAudioKeepAliveMonitors.Contains(m.AudioEndpointId));
                    m.KeepAudioAlive = !isDisabled;
                }
            }

            Displays.Clear();
            foreach (var m in monitors)
            {
                Displays.Add(m);
            }

            EnsureValidTargetPrimary(monitors);

            // Subscribe PropertyChanged AFTER initial flags are finalized so initialization never triggers settings mutations
            foreach (var m in monitors)
            {
                var captured = m;
                captured.PropertyChanged += (s, e) =>
                {
                    if (_isLoadingDisplays) return;

                    if (e.PropertyName is nameof(DisplayInfo.IsExcluded) or nameof(DisplayInfo.IsTargetPrimary))
                    {
                        OnDisplaySettingChanged(captured, e.PropertyName);
                    }
                    else if (e.PropertyName == nameof(DisplayInfo.KeepAudioAlive))
                    {
                        OnDisplayAudioSettingChanged(captured);
                    }
                };
            }

            // Auto-select soundbar: match saved setting (preferring non-primary), or non-primary display with audio endpoint, or first non-primary
            DisplayInfo? savedMatch = null;
            if (!string.IsNullOrEmpty(_settings.SelectedSoundbarIdentifier))
            {
                var singleSavedList = new[] { _settings.SelectedSoundbarIdentifier };
                savedMatch = Displays.FirstOrDefault(d => !d.IsOsPrimary && MatchesSavedIdentifiers(d, singleSavedList, monitors))
                          ?? Displays.FirstOrDefault(d => MatchesSavedIdentifiers(d, singleSavedList, monitors));
            }

            SelectedSoundbar = savedMatch
                               ?? Displays.FirstOrDefault(d => !d.IsOsPrimary && d.HasAudioEndpoint)
                               ?? Displays.FirstOrDefault(d => !d.IsOsPrimary)
                               ?? Displays.FirstOrDefault();

            SyncConfiguration();
            UpdateAudioKeepAliveTargets();
            UpdateBitstreamProxyTarget();

            string signature = string.Join(" | ", Displays.Select(d =>
                $"{d.DisplayTitle}[{d.DeviceName},Id={d.HardwareId},OsPri={d.IsOsPrimary},TgtPri={d.IsTargetPrimary},Excl={d.IsExcluded},Audio={d.HasAudioEndpoint}]"));
            if (signature != _lastLoggedTopologySignature)
            {
                _lastLoggedTopologySignature = signature;
                LogService.LogInfo($"Displays: Topology updated -> {signature}");
            }

            shouldSweepAfterLoad = IsGuardActive && Displays.Any(d => d.IsExcluded && !d.IsOsPrimary && !d.IsTargetPrimary);
        }
        finally
        {
            _isLoadingDisplays = false;
        }

        // Always force UI bindings to re-evaluate after display re-enumeration
        OnPropertyChanged(nameof(SelectedSoundbar));
        OnPropertyChanged(nameof(IsPhantomDisplayGuardEnabled));
        OnPropertyChanged(nameof(CanEnablePhantomDisplayGuard));
        OnPropertyChanged(nameof(PhantomDisplayGuardToolTip));
        OnPropertyChanged(nameof(IsAudioKeepAliveEnabled));

        if (shouldSweepAfterLoad)
        {
            SweepNow();
        }
    }

    private static bool MatchesSavedIdentifiers(DisplayInfo display, IEnumerable<string> savedIdentifiers, IReadOnlyList<DisplayInfo> connectedMonitors)
    {
        string modelPrefix = display.HardwareModelPrefix;
        bool isUniqueModelPrefix = !string.IsNullOrEmpty(modelPrefix) &&
                                   connectedMonitors.Count(m => string.Equals(m.HardwareModelPrefix, modelPrefix, StringComparison.OrdinalIgnoreCase)) == 1;

        foreach (var saved in savedIdentifiers)
        {
            if (string.IsNullOrWhiteSpace(saved))
                continue;

            if (!string.IsNullOrEmpty(display.HardwareId) &&
                string.Equals(display.HardwareId, saved, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (display.HasSpecificFriendlyName &&
                string.Equals(display.FriendlyName, saved, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Fallback: match MONITOR\<VendorModel> prefix across GPU driver upgrades (where \0002 increments to \0003)
            if (isUniqueModelPrefix)
            {
                string savedPrefix = DisplayInfo.ExtractMonitorModelPrefix(saved);
                if (!string.IsNullOrEmpty(savedPrefix) &&
                    string.Equals(modelPrefix, savedPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void UpdateBitstreamProxyTarget()
    {
        if (_bitstreamProxyService == null) return;

        string? endpointId = SelectedSoundbar?.AudioEndpointId;
        if (string.IsNullOrEmpty(endpointId))
        {
            endpointId = Displays.FirstOrDefault(d => !d.IsOsPrimary && d.HasAudioEndpoint && !string.IsNullOrEmpty(d.AudioEndpointId))?.AudioEndpointId
                      ?? Displays.FirstOrDefault(d => d.HasAudioEndpoint && !string.IsNullOrEmpty(d.AudioEndpointId))?.AudioEndpointId;
        }

        _bitstreamProxyService.SetTargetEndpoint(endpointId);
    }

    private void EnsureValidTargetPrimary(IReadOnlyList<DisplayInfo> monitors)
    {
        // OS Primary monitor can never be excluded
        foreach (var d in Displays.Where(d => d.IsOsPrimary))
        {
            d.IsExcluded = false;
        }

        // Determine the single valid Target Primary monitor:
        // 1. Prefer the active OS Primary monitor (never match by volatile \\.\DISPLAYx DeviceName!)
        // 2. Fallback to a saved TargetPrimaryHardwareId ONLY if it is connected, not excluded, and not a saved excluded soundbar
        // 3. Fallback to any non-excluded monitor
        DisplayInfo? target = Displays.FirstOrDefault(d => d.IsOsPrimary && !d.IsExcluded);

        if (target == null && !string.IsNullOrEmpty(_settings.TargetPrimaryHardwareId))
        {
            target = Displays.FirstOrDefault(d =>
                !d.IsExcluded &&
                string.Equals(d.HardwareId, _settings.TargetPrimaryHardwareId, StringComparison.OrdinalIgnoreCase) &&
                !MatchesSavedIdentifiers(d, _settings.ExcludedIdentifiers, monitors));
        }

        target ??= Displays.FirstOrDefault(d => !d.IsExcluded);

        // Enforce strictly at most ONE monitor with IsTargetPrimary == true
        foreach (var d in Displays)
        {
            d.IsTargetPrimary = (target != null && ReferenceEquals(d, target));
        }

        // Clear legacy volatile DeviceName or any accidentally-persisted soundbar TargetPrimaryHardwareId
        if (_settings.TargetPrimaryDeviceName != null ||
            (!string.IsNullOrEmpty(_settings.TargetPrimaryHardwareId) &&
             _settings.ExcludedIdentifiers.Contains(_settings.TargetPrimaryHardwareId)))
        {
            _settings.TargetPrimaryDeviceName = null;
            _settings.TargetPrimaryHardwareId = (target != null && !MatchesSavedIdentifiers(target, _settings.ExcludedIdentifiers, monitors))
                ? target.HardwareId
                : null;
            SaveSettings();
        }
    }

    private void OnDisplaySettingChanged(DisplayInfo display, string propertyName)
    {
        if (_isLoadingDisplays) return;

        if (propertyName == nameof(DisplayInfo.IsExcluded))
        {
            if (display.IsExcluded && (display.IsTargetPrimary || display.IsOsPrimary))
            {
                // Refuse to exclude primary display
                display.IsExcluded = false;
                return;
            }

            SetDisplayExcludedPreference(display, display.IsExcluded);
        }

        SyncConfiguration();
        SaveSettings();
        OnPropertyChanged(nameof(IsPhantomDisplayGuardEnabled));
        OnPropertyChanged(nameof(CanEnablePhantomDisplayGuard));
    }

    private void SetDisplayExcludedPreference(DisplayInfo display, bool isExcluded)
    {
        string modelPrefix = display.HardwareModelPrefix;

        if (!isExcluded)
        {
            _settings.ExcludedIdentifiers.RemoveAll(saved =>
                (!string.IsNullOrEmpty(display.HardwareId) && string.Equals(saved, display.HardwareId, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(display.FriendlyName) && string.Equals(saved, display.FriendlyName, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(display.DeviceName) && string.Equals(saved, display.DeviceName, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(modelPrefix) && string.Equals(DisplayInfo.ExtractMonitorModelPrefix(saved), modelPrefix, StringComparison.OrdinalIgnoreCase)));
        }
        else
        {
            if (!string.IsNullOrEmpty(display.HardwareId) &&
                !_settings.ExcludedIdentifiers.Any(s => string.Equals(s, display.HardwareId, StringComparison.OrdinalIgnoreCase)))
            {
                _settings.ExcludedIdentifiers.Add(display.HardwareId);
            }

            if (display.HasSpecificFriendlyName &&
                !_settings.ExcludedIdentifiers.Any(s => string.Equals(s, display.FriendlyName, StringComparison.OrdinalIgnoreCase)))
            {
                _settings.ExcludedIdentifiers.Add(display.FriendlyName);
            }
        }
    }

    private void OnDisplayAudioSettingChanged(DisplayInfo display)
    {
        if (!display.KeepAudioAlive)
        {
            if (!string.IsNullOrEmpty(display.HardwareId) && !_settings.DisabledAudioKeepAliveMonitors.Contains(display.HardwareId))
                _settings.DisabledAudioKeepAliveMonitors.Add(display.HardwareId);
            if (!string.IsNullOrEmpty(display.FriendlyName) && !_settings.DisabledAudioKeepAliveMonitors.Contains(display.FriendlyName))
                _settings.DisabledAudioKeepAliveMonitors.Add(display.FriendlyName);
            if (!string.IsNullOrEmpty(display.AudioEndpointId) && !_settings.DisabledAudioKeepAliveMonitors.Contains(display.AudioEndpointId))
                _settings.DisabledAudioKeepAliveMonitors.Add(display.AudioEndpointId);
        }
        else
        {
            if (!string.IsNullOrEmpty(display.HardwareId))
                _settings.DisabledAudioKeepAliveMonitors.Remove(display.HardwareId);
            if (!string.IsNullOrEmpty(display.FriendlyName))
                _settings.DisabledAudioKeepAliveMonitors.Remove(display.FriendlyName);
            if (!string.IsNullOrEmpty(display.AudioEndpointId))
                _settings.DisabledAudioKeepAliveMonitors.Remove(display.AudioEndpointId);
        }

        SaveSettings();
        UpdateAudioKeepAliveTargets();
    }

    public void UpdateAudioKeepAliveTargets()
    {
        if (_audioService != null)
        {
            var activeEndpointIds = Displays
                .Where(d => d.HasAudioEndpoint && d.KeepAudioAlive && !string.IsNullOrEmpty(d.AudioEndpointId))
                .Select(d => d.AudioEndpointId!)
                .ToList();
            _audioService.SetTargetEndpoints(activeEndpointIds);
        }
    }

    public void SweepNow()
    {
        _engine.SweepAllWindows();
    }

    private void SyncConfiguration()
    {
        _engine.UpdateConfiguration(Displays.ToList(), IsGuardActive, _settings.SweepIntervalMs);
    }

    private void SaveSettings()
    {
        ConfigService.Save(_settings);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        SystemEvents.DisplaySettingsChanged -= OnSystemDisplaySettingsChanged;
        SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged;

        if (_cecService != null)
        {
            _cecService.StateChanged -= OnCecStateChanged;
        }

        if (_bitstreamProxyService != null)
        {
            _bitstreamProxyService.StateChanged -= OnBitstreamProxyStateChanged;
        }

        try
        {
            _backgroundCts?.Cancel();
            _backgroundCts?.Dispose();
            _backgroundCts = null;
        }
        catch { }

        lock (_displayRefreshLock)
        {
            try
            {
                _displayRefreshCts?.Cancel();
                _displayRefreshCts?.Dispose();
                _displayRefreshCts = null;
            }
            catch { }
        }
    }
}
