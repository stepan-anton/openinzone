// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 penguinwokrs

using OpenInzone.Model;
using OpenInzone.Protocol;

namespace OpenInzone.Settings;

/// <summary>
/// Every setting this project drives, described once.
/// </summary>
/// <remarks>
/// Before this, the same knowledge was written out five times — a method on the device, a field on
/// the IPC record, a command name, a case in the daemon and a handler in the window — and adding a
/// setting meant getting all five to agree. Here a setting is one entry, and everything else walks
/// the list.
///
/// The order is the order the settings window shows them in, so a client that draws the list as it
/// comes gets a sensible arrangement without a second table saying so.
/// </remarks>
public static class SettingCatalogue
{
    /// <summary>Auto power off answers 0x0F rather than 0x01, and is written back the same way.</summary>
    private const byte AutoPowerOffOn = 0x0F;

    /// <summary>
    /// The delays INZONE Hub offers an INZONE H9 for automatic power off, in minutes, with 0 for
    /// never. The headset's byte is the number of minutes itself: Hub's table is 05 0F 1E 3C B4,
    /// which is also why INZONE Buds' "on" is 0x0F, fifteen minutes.
    /// </summary>
    private static readonly int[] AutoPowerOffMinutes = [0, 5, 15, 30, 60, 180];

    /// <summary>
    /// The ambient mode that the level and voice focus belong to - off is 0, noise cancelling 1.
    /// The headset keeps both of those settings in every mode but only acts on them here, so it is
    /// also the only mode in which they are worth offering.
    /// </summary>
    public const int AmbientSoundMode = 2;

    public const string Sidetone = "sidetone";
    public const string AmbientMode = "ambient-mode";
    public const string AmbientLevel = "ambient-level";
    public const string VoiceFocus = "voice-focus";
    public const string AutoPowerOff = "auto-power-off";
    public const string AutoPowerOffTime = "auto-power-off-time";
    public const string VoiceGuidance = "voice-guidance";
    public const string VoiceGuidanceLanguage = "voice-guidance-language";
    public const string BluetoothAutoSwitch = "bluetooth-auto-switch";
    public const string NcStartupMode = "nc-startup-mode";
    public const string BluetoothStartupMode = "bluetooth-startup-mode";
    public const string NcToggleOff = "nc-toggle-off";
    public const string NcToggleNc = "nc-toggle-nc";
    public const string NcToggleAmb = "nc-toggle-amb";

    public static IReadOnlyList<SettingDescriptor> All { get; } =
    [
        // The ambient packet is four bytes: mode, level, a byte the earbuds do not report, and
        // voice focus. Three settings read and write their own byte of it.
        Choice(AmbientMode, EventId.AmbientSetting, maximum: 2, index: 0, packetBytes: 4),
        Range(AmbientLevel, EventId.AmbientSetting, minimum: 1, maximum: 20, index: 1, packetBytes: 4),
        Toggle(VoiceFocus, EventId.AmbientSetting, index: 3, packetBytes: 4),

        Range(Sidetone, EventId.SidetoneVolume, minimum: 0, maximum: 10, index: 0, packetBytes: 2),

        // The same byte, drawn two ways. INZONE Buds has an on/off switch for it (0x0F is on).
        // INZONE H9 (1 byte) and INZONE H9 II (2 bytes: [minutes, lastSettingTime]) hold a number
        // of minutes in byte 0, which INZONE Hub offers as a choice.
        Toggle(AutoPowerOff, EventId.AutoPowerOff, index: 0, packetBytes: 1, onValue: AutoPowerOffOn,
            appliesTo: model => model.ModelId is not (ModelInfo.InzoneH9 or ModelInfo.InzoneH9II)),
        Minutes(AutoPowerOffTime, EventId.AutoPowerOff, AutoPowerOffMinutes,
            appliesTo: model => model.ModelId is ModelInfo.InzoneH9 or ModelInfo.InzoneH9II),
        // 0x8E is in none of the map's parts, so it is asked for on its own. INZONE Hub shows it for
        // INZONE Buds only, and H9 / H9 II never answer: not asking keeps a timeout out of every reading.
        Toggle(BluetoothAutoSwitch, EventId.IncomingPermission, index: 0, packetBytes: 1,
            appliesTo: model => model.ModelId is not (ModelInfo.InzoneH9 or ModelInfo.InzoneH9II)),
        Toggle(VoiceGuidance, EventId.Guidance, index: 0, packetBytes: 1),
        Choice(VoiceGuidanceLanguage, EventId.VoicePromptLanguage, maximum: 2, index: 0, packetBytes: 1),
        Choice(NcStartupMode, EventId.NoiseCancellingStartupMode, maximum: 3, index: 0, packetBytes: 1),
        Choice(BluetoothStartupMode, EventId.BluetoothStartupMode, maximum: 2, index: 0, packetBytes: 1),
        Toggle(NcToggleOff, EventId.NoiseCancellingToggle, index: 0, packetBytes: 3),
        Toggle(NcToggleNc, EventId.NoiseCancellingToggle, index: 1, packetBytes: 3),
        Toggle(NcToggleAmb, EventId.NoiseCancellingToggle, index: 2, packetBytes: 3),
    ];

