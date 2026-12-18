using System.Diagnostics;
using System.IO;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Routines.Core.Engine;
using Routines.Windows.Interop;

namespace Routines.Windows.Sensors;

/// <summary>
/// Combines Windows OS events (Power, Session, Display, Brightness WMI events, FileSystemWatcher)
/// with lightweight change-detection sampling for sensors lacking clean push APIs.
/// </summary>
public sealed class WindowsSensorMonitor : IDisposable
{
    private readonly AutomationOrchestrator _orchestrator;
    private readonly Services.LenovoBridgeClient _lenovoBridge;
    private readonly string _downloadsPath;

    private FileSystemWatcher? _downloadsWatcher;
    private ManagementEventWatcher? _brightnessWatcher;
    private CancellationTokenSource? _cts;
    private bool _sessionLocked;
    private string? _lastDownloadExt;
    private string? _lastDownloadPath;
    private DateTimeOffset _lastEngineBrightnessWriteUtc = DateTimeOffset.MinValue;

    public WindowsSensorMonitor(AutomationOrchestrator orchestrator, Services.LenovoBridgeClient lenovoBridge)
    {
        _orchestrator = orchestrator;
        _lenovoBridge = lenovoBridge;
        _downloadsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    public void NotifyEngineAdjustedBrightness() => _lastEngineBrightnessWriteUtc = DateTimeOffset.UtcNow;

    public void Start()
    {
        _cts = new CancellationTokenSource();
        SystemEvents.PowerModeChanged += OnPowerOrDisplayChanged;
        SystemEvents.DisplaySettingsChanged += OnPowerOrDisplayChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;

        StartBrightnessWatcher();
        StartDownloadsWatcher();

        _ = Task.Run(() => RunSensorLoopAsync(_cts.Token));
    }

    private void OnPowerOrDisplayChanged(object? sender, EventArgs e)
    {
        _ = Task.Run(async () => await PollAndPushAsync(CancellationToken.None));
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        _sessionLocked = e.Reason switch
        {
            SessionSwitchReason.SessionLock => true,
            SessionSwitchReason.SessionUnlock => false,
            _ => _sessionLocked
        };
        _ = Task.Run(async () => await PollAndPushAsync(CancellationToken.None));
    }

    private void StartBrightnessWatcher()
    {
        try
        {
            _brightnessWatcher = new ManagementEventWatcher(@"root\wmi", "SELECT * FROM WmiMonitorBrightnessEvent");
            _brightnessWatcher.EventArrived += async (_, _) =>
            {
                // Ignore brightness event triggered directly by our own executor within 1.5s
                if ((DateTimeOffset.UtcNow - _lastEngineBrightnessWriteUtc).TotalMilliseconds > 1500)
                {
                    await _orchestrator.StateStack.MarkManualOverrideAsync("display.brightness");
                }
                await PollAndPushAsync(CancellationToken.None);
            };
            _brightnessWatcher.Start();
        }
        catch
        {
            // Non-fatal if WMI event subscription is unavailable on external monitor-only setup
        }
    }

    private void StartDownloadsWatcher()
    {
        if (!Directory.Exists(_downloadsPath)) return;
        _downloadsWatcher = new FileSystemWatcher(_downloadsPath)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime
        };
        _downloadsWatcher.Created += (_, e) => HandleNewDownload(e.FullPath);
        _downloadsWatcher.Renamed += (_, e) => HandleNewDownload(e.FullPath);
        _downloadsWatcher.EnableRaisingEvents = true;
    }

    private void HandleNewDownload(string fullPath)
    {
        var ext = Path.GetExtension(fullPath).ToLowerInvariant();
        if (string.IsNullOrEmpty(ext) || ext is ".crdownload" or ".tmp" or ".part")
            return;

        _lastDownloadExt = ext;
        _lastDownloadPath = fullPath;
        _ = Task.Run(async () =>
        {
            await Task.Delay(1000);
            await PollAndPushAsync(CancellationToken.None);
        });
    }

