// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 penguinwokrs

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows;
using System.Windows.Forms;
using OpenInzone.Control;
using OpenInzone.Ipc;
using OpenInzone.Resources;
using OpenInzone.Tray.Native;

namespace OpenInzone.Tray;

/// <summary>
/// The notification area icon. WinForms owns this because WPF has no equivalent; nothing else in
/// the application uses WinForms.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const string AmbientModeSettingId = "ambient-mode";
    private const string SidetoneSettingId = "sidetone";
    private const int AmbientModeOff = 0;
    private const int AmbientModeNoiseCancelling = 1;
    private const int AmbientModeAmbientSound = 2;

    private readonly NotifyIcon _icon;
    private readonly Icon _baseIcon;
    private readonly Icon _ancIcon;
    private readonly Icon _ambientIcon;
    private readonly ToolStripMenuItem _ancItem;
    private readonly ToolStripMenuItem _ambientItem;
    private readonly ToolStripMenuItem _offItem;
    private readonly ToolStripMenuItem _sidetoneItem;

    private DeviceSnapshot _lastState = DeviceSnapshot.Disconnected;
    private int? _ambientMode;
    private int? _sidetone;
    private int _lastNonZeroSidetone = 3;
    private bool _warnedBattery20;
    private bool _warnedBattery10;
    private bool _disposed;
    private Action? _balloonAction;

    public int? CurrentAmbientMode => _ambientMode;
    public int? CurrentSidetone => _sidetone;

    public event EventHandler? LeftClicked;
    public event EventHandler? SettingsRequested;
    public event EventHandler? ExitRequested;
    public event EventHandler<int>? AmbientModeRequested;
    public event EventHandler<int>? SidetoneRequested;

    public TrayIcon()
    {
        _baseIcon = LoadIcon();
        _ancIcon = CreateBadgedIcon(_baseIcon, Color.FromArgb(255, 34, 197, 94));      // Green = Noise cancelling
        _ambientIcon = CreateBadgedIcon(_baseIcon, Color.FromArgb(255, 56, 189, 248)); // Blue  = Ambient sound

        _ancItem = new ToolStripMenuItem(Strings.Settings_NoiseCancelling, null,
            (_, _) => AmbientModeRequested?.Invoke(this, AmbientModeNoiseCancelling)) { Enabled = false };
        _ambientItem = new ToolStripMenuItem(Strings.Settings_AmbientOn, null,
            (_, _) => AmbientModeRequested?.Invoke(this, AmbientModeAmbientSound)) { Enabled = false };
        _offItem = new ToolStripMenuItem(Strings.Settings_AmbientOff, null,
            (_, _) => AmbientModeRequested?.Invoke(this, AmbientModeOff)) { Enabled = false };
        _sidetoneItem = new ToolStripMenuItem(Strings.Tray_Sidetone, null, (_, _) =>
        {
            int next = _sidetone > 0 ? 0 : _lastNonZeroSidetone;
            SidetoneRequested?.Invoke(this, next);
        }) { Enabled = false };

        var menu = new ContextMenuStrip();
        menu.Items.Add(_ancItem);
        menu.Items.Add(_ambientItem);
        menu.Items.Add(_offItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_sidetoneItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Strings.Tray_Settings, null, (_, _) => SettingsRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add(Strings.Tray_Help, null, (_, _) => ProjectLinks.Open(ProjectLinks.Repository));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Strings.Tray_Exit, null, (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty));

        _icon = new NotifyIcon
        {
            Icon = _baseIcon,
            Text = "OpenInzone",
            Visible = true,
            ContextMenuStrip = menu,
        };

        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) LeftClicked?.Invoke(this, EventArgs.Empty);
        };

        // Raised on this thread: the icon is built on the UI thread, so its messages are pumped by
        // the same dispatcher the action needs.
        _icon.BalloonTipClicked += (_, _) => _balloonAction?.Invoke();
    }

    private static Icon LoadIcon()
    {
        var stream = System.Windows.Application.GetResourceStream(
            new Uri("pack://application:,,,/openinzone.ico"))!.Stream;
        using (stream) return new Icon(stream);
    }

    /// <summary>
    /// Pre-renders a single 32x32 tray icon with a crisp colored status dot in the bottom-right
    /// corner so mode switches at runtime do zero allocations and zero GDI calls.
    /// </summary>
    private static Icon CreateBadgedIcon(Icon baseIcon, Color badgeColor)
    {
        const int size = 32;
        using var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.Clear(Color.Transparent);
            g.DrawIcon(baseIcon, new Rectangle(0, 0, size, size));

            const float dotSize = 13f;
            const float x = size - dotSize - 1f;
            const float y = size - dotSize - 1f;

            using var borderBrush = new SolidBrush(Color.FromArgb(245, 15, 15, 18));
            g.FillEllipse(borderBrush, x - 1.5f, y - 1.5f, dotSize + 3f, dotSize + 3f);

            using var fillBrush = new SolidBrush(badgeColor);
            g.FillEllipse(fillBrush, x, y, dotSize, dotSize);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(hIcon);
        }
    }

    /// <summary>The tooltip is the only status a tray icon can show without being opened.</summary>
    public void Update(DeviceSnapshot state)
    {
        // A state report marshalled onto the dispatcher can arrive after OnExit has torn the icon
        // down; NotifyIcon appears to tolerate that, but nothing promises it will.
        if (_disposed) return;

        _lastState = state;
        if (!state.Connected)
        {
            _ambientMode = null;
            _sidetone = null;
        }
        else
        {
            CheckLowBattery(state);
        }

        RefreshIconAndTooltip();
    }

    private void CheckLowBattery(DeviceSnapshot state)
    {
        int? level = MinBatteryPercent(state.Battery);
        if (level is not int percent || percent <= 0) return;

        if (percent >= 25) _warnedBattery20 = false;
        if (percent >= 15) _warnedBattery10 = false;

        if (percent <= 10 && !_warnedBattery10)
        {
            _warnedBattery10 = true;
            _warnedBattery20 = true;
            Show(Strings.Tray_LowBatteryTitle,
                string.Format(Strings.Tray_LowBatteryBody, state.Model, percent),
                ToolTipIcon.Warning, null);
        }
        else if (percent <= 20 && !_warnedBattery20)
        {
            _warnedBattery20 = true;
            Show(Strings.Tray_LowBatteryTitle,
                string.Format(Strings.Tray_LowBatteryBody, state.Model, percent),
                ToolTipIcon.Info, null);
        }
    }

    private static int? MinBatteryPercent(BatterySnapshot battery)
    {
        if (battery.Left is int l && battery.Right is int r) return Math.Min(l, r);
        return battery.Left ?? battery.Right;
    }

    /// <summary>Updates the tray icon badge and quick-switch menu from headset settings.</summary>
    public void UpdateSettings(IReadOnlyList<SettingValue> settings)
    {
        if (_disposed) return;

        int? nextMode = null;
        int? nextSidetone = null;
        for (int i = 0; i < settings.Count; i++)
        {
            if (settings[i].Id == AmbientModeSettingId) nextMode = settings[i].Value;
            else if (settings[i].Id == SidetoneSettingId) nextSidetone = settings[i].Value;
        }

        if (nextSidetone is > 0) _lastNonZeroSidetone = nextSidetone.Value;
        if (_ambientMode == nextMode && _sidetone == nextSidetone) return;

        _ambientMode = nextMode;
        _sidetone = nextSidetone;
        RefreshIconAndTooltip();
    }

    private void RefreshIconAndTooltip()
    {
        Icon target = _lastState.Connected
            ? _ambientMode switch
            {
                AmbientModeNoiseCancelling => _ancIcon,
                AmbientModeAmbientSound => _ambientIcon,
                _ => _baseIcon,
            }
            : _baseIcon;

        if (!ReferenceEquals(_icon.Icon, target))
            _icon.Icon = target;

        bool canSwitch = _lastState.Connected && _ambientMode.HasValue;
        _ancItem.Enabled = canSwitch;
        _ambientItem.Enabled = canSwitch;
        _offItem.Enabled = canSwitch;
        _ancItem.Checked = canSwitch && _ambientMode == AmbientModeNoiseCancelling;
        _ambientItem.Checked = canSwitch && _ambientMode == AmbientModeAmbientSound;
        _offItem.Checked = canSwitch && _ambientMode == AmbientModeOff;

        bool canSidetone = _lastState.Connected && _sidetone.HasValue;
        _sidetoneItem.Enabled = canSidetone;
        _sidetoneItem.Checked = canSidetone && _sidetone > 0;
        _sidetoneItem.Text = canSidetone && _sidetone > 0
            ? $"{Strings.Tray_Sidetone} ({_sidetone})"
            : Strings.Tray_Sidetone;

        // NotifyIcon.Text throws above 63 characters.
        string text;
        if (!_lastState.Connected)
        {
            text = Strings.Tray_NotConnected;
        }
        else if (_ambientMode is { } mode)
        {
            string modeLabel = mode switch
            {
                AmbientModeNoiseCancelling => Strings.Settings_NoiseCancelling,
                AmbientModeAmbientSound => Strings.Settings_AmbientOn,
                _ => Strings.Settings_AmbientOff,
            };
            text = $"{_lastState.Model}\n{modeLabel}\n" +
                   $"{Strings.Tray_TooltipVolume} {SnapshotText.VolumeWithMute(_lastState)} | {SnapshotText.Battery(_lastState)}";
        }
        else
        {
            text = $"{_lastState.Model}\n{Strings.Tray_TooltipVolume} {SnapshotText.VolumeWithMute(_lastState)}\n" +
                   $"{Strings.Tray_TooltipBattery} {SnapshotText.Battery(_lastState)}";
        }
        _icon.Text = text.Length <= 63 ? text : text[..63];
    }

    /// <summary>The tray has no window to put a dialog in, so a balloon is the only unsolicited way to reach the user.</summary>
    public void ShowBalloon(string title, string text) => Show(title, text, ToolTipIcon.Warning, null);

    /// <summary>
    /// Something worth knowing rather than worrying about, with somewhere to go when it is clicked.
    /// </summary>
    /// <remarks>
    /// Asking for no system icon is how this asks for the application's own. Windows draws the tray
    /// icon in the notification either way; what <see cref="ToolTipIcon"/> adds is a badge over it,
    /// and there is no value meaning "mine" - that is <c>NIIF_USER</c>, which <see cref="NotifyIcon"/>
    /// does not expose. A release being available is not a warning and not an error, and an
    /// information badge is still a badge over a perfectly good icon.
    /// </remarks>
    public void ShowNotice(string title, string text, Action onClick) =>
        Show(title, text, ToolTipIcon.None, onClick);

    /// <summary>
    /// Raises a balloon and remembers what clicking it should do.
    /// </summary>
    /// <remarks>
    /// <see cref="NotifyIcon"/> raises one <c>BalloonTipClicked</c> for the icon and does not say
    /// which balloon was clicked - there is only ever one at a time - so the action is kept here
    /// until another balloon replaces it. It is deliberately not cleared when the balloon closes: a
    /// notification that has gone to the notification centre is still clickable an hour later, and
    /// that click should still work.
    ///
    /// The disposed guard is the one <see cref="Update"/> already carries, for the same reason and
    /// now a likelier one: a notice raised thirty seconds after startup can arrive after the icon
    /// has been torn down.
    /// </remarks>
    private void Show(string title, string text, ToolTipIcon icon, Action? onClick)
    {
        if (_disposed) return;

        _balloonAction = onClick;
        _icon.ShowBalloonTip(10000, title, text, icon);
    }

    public void Dispose()
    {
        _disposed = true;
        _icon.Visible = false;
        _icon.Dispose();
        _ancIcon.Dispose();
        _ambientIcon.Dispose();
        _baseIcon.Dispose();
    }
}
