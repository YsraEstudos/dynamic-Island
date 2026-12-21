using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Island.Core.Abstractions;
using Island.Core.Configuration;
using Island.Core.Pomodoro;
using Island.App.Localization;
using Island.Windows.Display;

namespace Island.App.ViewModels;

/// <summary>
/// Backs the Settings window. Every change produces a new immutable <see cref="IslandSettings"/>
/// and is pushed immediately through the apply callback (live preview, no debounce).
/// </summary>
public sealed class SettingsViewModel : ObservableObject
{
    private const int CompactWidthMin = 80, CompactWidthMax = 240;
    private const int CompactHeightMin = 28, CompactHeightMax = 60;
    private const int TopMarginMin = 0, TopMarginMax = 80;
    private const double VolumeSecondsMin = 0.5, VolumeSecondsMax = 6;
    private const double MediaSecondsMin = 1, MediaSecondsMax = 10;

    private readonly Action<IslandSettings> _apply;
    private readonly Func<IslandSettings> _getCurrent;
    private readonly IReadOnlyList<MonitorInfo>? _monitors;
    private IslandSettings _current;

    private int _selectedMonitorIndex;
    private string _monitorWarning = string.Empty;
    private int _compactWidth;
    private int _compactHeight;
    private int _topMargin;
    private double _volumeDisplaySeconds;
    private double _mediaPreviewSeconds;
    private bool _hideInFullscreen;
    private bool _reduceAnimations;
    private bool _startWithWindows;
    private bool _showVolume;
    private bool _showMedia;
    private bool _quickNotesHotkeyEnabled;
    private bool _phoneBlockEnabled;
    private bool _idleModeEnabled;
    private string _weatherCity = string.Empty;
    private string _phoneFcmToken = string.Empty;
    private string _phoneStatus = string.Empty;
    private bool _sendingPhoneTest;
    private bool _pomodoroSoundEnabled;
    private PomodoroSoundKind _pomodoroFocusSound;
    private PomodoroSoundKind _pomodoroBreakSound;
    private readonly Func<PomodoroSoundKind, bool>? _previewPomodoroSound;
    private string _soundPreviewStatus = string.Empty;

    private readonly Func<TimeSpan, string, Task<PhoneBlockOutcome>>? _sendPhoneBlock;
    private readonly Func<Task<string>>? _checkForUpdates;
    private readonly Func<bool>? _securityLocked;
    private readonly Func<bool>? _confirmSecurityChange;
    private string _updateStatus = string.Empty;
    private bool _checkingForUpdates;

    public SettingsViewModel(
        IslandSettings initial,
        IReadOnlyList<string> monitorNames,
        Action<IslandSettings> apply,
        Func<TimeSpan, string, Task<PhoneBlockOutcome>>? sendPhoneBlock = null,
        Func<Task<string>>? checkForUpdates = null,
        Func<IslandSettings>? getCurrent = null,
        Func<PomodoroSoundKind, bool>? previewPomodoroSound = null,
        Func<bool>? securityLocked = null,
        Func<bool>? confirmSecurityChange = null,
        IReadOnlyList<MonitorInfo>? monitors = null)
    {
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentNullException.ThrowIfNull(monitorNames);
        ArgumentNullException.ThrowIfNull(apply);

        _monitors = monitors is { Count: > 0 } ? monitors : null;
        MonitorNames = _monitors is not null ? MonitorDisplay.FormatNames(_monitors) : monitorNames;
        _apply = apply;
        _sendPhoneBlock = sendPhoneBlock;
        _checkForUpdates = checkForUpdates;
        _previewPomodoroSound = previewPomodoroSound;
        _securityLocked = securityLocked;
        _confirmSecurityChange = confirmSecurityChange;
        ResetToDefaultsCommand = new RelayCommand(ResetToDefaults);

        // Construction does not push to apply: the store already holds `initial`. The one exception is
        // resolving/migrating the monitored identity (device path) when monitor metadata is supplied.
        IslandSettings normalized = Normalize(initial);
        _current = normalized;
        _getCurrent = getCurrent ?? (() => _current);
        PreviewPomodoroFocusSoundCommand = new RelayCommand(() => PreviewSound(_getCurrent().PomodoroFocusSound), () => _previewPomodoroSound is not null);
        PreviewPomodoroBreakSoundCommand = new RelayCommand(() => PreviewSound(_getCurrent().PomodoroBreakSound), () => _previewPomodoroSound is not null);
        if (_monitors is not null)
        {
            IslandSettings resolved = ResolveMonitorIdentity(normalized, out bool fellBack);
            _current = resolved;
            if (fellBack) MonitorWarning = MissingMonitorWarning;
            if (!resolved.Equals(normalized)) _apply(_current);
        }
        LoadFrom(_current);
    }

