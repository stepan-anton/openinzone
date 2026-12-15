// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 penguinwokrs

using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace OpenInzone.Tray;

internal enum EqChannel
{
    Game,
    Chat,
}

internal sealed record EqPresetDef(string Name, double[] Gains);

internal sealed record ApoEndpointStatus(string Label, bool Found, bool Hooked);

internal sealed class CustomEqStore
{
    public double[]? Game { get; set; }
    public double[]? Chat { get; set; }
}

/// <summary>
/// Single source of truth for Equalizer APO integration: 10-band Game &amp; Chat EQ presets
/// (including user-saved Custom curves), RNNoise Mic NR toggle, TDR Kotelnikov compressor toggle,
/// and live Windows registry verification of Equalizer APO hooks.
/// </summary>
internal static class EqualizerApoManager
{
    public const string ConfigDir = @"C:\Program Files\EqualizerAPO\config";
    public const string MainConfigPath = @"C:\Program Files\EqualizerAPO\config\config.txt";
    public const string GameEqConfigPath = @"C:\Program Files\EqualizerAPO\config\game_eq.txt";
    public const string ChatEqConfigPath = @"C:\Program Files\EqualizerAPO\config\chat_eq.txt";
    public const string MicRnnoiseConfigPath = @"C:\Program Files\EqualizerAPO\config\mic_rnnoise.txt";
    public const string DeviceSelectorPath = @"C:\Program Files\EqualizerAPO\DeviceSelector.exe";

    public static readonly double[] Frequencies = [31.5, 63, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];
    public static readonly string[] FrequencyLabels = ["31", "63", "125", "250", "500", "1k", "2k", "4k", "8k", "16k"];