    private async Task RunSensorLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await PollAndPushAsync(ct);
            }
            catch
            {
                // Keep monitor resilient across transient sleep/wake states
            }
            await Task.Delay(1500, ct);
        }
    }

    public async Task PollAndPushAsync(CancellationToken ct)
    {
        var power = SystemInformation.PowerStatus;
        var (fgProc, isFullscreen) = ReadForegroundApp();
        var (refreshRate, externalCount) = ReadDisplayMetrics();
        var brightness = ReadBrightness();
        var ssid = ReadWifiSsid();
        var idleSeconds = ReadIdleSeconds();
        var micInUse = IsConsentCapabilityActive("microphone");
        var camInUse = IsConsentCapabilityActive("webcam");
        var btConnected = NativeMethods.GetConnectedBluetoothDevices();
        var runningProcs = ReadRunningProcesses();

        var patch = new Dictionary<string, object?>
        {
            ["power.ac_connected"] = power.PowerLineStatus == PowerLineStatus.Online,
            ["power.battery_percent"] = Math.Clamp((int)Math.Round(power.BatteryLifePercent * 100), 0, 100),
            ["power.battery_saver"] = (power.BatteryChargeStatus & BatteryChargeStatus.Low) != 0,
            ["power.session_locked"] = _sessionLocked,
            ["power.idle_seconds"] = idleSeconds,
            ["network.connected"] = NetworkInterface.GetIsNetworkAvailable(),
            ["network.wifi_ssid"] = ssid,
            ["bluetooth.connected_devices"] = btConnected,
            ["display.external_count"] = externalCount,
            ["display.brightness"] = brightness,
            ["display.refresh_rate"] = refreshRate,
            ["app.foreground_process"] = fgProc,
            ["app.foreground_fullscreen"] = isFullscreen,
            ["app.running_processes"] = runningProcs,
            ["audio.mic_in_use"] = micInUse,
            ["audio.camera_in_use"] = camInUse,
            ["audio.default_output_name"] = CoreAudioInterop.GetDefaultOutputFriendlyName() ?? "",
            ["time.hhmm"] = DateTime.Now.ToString("HH:mm"),
            ["time.weekday"] = DateTime.Now.ToString("ddd"),
            ["files.downloads_new_ext"] = _lastDownloadExt,
            ["files.downloads_new_path"] = _lastDownloadPath
        };

        var lenovoState = await _lenovoBridge.SendAsync("get_state", null, ct);
        if (lenovoState.Ok && lenovoState.Data is not null)
        {
            if (lenovoState.Data.TryGetValue("thermal_mode", out var tm)) patch["lenovo.thermal_mode"] = tm?.ToString();
            if (lenovoState.Data.TryGetValue("conservation_mode", out var cm)) patch["lenovo.conservation_mode"] = cm;
            if (lenovoState.Data.TryGetValue("cpu_temp_c", out var ctVal)) patch["lenovo.cpu_temp_c"] = ctVal;
            if (lenovoState.Data.TryGetValue("gpu_temp_c", out var gtVal)) patch["lenovo.gpu_temp_c"] = gtVal;
        }

        await _orchestrator.UpdateSensorsAsync(patch, ct);
    }

    private static (string ProcessName, bool Fullscreen) ReadForegroundApp()
    {
        var hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return ("", false);

        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        var procName = "";
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            procName = proc.ProcessName;
        }
        catch { }

        bool fullscreen = false;
        if (NativeMethods.GetWindowRect(hwnd, out var rect))
        {
            var monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
            if (NativeMethods.GetMonitorInfo(monitor, ref mi))
            {
                fullscreen = rect.Left <= mi.rcMonitor.Left &&
                             rect.Top <= mi.rcMonitor.Top &&
                             rect.Right >= mi.rcMonitor.Right &&
                             rect.Bottom >= mi.rcMonitor.Bottom;
            }
        }
        return (procName, fullscreen);
    }

    private static string[] ReadRunningProcesses()
    {
        try
        {
            return Process.GetProcesses()
                .Select(p => p.ProcessName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static (int RefreshRate, int ExternalCount) ReadDisplayMetrics()
    {
        var screens = Screen.AllScreens;
        int external = Math.Max(0, screens.Length - 1);
        var dm = new NativeMethods.DEVMODEW { dmSize = (ushort)Marshal.SizeOf<NativeMethods.DEVMODEW>() };
        int hz = NativeMethods.EnumDisplaySettingsW(null, NativeMethods.ENUM_CURRENT_SETTINGS, ref dm)
            ? (int)dm.dmDisplayFrequency
            : 60;
        return (hz, external);
    }

    public static int ReadBrightness()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
            foreach (ManagementObject obj in searcher.Get())
                return Convert.ToInt32(obj["CurrentBrightness"]);
        }
        catch { }
        return 50;
    }

    private static int ReadIdleSeconds()
    {
        var lii = new NativeMethods.LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<NativeMethods.LASTINPUTINFO>() };
        if (!NativeMethods.GetLastInputInfo(ref lii)) return 0;
        var idleMs = unchecked((uint)Environment.TickCount - lii.dwTime);
        return (int)(idleMs / 1000);
    }

    private static bool IsConsentCapabilityActive(string capability)
    {
        var baseKeyPath = $@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\{capability}";
        using var baseKey = Registry.CurrentUser.OpenSubKey(baseKeyPath);
        if (baseKey is null) return false;

        foreach (var subName in baseKey.GetSubKeyNames())
        {
            if (subName.Equals("NonPackaged", StringComparison.OrdinalIgnoreCase))
            {
                using var nonPkg = baseKey.OpenSubKey(subName);
                if (nonPkg is null) continue;
                foreach (var appKeyName in nonPkg.GetSubKeyNames())
                {
                    using var appKey = nonPkg.OpenSubKey(appKeyName);
                    if (IsActiveSession(appKey)) return true;
                }
            }
            else
            {
                using var subKey = baseKey.OpenSubKey(subName);
                if (IsActiveSession(subKey)) return true;
            }
        }
        return false;

        static bool IsActiveSession(RegistryKey? key)
        {
            if (key is null) return false;
            var start = key.GetValue("LastUsedTimeStart") as long? ?? 0;
            var stop = key.GetValue("LastUsedTimeStop") as long? ?? -1;
            return start > 0 && stop == 0;
        }
    }

    private static string ReadWifiSsid()
    {
        try
        {
            var psi = new ProcessStartInfo("netsh", "wlan show interfaces")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            var output = proc?.StandardOutput.ReadToEnd() ?? "";
            proc?.WaitForExit(1000);
            var match = Regex.Match(output, @"^\s*SSID\s*:\s*(.+)$", RegexOptions.Multiline);
            return match.Success ? match.Groups[1].Value.Trim() : "";
        }
        catch
        {
            return "";
        }
    }

    public void Dispose()
    {
        SystemEvents.PowerModeChanged -= OnPowerOrDisplayChanged;
        SystemEvents.DisplaySettingsChanged -= OnPowerOrDisplayChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _brightnessWatcher?.Dispose();
        _downloadsWatcher?.Dispose();
        _cts?.Cancel();
        _cts?.Dispose();
    }
}