    /// <summary>The last settings produced by this view model.</summary>
    public IslandSettings Current => _current;

    /// <summary>
    /// Display names for the monitor picker; the selected index maps to <see cref="IslandSettings.MonitorIndex"/>
    /// and <see cref="IslandSettings.MonitorDevicePath"/>.
    /// </summary>
    public IReadOnlyList<string> MonitorNames { get; }

    private const string MissingMonitorWarning = AppStrings.SettingsMonitorMissingWarning;

    /// <summary>Non-empty when the saved monitor is no longer attached and the primary display is being used instead.</summary>
    public string MonitorWarning
    {
        get => _monitorWarning;
        private set
        {
            if (SetProperty(ref _monitorWarning, value)) OnPropertyChanged(nameof(HasMonitorWarning));
        }
    }

    public bool HasMonitorWarning => _monitorWarning.Length > 0;

    public IRelayCommand ResetToDefaultsCommand { get; }

    public IReadOnlyList<PomodoroSoundOption> PomodoroSounds { get; } =
    [
        new(PomodoroSoundKind.SoftBell, "Sino suave"),
        new(PomodoroSoundKind.Piano, "Piano"),
        new(PomodoroSoundKind.Digital, "Digital"),
        new(PomodoroSoundKind.Coffee, "Café"),
    ];
    public IRelayCommand PreviewPomodoroFocusSoundCommand { get; }
    public IRelayCommand PreviewPomodoroBreakSoundCommand { get; }

    public string SoundPreviewStatus
    {
        get => _soundPreviewStatus;
        private set => SetProperty(ref _soundPreviewStatus, value);
    }

    public bool PomodoroSoundEnabled
    {
        get => _pomodoroSoundEnabled;
        set { if (SetProperty(ref _pomodoroSoundEnabled, value)) Commit(s => s with { PomodoroSound = value }); }
    }

    public PomodoroSoundKind PomodoroFocusSound
    {
        get => _pomodoroFocusSound;
        set
        {
            if (!Enum.IsDefined(value)) return;
            if (SetProperty(ref _pomodoroFocusSound, value)) Commit(s => s with { PomodoroFocusSound = value });
        }
    }

    public PomodoroSoundKind PomodoroBreakSound
    {
        get => _pomodoroBreakSound;
        set
        {
            if (!Enum.IsDefined(value)) return;
            if (SetProperty(ref _pomodoroBreakSound, value)) Commit(s => s with { PomodoroBreakSound = value });
        }
    }

    private void PreviewSound(PomodoroSoundKind kind)
    {
        // An explicit preview works even when automatic alerts are muted, without changing that preference.
        SoundPreviewStatus = _previewPomodoroSound?.Invoke(kind) == true
            ? "Reproduzindo amostra."
            : "Não foi possível tocar o som. Confira a saída de áudio.";
    }

    public int SelectedMonitorIndex
    {
        get => _selectedMonitorIndex;
        set
        {
            // Ignore out-of-range values, e.g. the -1 a ComboBox reports while its items are rebuilt.
            if (!IsValidMonitor(value))
            {
                return;
            }

            if (SetProperty(ref _selectedMonitorIndex, value))
            {
                string devicePath = _monitors is not null && (uint)value < (uint)_monitors.Count
                    ? (_monitors[value].DevicePath ?? string.Empty)
                    : string.Empty;
                MonitorWarning = string.Empty;
                // Picking a monitor means "the island lives there": drop any custom spot/dock saved elsewhere,
                // otherwise the choice would have no effect while a custom position exists.
                Commit(s => s with { MonitorIndex = value, MonitorDevicePath = devicePath, UseCustomPosition = false, Dock = DockEdge.None });
            }
        }
    }

    public int CompactWidth
    {
        get => _compactWidth;
        set
        {
            int next = Math.Clamp(value, CompactWidthMin, CompactWidthMax);
            if (SetProperty(ref _compactWidth, next))
            {
                Commit(s => s with { CompactWidth = next });
            }
        }
    }

    public int CompactHeight
    {
        get => _compactHeight;
        set
        {
            int next = Math.Clamp(value, CompactHeightMin, CompactHeightMax);
            if (SetProperty(ref _compactHeight, next))
            {
                Commit(s => s with { CompactHeight = next });
            }
        }
    }

    public int TopMargin
    {
        get => _topMargin;
        set
        {
            int next = Math.Clamp(value, TopMarginMin, TopMarginMax);
            if (SetProperty(ref _topMargin, next))
            {
                Commit(s => s with { TopMargin = next });
            }
        }
    }

