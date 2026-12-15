// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 penguinwokrs

using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;
using OpenInzone.Tray.Native;

namespace OpenInzone.Tray;

internal sealed class AutoGameEqConfig
{
    public bool Enabled { get; set; }
    public string GamePreset { get; set; } = "FPS1";
    public string IdlePreset { get; set; } = "Flat";
    public List<string> Games { get; set; } =
    [
        "cs2",
        "VALORANT-Win64-Shipping",
        "r5apex",
        "FortniteClient-Win64-Shipping",
        "cod",
        "TslGame",
        "Overwatch",
        "RainbowSix",
        "EscapeFromTarkov",
        "helldivers2",
        "RustClient",
        "DayZ_x64",
        "bf2042",
        "DeltaForceClient-Win64-Shipping",
        "Discovery",
        "Deadlock",
        "Marvel-Win64-Shipping",
        "GTA5",
        "GTA5_Enhanced",
        "Cyberpunk2077",
        "RocketLeague",
        "League of Legends",
        "dota2",
    ];
}

/// <summary>
/// Event-driven Auto Game EQ switcher with ~0% idle CPU and near-zero RAM footprint.
/// Listens for Win32 foreground window changes via SetWinEventHook (no timers, no polling, no WMI).
/// When a configured game takes focus, switches Game EQ to the configured game preset and waits on
/// the process handle (kernel signal on exit; lightweight fallback only if anti-cheat blocks SYNCHRONIZE)
/// so Alt-Tabbing never flickers EQ and closing the game immediately restores the desktop preset.
/// </summary>
internal sealed class AutoGameEqWatcher : IDisposable
{
    private static readonly string ConfigPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "OpenInzone",
        "auto-game-eq.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly Dispatcher _dispatcher;
    private readonly NativeMethods.WinEventDelegate _winEventCallback;
    private readonly char[] _pathBuffer = new char[512];

    private AutoGameEqConfig _config;
    private HashSet<string> _gameSet = new(StringComparer.OrdinalIgnoreCase);
    private IntPtr _hook;

    private uint _trackedPid;
    private string? _trackedGameName;
    private IntPtr _trackedProcessHandle;
    private ProcessWaitHandle? _trackedWaitHandle;
    private RegisteredWaitHandle? _registeredWait;
    private DispatcherTimer? _antiCheatExitPoll;
    private bool _disposed;

    public AutoGameEqWatcher(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _winEventCallback = OnForegroundChanged;
        _config = LoadConfig();
        RebuildGameSet();

        if (_config.Enabled) StartHook();
    }

    public AutoGameEqConfig CurrentConfig => _config;
    public string? ActiveGameName => _trackedGameName;

    public event EventHandler<string?>? ActiveGameChanged;