    public static SettingDescriptor? ById(string id) =>
        All.FirstOrDefault(setting => setting.Id == id);

    /// <summary>The settings carried by one packet, which is how many a single write affects.</summary>
    public static IEnumerable<SettingDescriptor> ForEvent(EventId eventId) =>
        All.Where(setting => setting.EventId == eventId);

    /// <summary>Every distinct packet the settings live in, which is how many reads they cost.</summary>
    public static IEnumerable<EventId> Events => All.Select(setting => setting.EventId).Distinct();

    private static SettingDescriptor Range(
        string id, EventId eventId, int minimum, int maximum, int index, int packetBytes) =>
        new(id, eventId, SettingKind.Range, minimum, maximum, packetBytes,
            param => SettingDescriptor.At(param, index),
            (param, value) => SettingDescriptor.Replacing(param, index, (byte)value));

    private static SettingDescriptor Choice(
        string id, EventId eventId, int maximum, int index, int packetBytes) =>
        new(id, eventId, SettingKind.Choice, 0, maximum, packetBytes,
            param => SettingDescriptor.At(param, index),
            (param, value) => SettingDescriptor.Replacing(param, index, (byte)value));

    private static SettingDescriptor Toggle(
        string id, EventId eventId, int index, int packetBytes, byte onValue = 1,
        Func<ModelInfo, bool>? appliesTo = null) =>
        new(id, eventId, SettingKind.Toggle, 0, 1, packetBytes,
            param => SettingDescriptor.At(param, index) == onValue ? 1 : 0,
            (param, value) => SettingDescriptor.Replacing(param, index, value == 1 ? onValue : (byte)0),
            param => SettingDescriptor.At(param, index) is var read && (read == 0 || read == onValue),
            appliesTo);

    /// <summary>
    /// A choice whose values are the headset's own minute numbers. On INZONE H9 the packet is 1 byte
    /// ([minutes]); on INZONE H9 II it is 2 bytes ([minutes, lastSettingTime]). Reading the current
    /// packet first preserves whichever length the connected headset uses.
    /// </summary>
    private static SettingDescriptor Minutes(
        string id, EventId eventId, int[] allowed, Func<ModelInfo, bool> appliesTo) =>
        new(id, eventId, SettingKind.Choice, allowed.Min(), allowed.Max(), 1,
            param => SettingDescriptor.At(param, 0),
            (param, value) =>
            {
                if (param.Length >= 2)
                {
                    byte last = value == 0
                        ? (param[1] != 0 ? param[1] : (byte)5)
                        : (byte)value;
                    var next = SettingDescriptor.Replacing(param, 0, (byte)value);
                    next[1] = last;
                    return next;
                }
                return SettingDescriptor.Replacing(param, 0, (byte)value);
            },
            param => allowed.Contains(SettingDescriptor.At(param, 0)),
            appliesTo,
            PreservesOtherBytes: true);
}