    public double VolumeDisplaySeconds
    {
        get => _volumeDisplaySeconds;
        set
        {
            double next = SnapSeconds(value, VolumeSecondsMin, VolumeSecondsMax);
            if (SetProperty(ref _volumeDisplaySeconds, next))
            {
                Commit(s => s with { VolumeDisplaySeconds = next });
            }
        }
    }

    public double MediaPreviewSeconds
    {
        get => _mediaPreviewSeconds;
        set
        {
            double next = SnapSeconds(value, MediaSecondsMin, MediaSecondsMax);
            if (SetProperty(ref _mediaPreviewSeconds, next))
            {
                Commit(s => s with { MediaPreviewSeconds = next });
            }
        }
    }

    public bool HideInFullscreen
    {
        get => _hideInFullscreen;
        set
        {
            if (SetProperty(ref _hideInFullscreen, value))
            {
                Commit(s => s with { HideInFullscreen = value });
            }
        }
    }

    public bool ReduceAnimations
    {
        get => _reduceAnimations;
        set
        {
            if (SetProperty(ref _reduceAnimations, value))
            {
                Commit(s => s with { ReduceAnimations = value });
            }
        }
    }

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set
        {
            if (SetProperty(ref _startWithWindows, value))
            {
                Commit(s => s with { StartWithWindows = value });
            }
        }
    }

    public bool ShowVolume
    {
        get => _showVolume;
        set
        {
            if (SetProperty(ref _showVolume, value))
            {
                Commit(s => s with { ShowVolume = value });
            }
        }
    }

    public bool ShowMedia
    {
        get => _showMedia;
        set
        {
            if (SetProperty(ref _showMedia, value))
            {
                Commit(s => s with { ShowMedia = value });
            }
        }
    }

    public bool QuickNotesHotkeyEnabled
    {
        get => _quickNotesHotkeyEnabled;
        set
        {
            if (SetProperty(ref _quickNotesHotkeyEnabled, value))
            {
                Commit(s => s with { QuickNotesHotkeyEnabled = value });
            }
        }
    }

    public bool IdleModeEnabled
    {
        get => _idleModeEnabled;
        set
        {
            if (SetProperty(ref _idleModeEnabled, value))
            {
                Commit(s => s with { IdleModeEnabled = value });
            }
        }
    }

    /// <summary>City for the weather; empty uses the approximate location. The window commits it on focus loss, so typing does not read the weather per key.</summary>
    public string WeatherCity
    {
        get => _weatherCity;
        set
        {
            string next = (value ?? string.Empty).Trim();
            if (SetProperty(ref _weatherCity, next))
            {
                Commit(s => s with { WeatherCity = next });
            }
        }
    }

    /// <summary>True while a security setting may be edited: no Angry session is protecting it.</summary>
    public bool SecuritySettingsEditable => !(_securityLocked?.Invoke() ?? false);

    public bool PhoneBlockEnabled
    {
        get => _phoneBlockEnabled;
        set
        {
            if (value == _phoneBlockEnabled) return;
            if (_securityLocked?.Invoke() == true)
            {
                // The phone link is a protection, not a preference: during an Angry session it cannot be turned off.
                RejectSecurityChange("As configurações de segurança ficam travadas durante o foco.");
                return;
            }
            if (!value && _confirmSecurityChange is not null && !_confirmSecurityChange())
            {
                RejectSecurityChange("Desligar o bloqueio do celular exige a confirmação por frase.");
                return;
            }
            if (SetProperty(ref _phoneBlockEnabled, value))
            {
                Commit(s => s with { PhoneBlockEnabled = value });
            }
        }
    }

    public string PhoneFcmToken
    {
        get => _phoneFcmToken;
        set
        {
            string next = (value ?? string.Empty).Trim();
            if (next == _phoneFcmToken) return;
            if (_securityLocked?.Invoke() == true)
            {
                RejectSecurityChange("As configurações de segurança ficam travadas durante o foco.");
                return;
            }
            if (SetProperty(ref _phoneFcmToken, next))
            {
                Commit(s => s with { PhoneFcmToken = next });
                OnPropertyChanged(nameof(CanSendPhoneTest));
            }
        }
    }

    /// <summary>Re-reads the security lock (Angry session started or ended) and refreshes the phone controls.</summary>
    public void NotifySecurityStateChanged()
    {
        OnPropertyChanged(nameof(SecuritySettingsEditable));
        OnPropertyChanged(nameof(PhoneBlockEnabled));
        OnPropertyChanged(nameof(PhoneFcmToken));
    }

    // The two-way binding already wrote the new value into the control; announcing the property makes WPF read the
    // unchanged value back, so the control returns to the protected state.
    private void RejectSecurityChange(string message)
    {
        OnPropertyChanged(nameof(PhoneBlockEnabled));
        OnPropertyChanged(nameof(PhoneFcmToken));
        PhoneStatus = message;
    }

    /// <summary>Result of the last test, shown under the token. Empty until a test is sent.</summary>
    public string PhoneStatus
    {
        get => _phoneStatus;
        private set => SetProperty(ref _phoneStatus, value);
    }

    public bool CanSendPhoneTest => !_sendingPhoneTest && _sendPhoneBlock is not null && _phoneFcmToken.Length > 0;

    /// <summary>Blocks the phone for one minute. The window asks for confirmation before calling this.</summary>
    public async Task SendPhoneTestAsync()
    {
        if (!CanSendPhoneTest) return;

        _sendingPhoneTest = true;
        OnPropertyChanged(nameof(CanSendPhoneTest));
        PhoneStatus = "Enviando…";
        try
        {
            PhoneBlockOutcome outcome = await _sendPhoneBlock!(TimeSpan.FromMinutes(1), _phoneFcmToken);
            PhoneStatus = outcome.Delivered ? $"Teste enviado. {outcome.Detail}" : outcome.Detail;
        }
        finally
        {
            _sendingPhoneTest = false;
            OnPropertyChanged(nameof(CanSendPhoneTest));
        }
    }

    /// <summary>Result of the last update check, shown under the button. Empty until a check is made.</summary>
    public string UpdateStatus
    {
        get => _updateStatus;
        private set => SetProperty(ref _updateStatus, value);
    }

    public bool CanCheckForUpdates => !_checkingForUpdates && _checkForUpdates is not null;

    /// <summary>Asks for the latest release; the status line says whether there is one.</summary>
    public async Task CheckForUpdatesAsync()
    {
        if (!CanCheckForUpdates) return;

        _checkingForUpdates = true;
        OnPropertyChanged(nameof(CanCheckForUpdates));
        UpdateStatus = "Verificando…";
        try
        {
            UpdateStatus = await _checkForUpdates!();
        }
        finally
        {
            _checkingForUpdates = false;
            OnPropertyChanged(nameof(CanCheckForUpdates));
        }
    }

    private void Commit(Func<IslandSettings, IslandSettings> change)
    {
        // Resolve the saved identity against the live monitors so a migrated device path is persisted with the change.
        IslandSettings current = _monitors is not null ? ResolveMonitorIdentity(_getCurrent(), out _) : _getCurrent();
        _current = change(current);
        _apply(_current);
    }

    private IslandSettings ResolveMonitorIdentity(IslandSettings settings, out bool fellBack)
    {
        fellBack = false;
        if (_monitors is null) return settings;

        MonitorResolution resolution = IslandPlacement.ResolveMonitor(_monitors, settings);
        fellBack = resolution.FellBackToPrimary;
        return settings with
        {
            MonitorIndex = resolution.Monitor.Index,
            MonitorDevicePath = resolution.Monitor.DevicePath ?? string.Empty,
        };
    }

    private void ResetToDefaults()
    {
        // One apply call for the whole reset, not one per property. The phone link is a credential/protection, not a
        // preference: neither the token nor the enabled flag is reset (PC-02: "Reset to defaults" must not weaken it).
        var defaults = new IslandSettings();
        IslandSettings current = _getCurrent();
        _current = Normalize(current with
        {
            MonitorIndex = defaults.MonitorIndex,
            MonitorDevicePath = defaults.MonitorDevicePath,
            CompactWidth = defaults.CompactWidth,
            CompactHeight = defaults.CompactHeight,
            TopMargin = defaults.TopMargin,
            VolumeDisplaySeconds = defaults.VolumeDisplaySeconds,
            MediaPreviewSeconds = defaults.MediaPreviewSeconds,
            HideInFullscreen = defaults.HideInFullscreen,
            ReduceAnimations = defaults.ReduceAnimations,
            StartWithWindows = defaults.StartWithWindows,
            ShowVolume = defaults.ShowVolume,
            ShowMedia = defaults.ShowMedia,
            PhoneBlockEnabled = current.PhoneBlockEnabled,
            QuickNotesHotkeyEnabled = defaults.QuickNotesHotkeyEnabled,
            IdleModeEnabled = defaults.IdleModeEnabled,
            WeatherCity = defaults.WeatherCity,
            PomodoroSound = defaults.PomodoroSound,
            PomodoroFocusSound = defaults.PomodoroFocusSound,
            PomodoroBreakSound = defaults.PomodoroBreakSound,
        });
        if (_monitors is not null)
        {
            _current = ResolveMonitorIdentity(_current, out bool fellBack);
            MonitorWarning = fellBack ? MissingMonitorWarning : string.Empty;
        }
        else
        {
            MonitorWarning = string.Empty;
        }
        LoadFrom(_current);
        _apply(_current);
    }

    /// <summary>Pushes values into the backing fields and notifies the UI without calling apply.</summary>
    private void LoadFrom(IslandSettings s)
    {
        SetProperty(ref _selectedMonitorIndex, s.MonitorIndex, nameof(SelectedMonitorIndex));
        SetProperty(ref _compactWidth, s.CompactWidth, nameof(CompactWidth));
        SetProperty(ref _compactHeight, s.CompactHeight, nameof(CompactHeight));
        SetProperty(ref _topMargin, s.TopMargin, nameof(TopMargin));
        SetProperty(ref _volumeDisplaySeconds, s.VolumeDisplaySeconds, nameof(VolumeDisplaySeconds));
        SetProperty(ref _mediaPreviewSeconds, s.MediaPreviewSeconds, nameof(MediaPreviewSeconds));
        SetProperty(ref _hideInFullscreen, s.HideInFullscreen, nameof(HideInFullscreen));
        SetProperty(ref _reduceAnimations, s.ReduceAnimations, nameof(ReduceAnimations));
        SetProperty(ref _startWithWindows, s.StartWithWindows, nameof(StartWithWindows));
        SetProperty(ref _showVolume, s.ShowVolume, nameof(ShowVolume));
        SetProperty(ref _showMedia, s.ShowMedia, nameof(ShowMedia));
        SetProperty(ref _pomodoroSoundEnabled, s.PomodoroSound, nameof(PomodoroSoundEnabled));
        SetProperty(ref _pomodoroFocusSound, s.PomodoroFocusSound, nameof(PomodoroFocusSound));
        SetProperty(ref _pomodoroBreakSound, s.PomodoroBreakSound, nameof(PomodoroBreakSound));
        SetProperty(ref _quickNotesHotkeyEnabled, s.QuickNotesHotkeyEnabled, nameof(QuickNotesHotkeyEnabled));
        SetProperty(ref _idleModeEnabled, s.IdleModeEnabled, nameof(IdleModeEnabled));
        SetProperty(ref _weatherCity, s.WeatherCity ?? string.Empty, nameof(WeatherCity));
        SetProperty(ref _phoneBlockEnabled, s.PhoneBlockEnabled, nameof(PhoneBlockEnabled));
        SetProperty(ref _phoneFcmToken, s.PhoneFcmToken ?? string.Empty, nameof(PhoneFcmToken));
        OnPropertyChanged(nameof(CanSendPhoneTest));
    }

    /// <summary>Clamps every numeric field to its allowed range. Unknown monitors fall back to the primary (0), as the overlay does.</summary>
    private IslandSettings Normalize(IslandSettings s) => s with
    {
        MonitorIndex = IsValidMonitor(s.MonitorIndex) ? s.MonitorIndex : 0,
        MonitorDevicePath = (s.MonitorDevicePath ?? string.Empty).Trim(),
        CompactWidth = Math.Clamp(s.CompactWidth, CompactWidthMin, CompactWidthMax),
        CompactHeight = Math.Clamp(s.CompactHeight, CompactHeightMin, CompactHeightMax),
        TopMargin = Math.Clamp(s.TopMargin, TopMarginMin, TopMarginMax),
        VolumeDisplaySeconds = SnapSeconds(s.VolumeDisplaySeconds, VolumeSecondsMin, VolumeSecondsMax),
        MediaPreviewSeconds = SnapSeconds(s.MediaPreviewSeconds, MediaSecondsMin, MediaSecondsMax),
        WeatherCity = (s.WeatherCity ?? string.Empty).Trim(),
        PomodoroFocusSound = PomodoroSoundSelection.Normalize(s.PomodoroFocusSound, PomodoroSoundKind.SoftBell),
        PomodoroBreakSound = PomodoroSoundSelection.Normalize(s.PomodoroBreakSound, PomodoroSoundKind.Coffee),
    };

    private bool IsValidMonitor(int index) => index >= 0 && index < Math.Max(1, MonitorNames.Count);

    private static double SnapSeconds(double value, double min, double max) =>
        Math.Round(Math.Clamp(value, min, max), 1, MidpointRounding.AwayFromZero);
}

public sealed record PomodoroSoundOption(PomodoroSoundKind Value, string Label);
