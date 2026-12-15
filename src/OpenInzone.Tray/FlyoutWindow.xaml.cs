// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 penguinwokrs

using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using OpenInzone.Control;
using OpenInzone.Ipc;
using OpenInzone.Tray.Native;
using OpenInzone.Resources;

namespace OpenInzone.Tray;

public partial class FlyoutWindow : Window
{
    private const string AmbientModeSettingId = "ambient-mode";
    private const string SidetoneSettingId = "sidetone";
    private const int AmbientModeOff = 0;
    private const int AmbientModeNoiseCancelling = 1;
    private const int AmbientModeAmbientSound = 2;
    private const string MicRnnoiseConfigPath = @"C:\Program Files\EqualizerAPO\config\mic_rnnoise.txt";
    private const string GameEqConfigPath = @"C:\Program Files\EqualizerAPO\config\game_eq.txt";
    private const string ChatEqConfigPath = @"C:\Program Files\EqualizerAPO\config\chat_eq.txt";

    private sealed record EqPreset(string Name, double PreampDb, string? GraphicEq);

    private static readonly EqPreset[] GameEqPresets =
    [
        new("Flat", 0, null),
        // Exact Sony INZONE H9 II FPS1 curve from INZONE Hub APO profile
        new("FPS1", -3.0, "31.5 -6; 63 -2; 125 2; 250 3; 500 2; 1000 0; 2000 2; 4000 3; 8000 1; 16000 -2"),
        new("Bass", -5.0, "31.5 5; 63 5; 125 3; 250 1; 500 0; 1000 0; 2000 1; 4000 2; 8000 2; 16000 2"),
        new("Music", -3.0, "31.5 3; 63 3; 125 1; 250 0; 500 -1; 1000 0; 2000 1; 4000 2; 8000 3; 16000 2"),
    ];

    private static readonly EqPreset[] ChatEqPresets =
    [
        new("Flat", 0, null),
        // Clear voice intelligibility for Discord / calls: trim sub-bass rumble, lift 1-4 kHz presence
        new("Voice", -3.0, "31.5 -4; 63 -3; 125 -1; 250 0; 500 1; 1000 2; 2000 3; 4000 2.5; 8000 1; 16000 0"),
        // Warm, natural vocal balance for long calls and podcasts
        new("Warm", -2.5, "31.5 1; 63 2; 125 2; 250 1.5; 500 0; 1000 1; 2000 2; 4000 1.5; 8000 1; 16000 0"),
        // Same Sony FPS1 curve if listening to games/streams on Chat channel
        new("FPS1", -3.0, "31.5 -6; 63 -2; 125 2; 250 3; 500 2; 1000 0; 2000 2; 4000 3; 8000 1; 16000 -2"),
    ];

