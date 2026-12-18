using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using Routines.Core.Engine;
using Routines.Core.Models;
using Routines.Windows.Interop;
using Routines.Windows.Sensors;
using Routines.Windows.Services;

namespace Routines.Windows.Executors;

public sealed class WindowsActionExecutor : IActionExecutor
{
    private static readonly Guid PowerEfficiencyGuid = new("961cc777-2547-4f9d-8174-7d86181b8a7a");
    private static readonly Guid PowerBalancedGuid = Guid.Empty;
    private static readonly Guid PowerPerformanceGuid = new("ded574b5-45a0-4f42-8737-46345c09c238");

    private static readonly HashSet<string> SupportedActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "display.brightness",
        "display.refresh_rate",
        "audio.master_volume",
        "audio.default_output",
        "audio.media_pause",
        "power.mode",
        "power.lock",
        "system.dark_mode",
        "system.dnd",
        "system.toast",
        "system.shell",
        "app.launch",
        "app.focus",
        "app.wait",
        "app.close",
        "input.hotkey",
        "input.type",
        "ui.click_element",
        "files.organize_downloads",
        "lenovo.thermal_mode",
        "lenovo.conservation_mode",
        "lenovo.keyboard_light",
        "lenovo.winkey_lock",
        "lenovo.touchpad_enabled"
    };

    private readonly LenovoBridgeClient _lenovo;
    private readonly Action<string, string> _toastSink;
    private readonly Action? _onBrightnessWritten;

    public WindowsActionExecutor(
        LenovoBridgeClient lenovo,
        Action<string, string> toastSink,
        Action? onBrightnessWritten = null)
    {
        _lenovo = lenovo;
        _toastSink = toastSink;
        _onBrightnessWritten = onBrightnessWritten;
    }

    public bool CanHandle(string actionName) => SupportedActions.Contains(actionName);

    public async Task<JsonElement?> ReadCurrentStateAsync(string resourceKey, string actionName, CancellationToken ct = default)
    {
        switch (actionName)
        {
            case "display.brightness":
                return JsonSerializer.SerializeToElement(new { level = WindowsSensorMonitor.ReadBrightness() });
            case "display.refresh_rate":
            {
                var dm = new NativeMethods.DEVMODEW { dmSize = (ushort)Marshal.SizeOf<NativeMethods.DEVMODEW>() };
                var hz = NativeMethods.EnumDisplaySettingsW(null, NativeMethods.ENUM_CURRENT_SETTINGS, ref dm) ? (int)dm.dmDisplayFrequency : 60;
                return JsonSerializer.SerializeToElement(new { hz });
            }
            case "audio.master_volume":
            {
                var (lvl, muted) = CoreAudioInterop.GetMasterVolume();
                return JsonSerializer.SerializeToElement(new { level = lvl, muted });
            }
            case "audio.default_output":
                return JsonSerializer.SerializeToElement(new { match = CoreAudioInterop.GetDefaultOutputFriendlyName() ?? "" });
            case "power.mode":
                return JsonSerializer.SerializeToElement(new { mode = ReadPowerMode() });
            case "system.dark_mode":
                return JsonSerializer.SerializeToElement(new { enabled = ReadDarkMode() });
            case "system.dnd":
                return JsonSerializer.SerializeToElement(new { enabled = ReadDndEnabled() });
            case "lenovo.thermal_mode":
            case "lenovo.conservation_mode":
            case "lenovo.keyboard_light":
            case "lenovo.winkey_lock":
            case "lenovo.touchpad_enabled":
            {
                var state = await _lenovo.SendAsync("get_state", null, ct);
                if (!state.Ok || state.Data is null) return null;
                return actionName switch
                {
                    "lenovo.thermal_mode" => JsonSerializer.SerializeToElement(new { mode = state.Data.GetValueOrDefault("thermal_mode")?.ToString() ?? "balanced" }),
                    "lenovo.conservation_mode" => JsonSerializer.SerializeToElement(new { enabled = Convert.ToBoolean(state.Data.GetValueOrDefault("conservation_mode") ?? false) }),
                    "lenovo.keyboard_light" => JsonSerializer.SerializeToElement(new { level = Convert.ToInt32(state.Data.GetValueOrDefault("keyboard_light") ?? 0) }),
                    "lenovo.winkey_lock" => JsonSerializer.SerializeToElement(new { locked = Convert.ToBoolean(state.Data.GetValueOrDefault("winkey_locked") ?? false) }),
                    "lenovo.touchpad_enabled" => JsonSerializer.SerializeToElement(new { enabled = Convert.ToBoolean(state.Data.GetValueOrDefault("touchpad_enabled") ?? true) }),
                    _ => null
                };
            }
            default:
                return null;
        }
    }

    public async Task<ActionExecutionResult> ExecuteAsync(ActionStep step, IReadOnlyDictionary<string, object?> variables, CancellationToken ct = default)
        => await ApplyValuesAsync(step.Action, step.Params, ct);

    public async Task<bool> RevertAsync(string resourceKey, string actionName, JsonElement targetValue, CancellationToken ct = default)
    {
        var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(targetValue.GetRawText()) ?? new();
        var res = await ApplyValuesAsync(actionName, dict, ct);
        return res.Success;
    }

    private async Task<ActionExecutionResult> ApplyValuesAsync(string actionName, IReadOnlyDictionary<string, JsonElement> p, CancellationToken ct)
    {
        try
        {
            switch (actionName)
            {
                case "display.brightness":
                {
                    var level = Math.Clamp(GetInt(p, "level", 60), 0, 100);
                    _onBrightnessWritten?.Invoke();
                    SetBrightness(level);
                    return new ActionExecutionResult(true, $"Brightness -> {level}%");
                }
                case "display.refresh_rate":
                {
                    var hz = GetInt(p, "hz", 60);
                    var ok = SetRefreshRate(hz);
                    return new ActionExecutionResult(ok, ok ? $"Refresh rate -> {hz}Hz" : $"Display did not accept {hz}Hz");
                }
                case "audio.master_volume":
                {
                    var lvl = GetInt(p, "level", 40);
                    bool? muted = p.ContainsKey("muted") ? GetBool(p, "muted", false) : null;
                    CoreAudioInterop.SetMasterVolume(lvl, muted);
                    return new ActionExecutionResult(true, $"Master volume -> {lvl}%");
                }
                case "audio.default_output":
                {
                    var match = GetString(p, "match", "");
                    var ok = !string.IsNullOrEmpty(match) && CoreAudioInterop.SwitchDefaultOutputBySubstring(match, out var selected);
                    return new ActionExecutionResult(ok, ok ? $"Default audio -> {match}" : $"Audio output matching '{match}' not found");
                }
                case "audio.media_pause":
                {
                    NativeMethods.keybd_event(NativeMethods.VK_MEDIA_PLAY_PAUSE, 0, NativeMethods.KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
                    NativeMethods.keybd_event(NativeMethods.VK_MEDIA_PLAY_PAUSE, 0, NativeMethods.KEYEVENTF_EXTENDEDKEY | NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
                    return new ActionExecutionResult(true, "Sent media play/pause");
                }
                case "power.mode":
                {
                    var mode = GetString(p, "mode", "balanced").ToLowerInvariant();
                    var guid = mode switch
                    {
                        "efficiency" => PowerEfficiencyGuid,
                        "performance" => PowerPerformanceGuid,
                        _ => PowerBalancedGuid
                    };
                    var status = NativeMethods.PowerSetActiveOverlayScheme(ref guid);
                    return new ActionExecutionResult(status == 0, $"Power overlay -> {mode} (code={status})");
                }
                case "power.lock":
                {
                    var ok = NativeMethods.LockWorkStation();
                    return new ActionExecutionResult(ok, ok ? "Workstation locked" : "Failed to lock workstation");
                }
                case "system.dark_mode":
                {
                    var enabled = GetBool(p, "enabled", true);
                    SetDarkMode(enabled);
                    return new ActionExecutionResult(true, $"Dark Mode -> {(enabled ? "On" : "Off")}");
                }
                case "system.dnd":
                {
                    var enabled = GetBool(p, "enabled", true);
                    SetDndEnabled(enabled);
                    return new ActionExecutionResult(true, $"Do Not Disturb -> {(enabled ? "On" : "Off")}");
                }
                case "system.toast":
                {
                    var title = GetString(p, "title", "Routines");
                    var body = GetString(p, "body", "");
                    _toastSink(title, body);
                    return new ActionExecutionResult(true, $"Toast shown: {title}");
                }
                case "app.launch":
                {
                    var target = GetString(p, "target", "");
                    var args = GetString(p, "args", "");
                    if (string.IsNullOrWhiteSpace(target))
                        return new ActionExecutionResult(false, "Missing target");
                    var resolved = ResolveLaunchTarget(target);
                    if (Directory.Exists(resolved) && string.IsNullOrWhiteSpace(args))
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{resolved}\"") { UseShellExecute = true });
                        return new ActionExecutionResult(true, $"Opened folder {resolved}");
                    }
                    Process.Start(new ProcessStartInfo(resolved, args) { UseShellExecute = true });
                    return new ActionExecutionResult(true, $"Launched {resolved} {args}".Trim());
                }
                case "app.focus":
                {
                    var proc = GetString(p, "process", "");
                    var ok = !string.IsNullOrWhiteSpace(proc) && InputAndUiHelper.FocusProcessWindow(proc);
                    return new ActionExecutionResult(ok, ok ? $"Focused {proc}" : $"Window for '{proc}' not found");
                }
                case "app.wait":
                {
                    var ms = Math.Clamp(GetInt(p, "ms", 1000), 50, 30_000);
                    await Task.Delay(ms, ct);
                    return new ActionExecutionResult(true, $"Waited {ms}ms");
                }
                case "input.hotkey":
                {
                    var keys = GetString(p, "keys", "");
                    var ok = !string.IsNullOrWhiteSpace(keys) && InputAndUiHelper.SendHotkeyChord(keys);
                    return new ActionExecutionResult(ok, ok ? $"Sent hotkey '{keys}'" : $"Invalid hotkey '{keys}'");
                }
                case "input.type":
                {
                    var text = GetString(p, "text", "");
                    var submit = GetBool(p, "submit", false);
                    InputAndUiHelper.SendText(text, submit);
                    return new ActionExecutionResult(true, $"Typed {text.Length} char(s)" + (submit ? " + Enter" : ""));
                }
                case "ui.click_element":
                {
                    var proc = GetString(p, "process", "");
                    var name = GetString(p, "name", "");
                    var value = p.ContainsKey("value") ? GetString(p, "value", "") : null;
                    if (string.IsNullOrWhiteSpace(name))
                        return new ActionExecutionResult(false, "Missing UI element name");
                    var (ok, msg) = InputAndUiHelper.ClickOrFillElement(proc, name, value);
                    return new ActionExecutionResult(ok, msg);
                }
                case "system.shell":
                {
                    var cmd = GetString(p, "command", "");
                    if (string.IsNullOrWhiteSpace(cmd))
                        return new ActionExecutionResult(false, "Missing shell command");
                    var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -Command \"{cmd.Replace("\"", "\\\"")}\"")
                    {
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using var proc = Process.Start(psi)!;
                    var stdout = await proc.StandardOutput.ReadToEndAsync(ct);
                    var stderr = await proc.StandardError.ReadToEndAsync(ct);
                    await proc.WaitForExitAsync(ct);
                    var output = string.IsNullOrWhiteSpace(stdout) ? stderr.Trim() : stdout.Trim();
                    return new ActionExecutionResult(proc.ExitCode == 0,
                        proc.ExitCode == 0 ? (output.Length > 0 ? output : "Shell command succeeded") : $"Exit {proc.ExitCode}: {stderr.Trim()}",
                        OutputVariable: output);
                }
                case "app.close":
                {
                    var procName = Path.GetFileNameWithoutExtension(GetString(p, "process", ""));
                    var procs = Process.GetProcessesByName(procName);
                    foreach (var pr in procs)
                    {
                        if (!pr.CloseMainWindow())
                            pr.Kill(entireProcessTree: false);
                    }
                    return new ActionExecutionResult(true, $"Closed {procs.Length} instance(s) of {procName}");
                }
                case "files.organize_downloads":
                {
                    var dryRun = GetBool(p, "dry_run", false);
                    var moved = OrganizeDownloads(dryRun);
                    return new ActionExecutionResult(true, $"{(dryRun ? "Dry-run would sort" : "Sorted")} {moved} file(s) in Downloads", OutputVariable: moved);
                }
                case "lenovo.thermal_mode":
                {
                    var res = await _lenovo.SendAsync("set_thermal_mode", GetString(p, "mode", "balanced"), ct);
                    return new ActionExecutionResult(res.Ok, res.Message);
                }
                case "lenovo.conservation_mode":
                {
                    var res = await _lenovo.SendAsync("set_conservation_mode", GetBool(p, "enabled", true).ToString(), ct);
                    return new ActionExecutionResult(res.Ok, res.Message);
                }
                case "lenovo.keyboard_light":
                {
                    var res = await _lenovo.SendAsync("set_keyboard_light", GetInt(p, "level", 1).ToString(), ct);
                    return new ActionExecutionResult(res.Ok, res.Message);
                }
                case "lenovo.winkey_lock":
                {
                    var res = await _lenovo.SendAsync("set_winkey_lock", GetBool(p, "locked", true).ToString(), ct);
                    return new ActionExecutionResult(res.Ok, res.Message);
                }
                case "lenovo.touchpad_enabled":
                {
                    var res = await _lenovo.SendAsync("set_touchpad_enabled", GetBool(p, "enabled", true).ToString(), ct);
                    return new ActionExecutionResult(res.Ok, res.Message);
                }
                default:
                    return new ActionExecutionResult(false, $"Unsupported action '{actionName}'");
            }
        }
        catch (Exception ex)
        {
            return new ActionExecutionResult(false, $"{actionName} error: {ex.Message}");
        }
    }

    private static void SetBrightness(int level)
    {
        using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM WmiMonitorBrightnessMethods");
        foreach (ManagementObject mObj in searcher.Get())
        {
            mObj.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, (byte)level });
        }
    }

    private static bool SetRefreshRate(int hz)
    {
        var dm = new NativeMethods.DEVMODEW { dmSize = (ushort)Marshal.SizeOf<NativeMethods.DEVMODEW>() };
        if (!NativeMethods.EnumDisplaySettingsW(null, NativeMethods.ENUM_CURRENT_SETTINGS, ref dm))
            return false;

        dm.dmDisplayFrequency = (uint)hz;
        dm.dmFields |= NativeMethods.DM_DISPLAYFREQUENCY;
        return NativeMethods.ChangeDisplaySettingsExW(null, ref dm, IntPtr.Zero, NativeMethods.CDS_UPDATEREGISTRY, IntPtr.Zero)
            == NativeMethods.DISP_CHANGE_SUCCESSFUL;
    }

    private static string ReadPowerMode()
    {
        if (NativeMethods.PowerGetActualOverlayScheme(out var guid) != 0) return "balanced";
        if (guid == PowerEfficiencyGuid) return "efficiency";
        if (guid == PowerPerformanceGuid) return "performance";
        return "balanced";
    }

    private static bool ReadDarkMode()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return (key?.GetValue("AppsUseLightTheme") as int? ?? 1) == 0;
    }

    private static void SetDarkMode(bool enabled)
    {
        var val = enabled ? 0 : 1;
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        key.SetValue("AppsUseLightTheme", val, RegistryValueKind.DWord);
        key.SetValue("SystemUsesLightTheme", val, RegistryValueKind.DWord);
        NativeMethods.SendMessageTimeout(NativeMethods.HWND_BROADCAST, NativeMethods.WM_SETTINGCHANGE, UIntPtr.Zero, "ImmersiveColorSet",
            NativeMethods.SMTO_ABORTIFHUNG, 500, out _);
    }

    private static bool ReadDndEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings");
        return (key?.GetValue("NOC_GLOBAL_SETTING_TOASTS_ENABLED") as int? ?? 1) == 0;
    }

    private static void SetDndEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings");
        key.SetValue("NOC_GLOBAL_SETTING_TOASTS_ENABLED", enabled ? 0 : 1, RegistryValueKind.DWord);
    }

    private static int OrganizeDownloads(bool dryRun)
    {
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (!Directory.Exists(downloads)) return 0;

        var buckets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".pdf"] = "Documents", [".docx"] = "Documents", [".xlsx"] = "Documents", [".pptx"] = "Documents", [".txt"] = "Documents",
            [".zip"] = "Archives", [".7z"] = "Archives", [".rar"] = "Archives", [".tar"] = "Archives", [".gz"] = "Archives",
            [".exe"] = "Installers", [".msi"] = "Installers", [".msix"] = "Installers",
            [".png"] = "Media", [".jpg"] = "Media", [".jpeg"] = "Media", [".webp"] = "Media", [".mp4"] = "Media", [".mp3"] = "Media"
        };

        int count = 0;
        foreach (var file in Directory.EnumerateFiles(downloads))
        {
            var ext = Path.GetExtension(file);
            if (!buckets.TryGetValue(ext, out var folder)) continue;
            var destDir = Path.Combine(downloads, folder);
            var destPath = Path.Combine(destDir, Path.GetFileName(file));
            if (File.Exists(destPath)) continue;
            if (!dryRun)
            {
                Directory.CreateDirectory(destDir);
                File.Move(file, destPath);
            }
            count++;
        }
        return count;
    }

    private static string ResolveLaunchTarget(string rawTarget)
    {
        var t = rawTarget.Trim().Trim('"');
        if (Uri.TryCreate(t, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            return t;
        if (File.Exists(t) || Directory.Exists(t))
            return t;

        var localPrograms = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
        var aliases = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["antigravity"] = [Path.Combine(localPrograms, "antigravity", "Antigravity.exe")],
            ["antigravity ide"] = [Path.Combine(localPrograms, "antigravity", "Antigravity.exe")],
            ["vscode"] = [Path.Combine(localPrograms, "Microsoft VS Code", "Code.exe"), "code"],
            ["vs code"] = [Path.Combine(localPrograms, "Microsoft VS Code", "Code.exe"), "code"],
            ["code"] = [Path.Combine(localPrograms, "Microsoft VS Code", "Code.exe"), "code"],
            ["arduino"] = [Path.Combine(localPrograms, "Arduino IDE", "Arduino IDE.exe")],
            ["arduino ide"] = [Path.Combine(localPrograms, "Arduino IDE", "Arduino IDE.exe")],
            ["chrome"] = [@"C:\Program Files\Google\Chrome\Application\chrome.exe", "chrome.exe"],
            ["edge"] = [@"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", "msedge.exe"],
            ["terminal"] = ["wt.exe"],
            ["explorer"] = ["explorer.exe"],
            ["notepad"] = ["notepad.exe"],
            ["spotify"] = [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Spotify", "Spotify.exe"), "spotify:"]
        };

        if (aliases.TryGetValue(t, out var candidates))
        {
            foreach (var c in candidates)
            {
                if (!c.Contains('\\') || File.Exists(c)) return c;
            }
        }
        return t;
    }

    private static int GetInt(IReadOnlyDictionary<string, JsonElement> p, string k, int fallback) =>
        p.TryGetValue(k, out var el) && el.TryGetInt32(out var v) ? v : fallback;

    private static bool GetBool(IReadOnlyDictionary<string, JsonElement> p, string k, bool fallback) =>
        p.TryGetValue(k, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False ? el.GetBoolean() : fallback;

    private static string GetString(IReadOnlyDictionary<string, JsonElement> p, string k, string fallback) =>
        p.TryGetValue(k, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? fallback : fallback;
}