    public static AutoGameEqConfig LoadConfig()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var loaded = JsonSerializer.Deserialize<AutoGameEqConfig>(File.ReadAllText(ConfigPath));
                if (loaded is not null)
                {
                    loaded.Games ??= [];
                    if (string.IsNullOrWhiteSpace(loaded.GamePreset)) loaded.GamePreset = "FPS1";
                    if (string.IsNullOrWhiteSpace(loaded.IdlePreset)) loaded.IdlePreset = "Flat";
                    return loaded;
                }
            }
        }
        catch { /* fall back to defaults */ }
        return new AutoGameEqConfig();
    }

    public void UpdateConfig(AutoGameEqConfig updated)
    {
        _config = updated;
        RebuildGameSet();
        SaveConfig(_config);

        if (_config.Enabled)
        {
            StartHook();
            if (_trackedPid != 0 && _trackedGameName is not null)
            {
                if (!_gameSet.Contains(_trackedGameName))
                    OnTrackedGameExited(restorePreset: true);
                else if (EqualizerApoManager.EqFileExists(EqChannel.Game))
                    EqualizerApoManager.ApplyPreset(EqChannel.Game, _config.GamePreset);
            }
            else
            {
                CheckWindow(NativeMethods.GetForegroundWindow());
            }
        }
        else
        {
            StopHook();
            ClearTrackedGame();
        }
    }

    public static string FormatGameList(IEnumerable<string> games) =>
        string.Join(", ", games.Where(g => !string.IsNullOrWhiteSpace(g)));

    public static List<string> ParseGameList(string raw)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (string token in raw.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string name = NormalizeExeName(token);
            if (name.Length > 0 && seen.Add(name)) result.Add(name);
        }
        return result;
    }

    private static string NormalizeExeName(string value)
    {
        string trimmed = value.Trim().Trim('"');
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];
        return trimmed;
    }

    private void RebuildGameSet()
    {
        _gameSet = new HashSet<string>(
            _config.Games.Select(NormalizeExeName).Where(s => s.Length > 0),
            StringComparer.OrdinalIgnoreCase);
    }

    private static void SaveConfig(AutoGameEqConfig cfg)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(cfg, JsonOptions));
        }
        catch { /* non-fatal */ }
    }

    private void StartHook()
    {
        if (_hook != IntPtr.Zero || _disposed) return;
        _hook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero,
            _winEventCallback,
            0,
            0,
            NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
    }

    private void StopHook()
    {
        if (_hook == IntPtr.Zero) return;
        NativeMethods.UnhookWinEvent(_hook);
        _hook = IntPtr.Zero;
    }

    private void OnForegroundChanged(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (_disposed || !_config.Enabled || _trackedPid != 0 || hwnd == IntPtr.Zero) return;
        CheckWindow(hwnd);
    }

    private void CheckWindow(IntPtr hwnd)
    {
        if (_disposed || !_config.Enabled || _trackedPid != 0 || hwnd == IntPtr.Zero) return;
        if (!EqualizerApoManager.EqFileExists(EqChannel.Game)) return;

        _ = NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return;

        bool canSync = true;
        IntPtr handle = NativeMethods.OpenProcess(
            NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION | NativeMethods.SYNCHRONIZE, false, pid);
        if (handle == IntPtr.Zero)
        {
            canSync = false;
            handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (handle == IntPtr.Zero) return;
        }

        string? exeName = TryGetExeName(handle);
        if (exeName is null || !_gameSet.Contains(exeName))
        {
            NativeMethods.CloseHandle(handle);
            return;
        }

        BeginTrackingGame(pid, exeName, handle, canSync);
    }

    private string? TryGetExeName(IntPtr processHandle)
    {
        int size = _pathBuffer.Length;
        if (!NativeMethods.QueryFullProcessImageName(processHandle, 0, _pathBuffer, ref size) || size <= 0)
            return null;

        ReadOnlySpan<char> fullPath = _pathBuffer.AsSpan(0, size);
        int slash = fullPath.LastIndexOf('\\');
        ReadOnlySpan<char> fileName = slash >= 0 ? fullPath[(slash + 1)..] : fullPath;
        if (fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            fileName = fileName[..^4];
        return fileName.Length > 0 ? fileName.ToString() : null;
    }

    private void BeginTrackingGame(uint pid, string exeName, IntPtr handle, bool canSync)
    {
        _trackedPid = pid;
        _trackedGameName = exeName;
        _trackedProcessHandle = handle;

        EqualizerApoManager.ApplyPreset(EqChannel.Game, _config.GamePreset);
        ActiveGameChanged?.Invoke(this, exeName);

        if (canSync)
        {
            _trackedWaitHandle = new ProcessWaitHandle(handle);
            _registeredWait = ThreadPool.RegisterWaitForSingleObject(
                _trackedWaitHandle,
                (_, _) => _dispatcher.BeginInvoke(() => OnTrackedGameExited(restorePreset: true)),
                state: null,
                millisecondsTimeOutInterval: Timeout.Infinite,
                executeOnlyOnce: true);
        }
        else
        {
            // Fallback only when an anti-cheat driver denies SYNCHRONIZE on the game handle.
            _antiCheatExitPoll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _antiCheatExitPoll.Tick += (_, _) =>
            {
                if (_trackedProcessHandle == IntPtr.Zero
                    || !NativeMethods.GetExitCodeProcess(_trackedProcessHandle, out uint code)
                    || code != NativeMethods.STILL_ACTIVE)
                {
                    OnTrackedGameExited(restorePreset: true);
                }
            };
            _antiCheatExitPoll.Start();
        }
    }

    private void OnTrackedGameExited(bool restorePreset)
    {
        if (_trackedPid == 0) return;
        ClearTrackedGame();

        if (restorePreset && !_disposed && _config.Enabled && EqualizerApoManager.EqFileExists(EqChannel.Game))
            EqualizerApoManager.ApplyPreset(EqChannel.Game, _config.IdlePreset);

        ActiveGameChanged?.Invoke(this, null);
    }

    private void ClearTrackedGame()
    {
        _antiCheatExitPoll?.Stop();
        _antiCheatExitPoll = null;

        _registeredWait?.Unregister(null);
        _registeredWait = null;

        if (_trackedWaitHandle is not null)
        {
            _trackedWaitHandle.Dispose();
            _trackedWaitHandle = null;
            _trackedProcessHandle = IntPtr.Zero;
        }
        else if (_trackedProcessHandle != IntPtr.Zero)
        {
            NativeMethods.CloseHandle(_trackedProcessHandle);
            _trackedProcessHandle = IntPtr.Zero;
        }

        _trackedPid = 0;
        _trackedGameName = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopHook();
        ClearTrackedGame();
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(IntPtr processHandle)
        {
            SafeWaitHandle = new SafeWaitHandle(processHandle, ownsHandle: true);
        }
    }
}