    private static readonly SolidColorBrush IdleBg = Freeze(0x2B, 0x2E, 0x33);
    private static readonly SolidColorBrush IdleBorder = Freeze(0x3A, 0x3D, 0x42);
    private static readonly SolidColorBrush IdleFg = Freeze(0xB8, 0xBD, 0xC4);
    private static readonly SolidColorBrush ActiveFg = Freeze(0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush AncBg = Freeze(0x16, 0x65, 0x34);
    private static readonly SolidColorBrush AncBorder = Freeze(0x22, 0xC5, 0x5E);
    private static readonly SolidColorBrush AmbientBg = Freeze(0x07, 0x59, 0x85);
    private static readonly SolidColorBrush AmbientBorder = Freeze(0x38, 0xBD, 0xF8);
    private static readonly SolidColorBrush OffBg = Freeze(0x45, 0x49, 0x50);
    private static readonly SolidColorBrush OffBorder = Freeze(0x6B, 0x72, 0x80);
    private static readonly SolidColorBrush EqBg = Freeze(0x58, 0x1C, 0x87);
    private static readonly SolidColorBrush EqBorder = Freeze(0xA8, 0x55, 0xF7);

    private readonly IpcDeviceSurface _headset;
    private int? _ambientMode;
    private int? _sidetone;
    private int _lastNonZeroSidetone = 3;
    private bool _pinned;
    private bool _dragging;

    /// <summary>
    /// A slider raises a change per pixel of travel. Sending each one would flood the HID channel,
    /// so writes are coalesced and the last value always goes out when the timer fires. Each slider
    /// keeps its own slot: one shared slot let a second slider moved inside the window discard the
    /// first one's write, and the user then watched their adjustment get undone on the next update.
    /// </summary>
    private readonly DispatcherTimer _writeTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly Dictionary<string, Action> _pendingWrites = [];

    /// <summary>Set while the state is being copied into the controls, so echoes are not written back.</summary>
    private bool _updating;

    public FlyoutWindow(IpcDeviceSurface headset, int? initialAmbientMode = null, int? initialSidetone = null)
    {
        InitializeComponent();
        _headset = headset;
        _ambientMode = initialAmbientMode;
        _sidetone = initialSidetone;
        if (initialSidetone is > 0) _lastNonZeroSidetone = initialSidetone.Value;

        _writeTimer.Tick += (_, _) => Flush();

        VolumeSlider.ValueChanged += (_, e) => Queue("volume", () => _headset.SetVolume((int)e.NewValue));
        MicSlider.ValueChanged += (_, e) => Queue("mic", () => _headset.SetMicLevel((int)e.NewValue));
        BalanceSlider.ValueChanged += (_, e) => Queue("balance", () => _headset.SetBalance((int)e.NewValue));

        MicMuteButton.Click += (_, _) => _headset.ToggleMicMute();
        AncButton.Click += (_, _) => SetAmbientMode(AmbientModeNoiseCancelling);
        AmbientButton.Click += (_, _) => SetAmbientMode(AmbientModeAmbientSound);
        AmbientOffButton.Click += (_, _) => SetAmbientMode(AmbientModeOff);
        PinButton.Click += (_, _) => TogglePin();
        EqButton.Click += (_, _) => CycleEqPreset(GameEqConfigPath, "INZONE H9 II - Game", GameEqPresets, RenderGameEqPreset);
        ChatEqButton.Click += (_, _) => CycleEqPreset(ChatEqConfigPath, "INZONE H9 II - Chat", ChatEqPresets, RenderChatEqPreset);
        SidetoneButton.Click += (_, _) => ToggleSidetone();
        MicNrButton.Click += (_, _) => ToggleMicNoiseSuppression();

        _headset.StateChanged += OnStateChanged;
        _headset.SettingsReceived += OnSettingsReceived;
        _headset.CapabilitiesReceived += (_, _) => Dispatcher.BeginInvoke(ShowWhatTheModelHas);
        Deactivated += (_, _) =>
        {
            if (!_pinned && !_dragging)
            {
                Hide();
                Dispatcher.BeginInvoke(NativeMethods.TrimWorkingSet, DispatcherPriority.ApplicationIdle);
            }
        };

        ShowWhatTheModelHas();
        Render(_headset.State);
        RenderAmbientMode();
        RenderSidetone();
        RenderPinState();
        RenderGameEqPreset();
        RenderChatEqPreset();
        RenderMicNoiseSuppression();
    }

    private void Border_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        try
        {
            _dragging = true;
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // Mouse released before DragMove started.
        }
        finally
        {
            _dragging = false;
        }
    }

    private void TogglePin()
    {
        _pinned = !_pinned;
        RenderPinState();
    }

    private void RenderPinState()
    {
        PinButton.Content = _pinned ? "Pinned" : "Pin";
        StyleModeButton(PinButton, _pinned, AmbientBg, AmbientBorder);
    }

    private void ToggleMicNoiseSuppression()
    {
        try
        {
            if (!File.Exists(MicRnnoiseConfigPath)) return;
            string[] lines = File.ReadAllLines(MicRnnoiseConfigPath);
            bool currentlyEnabled = IsMicNrEnabled(lines);
            bool nextEnabled = !currentlyEnabled;

            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].TrimStart();
                if (trimmed.StartsWith("VSTPlugin:", StringComparison.OrdinalIgnoreCase))
                {
                    if (!nextEnabled) lines[i] = "#" + trimmed;
                }
                else if (trimmed.StartsWith("#VSTPlugin:", StringComparison.OrdinalIgnoreCase)
                         || trimmed.StartsWith("# VSTPlugin:", StringComparison.OrdinalIgnoreCase))
                {
                    if (nextEnabled) lines[i] = trimmed.TrimStart('#').TrimStart();
                }
            }