    private static readonly string CustomEqPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "OpenInzone",
        "custom-eq.json");

    private static readonly EqPresetDef[] GameBuiltIns =
    [
        new("Flat", [0, 0, 0, 0, 0, 0, 0, 0, 0, 0]),
        // Exact Sony INZONE H9 II FPS1 curve from INZONE Hub APO profile
        new("FPS1", [-6, -2, 2, 3, 2, 0, 2, 3, 1, -2]),
        new("Bass", [5, 5, 3, 1, 0, 0, 1, 2, 2, 2]),
        new("Music", [3, 3, 1, 0, -1, 0, 1, 2, 3, 2]),
    ];

    private static readonly EqPresetDef[] ChatBuiltIns =
    [
        new("Flat", [0, 0, 0, 0, 0, 0, 0, 0, 0, 0]),
        // Clear voice intelligibility for Discord / calls
        new("Voice", [-4, -3, -1, 0, 1, 2, 3, 2.5, 1, 0]),
        // Warm, natural vocal balance
        new("Warm", [1, 2, 2, 1.5, 0, 1, 2, 1.5, 1, 0]),
        new("FPS1", [-6, -2, 2, 3, 2, 0, 2, 3, 1, -2]),
    ];

    public static string ConfigPathFor(EqChannel channel) =>
        channel == EqChannel.Game ? GameEqConfigPath : ChatEqConfigPath;

    public static string DevicePatternFor(EqChannel channel) =>
        channel == EqChannel.Game ? "INZONE H9 II - Game" : "INZONE H9 II - Chat";

    public static bool EqFileExists(EqChannel channel) => File.Exists(ConfigPathFor(channel));

    public static IReadOnlyList<EqPresetDef> GetPresets(EqChannel channel, bool includeCustom)
    {
        var list = new List<EqPresetDef>(channel == EqChannel.Game ? GameBuiltIns : ChatBuiltIns);
        var custom = LoadCustomGains(channel);
        if (includeCustom || custom is not null)
            list.Add(new EqPresetDef("Custom", custom ?? new double[Frequencies.Length]));
        return list;
    }

    public static string ReadActivePresetName(EqChannel channel)
    {
        string path = ConfigPathFor(channel);
        try
        {
            if (!File.Exists(path)) return "Flat";
            foreach (string line in File.ReadLines(path))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("# EQ:", StringComparison.OrdinalIgnoreCase))
                    return trimmed[5..].Trim();
            }
        }
        catch { /* fall back to Flat */ }
        return "Flat";
    }

    public static double[] ReadActiveGains(EqChannel channel)
    {
        string path = ConfigPathFor(channel);
        try
        {
            if (File.Exists(path))
            {
                foreach (string line in File.ReadLines(path))
                {
                    string trimmed = line.Trim();
                    if (!trimmed.StartsWith("GraphicEQ:", StringComparison.OrdinalIgnoreCase)) continue;
                    var parsed = ParseGraphicEq(trimmed[10..]);
                    if (parsed is not null) return parsed;
                }
            }
        }
        catch { /* fall back to preset lookup */ }

        string name = ReadActivePresetName(channel);
        var preset = GetPresets(channel, includeCustom: true)
            .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        return preset is not null ? (double[])preset.Gains.Clone() : new double[Frequencies.Length];
    }

    public static string CyclePreset(EqChannel channel)
    {
        if (!EqFileExists(channel)) return "Flat";
        var presets = GetPresets(channel, includeCustom: false);
        string current = ReadActivePresetName(channel);
        int idx = 0;
        for (int i = 0; i < presets.Count; i++)
        {
            if (string.Equals(presets[i].Name, current, StringComparison.OrdinalIgnoreCase))
            {
                idx = i;
                break;
            }
        }
        var next = presets[(idx + 1) % presets.Count];
        ApplyEq(channel, next.Name, next.Gains);
        return next.Name;
    }

    public static void ApplyPreset(EqChannel channel, string presetName)
    {
        var preset = GetPresets(channel, includeCustom: true)
            .FirstOrDefault(p => string.Equals(p.Name, presetName, StringComparison.OrdinalIgnoreCase));
        if (preset is null) return;
        ApplyEq(channel, preset.Name, preset.Gains);
    }

    public static void SaveAndApplyCustom(EqChannel channel, double[] gains)
    {
        SaveCustomGains(channel, gains);
        ApplyEq(channel, "Custom", gains);
    }

    public static void ApplyEq(EqChannel channel, string presetName, double[] gains)
    {
        string path = ConfigPathFor(channel);
        if (!File.Exists(path)) return;

        bool isFlat = string.Equals(presetName, "Flat", StringComparison.OrdinalIgnoreCase)
                      || gains.All(g => Math.Abs(g) < 0.05);

        var lines = new List<string>
        {
            "# Managed by OpenInzone EQ preset toggle",
            $"# EQ: {presetName}",
            "Stage: post-mix",
            $"Device: {DevicePatternFor(channel)}",
        };

        if (!isFlat)
        {
            double maxGain = gains.Max();
            double preamp = maxGain > 0 ? -Math.Round(maxGain, 1) : 0;
            if (preamp < 0)
                lines.Add(string.Format(CultureInfo.InvariantCulture, "Preamp: {0:0.#} dB", preamp));

            var pairs = new string[Frequencies.Length];
            for (int i = 0; i < Frequencies.Length; i++)
            {
                double val = i < gains.Length ? Math.Clamp(Math.Round(gains[i] * 2) / 2.0, -12, 12) : 0;
                pairs[i] = string.Format(CultureInfo.InvariantCulture, "{0:0.#} {1:0.#}", Frequencies[i], val);
            }
            lines.Add("GraphicEQ: " + string.Join("; ", pairs));
        }

        File.WriteAllLines(path, lines);
    }

    private static double[]? ParseGraphicEq(string body)
    {
        var result = new double[Frequencies.Length];
        int matched = 0;
        foreach (string part in body.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var tokens = part.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2) continue;
            if (!double.TryParse(tokens[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double freq)) continue;
            if (!double.TryParse(tokens[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double gain)) continue;
            for (int i = 0; i < Frequencies.Length; i++)
            {
                if (Math.Abs(Frequencies[i] - freq) < 0.6)
                {
                    result[i] = Math.Clamp(gain, -12, 12);
                    matched++;
                    break;
                }
            }
        }
        return matched > 0 ? result : null;
    }

    private static CustomEqStore LoadStore()
    {
        try
        {
            if (File.Exists(CustomEqPath))
                return JsonSerializer.Deserialize<CustomEqStore>(File.ReadAllText(CustomEqPath)) ?? new();
        }
        catch { /* ignore malformed custom file */ }
        return new();
    }

    private static double[]? LoadCustomGains(EqChannel channel)
    {
        var store = LoadStore();
        double[]? arr = channel == EqChannel.Game ? store.Game : store.Chat;
        return arr is { Length: 10 } ? (double[])arr.Clone() : null;
    }

    private static void SaveCustomGains(EqChannel channel, double[] gains)
    {
        var store = LoadStore();
        var copy = new double[Frequencies.Length];
        for (int i = 0; i < copy.Length && i < gains.Length; i++)
            copy[i] = Math.Clamp(Math.Round(gains[i] * 2) / 2.0, -12, 12);

        if (channel == EqChannel.Game) store.Game = copy;
        else store.Chat = copy;

        Directory.CreateDirectory(Path.GetDirectoryName(CustomEqPath)!);
        File.WriteAllText(CustomEqPath, JsonSerializer.Serialize(store, new JsonSerializerOptions { WriteIndented = true }));
    }

    // ---- RNNoise Mic NR -------------------------------------------------------

    public static bool? IsMicNrEnabled() => ReadVstEnabled(MicRnnoiseConfigPath, "rnnoise");

    public static bool ToggleMicNr() => ToggleVst(MicRnnoiseConfigPath, "rnnoise");

    // ---- TDR Kotelnikov Compressor --------------------------------------------

    public static bool? IsKotelnikovEnabled() => ReadVstEnabled(MainConfigPath, "TDR Kotelnikov");

    public static bool ToggleKotelnikov() => ToggleVst(MainConfigPath, "TDR Kotelnikov");

    private static bool? ReadVstEnabled(string path, string needle)
    {
        if (!File.Exists(path)) return null;
        try
        {
            foreach (string line in File.ReadLines(path))
            {
                if (!line.Contains(needle, StringComparison.OrdinalIgnoreCase)) continue;
                string trimmed = line.TrimStart();
                if (trimmed.StartsWith("VSTPlugin:", StringComparison.OrdinalIgnoreCase)) return true;
                if (trimmed.StartsWith("#VSTPlugin:", StringComparison.OrdinalIgnoreCase)
                    || trimmed.StartsWith("# VSTPlugin:", StringComparison.OrdinalIgnoreCase)) return false;
            }
        }
        catch { /* unreadable */ }
        return null;
    }

    private static bool ToggleVst(string path, string needle)
    {
        try
        {
            if (!File.Exists(path)) return false;
            string[] lines = File.ReadAllLines(path);
            bool currentlyEnabled = ReadVstEnabled(path, needle) == true;
            bool nextEnabled = !currentlyEnabled;

            for (int i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Contains(needle, StringComparison.OrdinalIgnoreCase)) continue;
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

            File.WriteAllLines(path, lines);
            return nextEnabled;
        }
        catch
        {
            return ReadVstEnabled(path, needle) == true;
        }
    }

    // ---- Equalizer APO Registry Hook Monitor ----------------------------------

    public static IReadOnlyList<ApoEndpointStatus> CheckInzoneApoHealth()
    {
        var game = CheckEndpoint("Render", "INZONE H9 II - Game", "INZONE H9 II - Game (Playback)");
        var chat = CheckEndpoint("Render", "INZONE H9 II - Chat", "INZONE H9 II - Chat (Playback)");
        var mic = CheckEndpoint("Capture", "INZONE H9 II - Chat", "INZONE H9 II - Chat (Mic)");
        return [game, chat, mic];
    }

    private static ApoEndpointStatus CheckEndpoint(string flow, string matchDevice, string label)
    {
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(
                $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{flow}");
            if (root is null) return new(label, false, false);

            foreach (string guid in root.GetSubKeyNames())
            {
                using var dev = root.OpenSubKey(guid);
                if (dev?.GetValue("DeviceState") is not int state || state != 1) continue;

                using var props = dev.OpenSubKey("Properties");
                string? conn = props?.GetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},6") as string;
                if (conn is null || !conn.Contains(matchDevice, StringComparison.OrdinalIgnoreCase)) continue;

                using var fx = dev.OpenSubKey("FxProperties");
                bool hooked = false;
                if (fx is not null)
                {
                    foreach (string valName in fx.GetValueNames())
                    {
                        if (!valName.StartsWith("{d04e05a6-594b-4fb6-a80d-01af5eed7d1d}", StringComparison.OrdinalIgnoreCase))
                            continue;
                        object? raw = fx.GetValue(valName);
                        string text = raw switch
                        {
                            string s => s,
                            string[] arr => string.Join(" ", arr),
                            _ => "",
                        };
                        // Equalizer APO COM CLSIDs (SFX / EFX / LFX)
                        if (text.Contains("EACD2258", StringComparison.OrdinalIgnoreCase)
                            || text.Contains("EC1CC9CE", StringComparison.OrdinalIgnoreCase)
                            || text.Contains("E03546D1", StringComparison.OrdinalIgnoreCase))
                        {
                            hooked = true;
                            break;
                        }
                    }
                }
                return new(label, true, hooked);
            }
        }
        catch { /* registry read failed */ }
        return new(label, false, false);
    }

    public static bool CanOpenDeviceSelector => File.Exists(DeviceSelectorPath);

    public static void OpenDeviceSelector()
    {
        if (!CanOpenDeviceSelector) return;
        Process.Start(new ProcessStartInfo(DeviceSelectorPath)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(DeviceSelectorPath) ?? "",
        });
    }
}