            File.WriteAllLines(MicRnnoiseConfigPath, lines);
            RenderMicNoiseSuppression();
        }
        catch
        {
            // Ignore write errors if Equalizer APO config is temporarily locked or inaccessible.
        }
    }

    private void ToggleSidetone()
    {
        if (!_headset.State.Connected) return;
        int next = _sidetone > 0 ? 0 : _lastNonZeroSidetone;
        _sidetone = next;
        RenderSidetone();
        _headset.SetSetting(SidetoneSettingId, next);
    }

    private void RenderSidetone()
    {
        bool show = _headset.State.Connected && _sidetone.HasValue;
        SidetoneButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        UpdateQuickRowVisibility();
        if (!show) return;

        bool on = _sidetone > 0;
        SidetoneButton.Content = on ? $"Sidetone: {_sidetone}" : "Sidetone: Off";
        StyleModeButton(SidetoneButton, on, AmbientBg, AmbientBorder);
    }

    private static void CycleEqPreset(string configPath, string deviceName, EqPreset[] presets, Action render)
    {
        try
        {
            if (!File.Exists(configPath)) return;
            int current = ReadCurrentEqIndex(configPath, presets);
            int next = (current + 1) % presets.Length;
            WriteEqPreset(configPath, deviceName, presets[next]);
            render();
        }
        catch
        {
            // Ignore transient Equalizer APO lock.
        }
    }

    private void RenderGameEqPreset()
    {
        RenderEqButton(EqButton, GameEqConfigPath, "Game EQ", GameEqPresets);
    }

    private void RenderChatEqPreset()
    {
        RenderEqButton(ChatEqButton, ChatEqConfigPath, "Chat EQ", ChatEqPresets);
    }

    private void RenderEqButton(System.Windows.Controls.Button button, string configPath, string label, EqPreset[] presets)
    {
        if (!File.Exists(configPath))
        {
            button.Visibility = Visibility.Collapsed;
            UpdateQuickRowVisibility();
            return;
        }

        int index = ReadCurrentEqIndex(configPath, presets);
        var preset = presets[index];
        button.Visibility = Visibility.Visible;
        button.Content = $"{label}: {preset.Name}";
        StyleModeButton(button, index > 0, EqBg, EqBorder);
        UpdateQuickRowVisibility();
    }

    private static int ReadCurrentEqIndex(string configPath, EqPreset[] presets)
    {
        try
        {
            foreach (string line in File.ReadLines(configPath))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("# EQ:", StringComparison.OrdinalIgnoreCase))
                {
                    string name = trimmed[5..].Trim();
                    for (int i = 0; i < presets.Length; i++)
                        if (string.Equals(presets[i].Name, name, StringComparison.OrdinalIgnoreCase))
                            return i;
                }
            }
        }
        catch { /* fall back to Flat */ }
        return 0;
    }

    private static void WriteEqPreset(string configPath, string deviceName, EqPreset preset)
    {
        var lines = new List<string>
        {
            "# Managed by OpenInzone EQ preset toggle",
            $"# EQ: {preset.Name}",
            "Stage: post-mix",
            $"Device: {deviceName}",
        };
        if (preset.GraphicEq is not null)
        {
            lines.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "Preamp: {0:0.#} dB", preset.PreampDb));
            lines.Add($"GraphicEQ: {preset.GraphicEq}");
        }
        File.WriteAllLines(configPath, lines);
    }

    private void UpdateQuickRowVisibility()
    {
        bool any = EqButton.Visibility == Visibility.Visible
                   || ChatEqButton.Visibility == Visibility.Visible
                   || SidetoneButton.Visibility == Visibility.Visible
                   || MicNrButton.Visibility == Visibility.Visible;
        QuickRow.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderMicNoiseSuppression()
    {
        if (!File.Exists(MicRnnoiseConfigPath))
        {
            MicNrButton.Visibility = Visibility.Collapsed;
            UpdateQuickRowVisibility();
            return;
        }

        bool enabled = false;
        try { enabled = IsMicNrEnabled(File.ReadAllLines(MicRnnoiseConfigPath)); }
        catch { /* fall back to disabled */ }

        MicNrButton.Visibility = Visibility.Visible;
        MicNrButton.Content = enabled ? "Mic NR: ON" : "Mic NR: OFF";
        StyleModeButton(MicNrButton, enabled, AncBg, AncBorder);
        UpdateQuickRowVisibility();
    }

    private static bool IsMicNrEnabled(string[] lines)
    {
        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("VSTPlugin:", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static SolidColorBrush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void SetAmbientMode(int mode)
    {
        if (!_headset.State.Connected) return;
        _ambientMode = mode;
        RenderAmbientMode();
        _headset.SetSetting(AmbientModeSettingId, mode);
    }

    private void OnSettingsReceived(object? sender, IReadOnlyList<SettingValue> settings)
    {
        int? nextMode = null;
        int? nextSidetone = null;
        for (int i = 0; i < settings.Count; i++)
        {
            if (settings[i].Id == AmbientModeSettingId) nextMode = settings[i].Value;
            else if (settings[i].Id == SidetoneSettingId) nextSidetone = settings[i].Value;
        }
        Dispatcher.BeginInvoke(() =>
        {
            if (nextSidetone is > 0) _lastNonZeroSidetone = nextSidetone.Value;
            if (_ambientMode != nextMode)
            {
                _ambientMode = nextMode;
                RenderAmbientMode();
            }
            if (_sidetone != nextSidetone)
            {
                _sidetone = nextSidetone;
                RenderSidetone();
            }
        });
    }

    private void RenderAmbientMode()
    {
        bool show = _headset.State.Connected;
        AmbientRow.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;

        StyleModeButton(AncButton, _ambientMode == AmbientModeNoiseCancelling, AncBg, AncBorder);
        StyleModeButton(AmbientButton, _ambientMode == AmbientModeAmbientSound, AmbientBg, AmbientBorder);
        StyleModeButton(AmbientOffButton, _ambientMode == AmbientModeOff, OffBg, OffBorder);
    }

    private static void StyleModeButton(System.Windows.Controls.Button button, bool active, System.Windows.Media.Brush activeBg, System.Windows.Media.Brush activeBorder)
    {
        button.Background = active ? activeBg : IdleBg;
        button.BorderBrush = active ? activeBorder : IdleBorder;
        button.Foreground = active ? ActiveFg : IdleFg;
    }

    private static string FormatCompactBalance(DeviceSnapshot state)
    {
        if (!state.Connected) return "--";
        if (state.Balance == 50) return "50 / 50";
        double steps = Math.Abs(state.Balance - 50) / 10.0;
        return state.Balance < 50 ? $"Game {steps:0.#}" : $"Chat {steps:0.#}";
    }

    /// <summary>Replaces only that slider's pending write; a drag on one never cancels another's.</summary>
    private void Queue(string slider, Action write)
    {
        if (_updating) return;
        _pendingWrites[slider] = write;
        // One timer for all three: restarting it coalesces a burst of travel across sliders into a
        // single flush, which is the point of the delay in the first place.
        _writeTimer.Stop();
        _writeTimer.Start();
    }

    /// <summary>Sends whatever is still pending, so closing never leaves the device behind the UI.</summary>
    private void Flush()
    {
        _writeTimer.Stop();
        if (_pendingWrites.Count == 0) return;

        var writes = _pendingWrites.Values.ToArray();
        _pendingWrites.Clear();
        foreach (var write in writes) write();
    }

    private void OnStateChanged(object? sender, DeviceSnapshot state)
        => Dispatcher.BeginInvoke(() => Render(state));

    private void Render(DeviceSnapshot state)
    {
        _updating = true;
        try
        {
            ModelText.Text = state.Connected ? state.Model : Strings.Flyout_NotConnected;

            VolumeRow.IsEnabled = state.Connected;
            VolumeSlider.Value = state.Volume;
            VolumeText.Text = SnapshotText.Volume(state);

            // The level is the Windows capture endpoint; the mute flag is on the headset. Only the
            // slider goes away when Windows exposes no endpoint.
            bool micDetached = state.Connected && state.MicAttached == false;
            MicRow.IsEnabled = state.Connected;
            MicSlider.IsEnabled = state.MicLevelAvailable && !micDetached;
            MicSlider.Value = state.MicLevel;
            MicText.Text = micDetached ? Strings.Flyout_MicDetached : SnapshotText.MicLevel(state);
            MicMutedSlash.Visibility = (state.MicMuted || micDetached) ? Visibility.Visible : Visibility.Collapsed;
            MicSlider.Opacity = (state.MicMuted || micDetached) ? 0.4 : 1.0;

            BalanceRow.IsEnabled = state.Connected;
            BalanceSlider.Value = state.Balance;
            BalanceText.Text = FormatCompactBalance(state);

            BatteryText.Text = SnapshotText.Battery(state);
            if (!state.Connected)
            {
                _ambientMode = null;
                _sidetone = null;
            }
            RenderAmbientMode();
            RenderSidetone();
        }
        finally
        {
            _updating = false;
        }
    }


    /// <summary>
    /// Leaves out what this model does not have.
    /// </summary>
    /// <remarks>
    /// The panel used to draw all three sliders whatever was plugged in, because there was no way
    /// to ask. There is now: the headset publishes what it carries, and a slider for something it
    /// does not have is one nobody should be given. A model that has not said anything yet keeps
    /// every control, which is what this did before it asked.
    /// </remarks>
    private void ShowWhatTheModelHas()
    {
        var capabilities = _headset.Capabilities;

        Show(VolumeRow, capabilities.Allows(FeatureIds.Volume));
        Show(BalanceRow, capabilities.Allows(FeatureIds.Balance));
        Show(BatteryText, capabilities.Allows(FeatureIds.Battery));

        // Two features share this row: the mute button is the headset's, the slider is the Windows
        // capture endpoint. A model with no mute must not take the slider away with it, so the row
        // goes only when neither is there.
        Show(MicRow, capabilities.Allows(FeatureIds.MicMute) || capabilities.Allows(FeatureIds.MicLevel));
        Show(MicMuteButton, capabilities.Allows(FeatureIds.MicMute));
    }

    private static void Show(UIElement element, bool present) =>
        element.Visibility = present ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Places the panel at the corner the tray lives in, inside the working area.</summary>
    public void ShowNearTray()
    {
        _headset.Refresh();
        if (!_ambientMode.HasValue || !_sidetone.HasValue) _headset.RequestSettings();
        RenderGameEqPreset();
        RenderChatEqPreset();
        RenderMicNoiseSuppression();
        RenderAmbientMode();
        RenderSidetone();
        Show();
        // The height is only known once the layout has run.
        UpdateLayout();

        if (!_pinned)
        {
            PositionNearTray();
            Dispatcher.BeginInvoke(new Action(PositionNearTray), DispatcherPriority.Loaded);
        }
        Activate();
    }

    /// <summary>
    /// Under this project's default Per-Monitor-V2 DPI awareness, a window's DPI transform - and
    /// so the meaning of Window.Left/Top - depends on which monitor it currently occupies. On
    /// first open the window is still wherever Windows placed it (typically the primary
    /// monitor), so converting the *target* monitor's work area with the *current* monitor's
    /// transform and assigning the result to Left/Top uses the wrong scale factor whenever the
    /// two monitors differ. Staying in physical pixels throughout and moving the window with
    /// SetWindowPos avoids that conversion entirely, so there is nothing left to get wrong.
    /// </summary>
    private void PositionNearTray()
    {
        // If the panel was hidden or closed before this deferred call ran, don't move it.
        if (!IsLoaded || Visibility != Visibility.Visible)
            return;

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            // No handle yet; fall back to the previous DIP-based placement against the primary
            // monitor rather than throwing.
            System.Windows.Rect work = SystemParameters.WorkArea;
            Left = work.Right - Width - 12;
            Top = work.Bottom - ActualHeight - 12;
            return;
        }

        if (!NativeMethods.GetWindowRect(hwnd, out OpenInzone.Tray.Native.Rect windowRect))
        {
            // GetWindowRect failed; fall back to the previous DIP-based placement against the primary
            // monitor rather than proceeding with a zeroed rectangle.
            System.Windows.Rect work = SystemParameters.WorkArea;
            Left = work.Right - Width - 12;
            Top = work.Bottom - ActualHeight - 12;
            return;
        }

        int width = windowRect.Right - windowRect.Left;
        int height = windowRect.Bottom - windowRect.Top;

        var screenWork = System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position).WorkingArea;

        // Screen.WorkingArea is in physical pixels, so the margin needs to be scaled the same
        // way to look the same size on a scaled display. The window's own physical-to-DIP ratio
        // gives the target monitor's scale factor directly, with no separate DPI lookup needed.
        double scale = width / ActualWidth;
        int margin = (int)Math.Round(12 * scale);

        int x = screenWork.Right - width - margin;
        int y = screenWork.Bottom - height - margin;

        NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    /// <summary>Hides the panel for the tray icon's toggle path, flushing first so a pending
    /// drag write is never dropped just because this happens not to also deactivate the window.</summary>
    public void HideAndFlush()
    {
        Flush();
        Hide();
        Dispatcher.BeginInvoke(NativeMethods.TrimWorkingSet, DispatcherPriority.ApplicationIdle);
    }

    protected override void OnDeactivated(EventArgs e)
    {
        Flush();
        base.OnDeactivated(e);
    }

    /// <summary>Covers the shutdown path (App.OnExit calls Close() directly): the device must
    /// never end up disagreeing with the panel just because closing skipped deactivation.</summary>
    protected override void OnClosed(EventArgs e)
    {
        Flush();
        base.OnClosed(e);
    }
}
