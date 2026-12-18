using System.Diagnostics;
using System.IO.Pipes;
using System.Management;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Routines.LenovoBridge;

// Elevated helper exposing allowlisted Lenovo LOQ WMI methods over an ACL-protected Named Pipe.
const string PipeName = "RoutinesLenovoBridge";

if (args.Length > 0 && args[0].Equals("--install-task", StringComparison.OrdinalIgnoreCase))
{
    InstallScheduledTask();
    return;
}

if (!IsElevated())
{
    Console.Error.WriteLine("Routines.LenovoBridge must run elevated (use --install-task to register a zero-UAC logon task).");
    Environment.ExitCode = 1;
    return;
}

Console.WriteLine($"[LenovoBridge] Listening on \\\\.\\pipe\\{PipeName}");
var wmi = new LenovoWmiController();

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

while (!cts.IsCancellationRequested)
{
    try
    {
        var pipeSecurity = CreatePipeSecurity();
        await using var server = NamedPipeServerStreamAcl.Create(
            PipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            4096,
            4096,
            pipeSecurity);

        await server.WaitForConnectionAsync(cts.Token);
        using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
        await using var writer = new StreamWriter(server, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };

        var line = await reader.ReadLineAsync(cts.Token);
        if (!string.IsNullOrWhiteSpace(line))
        {
            var req = JsonSerializer.Deserialize<BridgeRequest>(line);
            var resp = req is null
                ? new BridgeResponse(false, "Invalid JSON request")
                : wmi.Handle(req);
            await writer.WriteLineAsync(JsonSerializer.Serialize(resp));
        }
    }
    catch (OperationCanceledException)
    {
        break;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[LenovoBridge] Pipe error: {ex.Message}");
        await Task.Delay(500, cts.Token);
    }
}

static bool IsElevated()
{
    using var id = WindowsIdentity.GetCurrent();
    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
}

static PipeSecurity CreatePipeSecurity()
{
    var ps = new PipeSecurity();
    var currentUser = WindowsIdentity.GetCurrent().User;
    if (currentUser is not null)
        ps.AddAccessRule(new PipeAccessRule(currentUser, PipeAccessRights.ReadWrite, AccessControlType.Allow));
    ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
    ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
    return ps;
}

static void InstallScheduledTask()
{
    var exePath = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot resolve executable path.");
    var userName = WindowsIdentity.GetCurrent().Name;
    var xml = $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <Principals>
            <Principal id="Author">
              <UserId>{userName}</UserId>
              <LogonType>InteractiveToken</LogonType>
              <RunLevel>HighestAvailable</RunLevel>
            </Principal>
          </Principals>
          <Triggers>
            <LogonTrigger><Enabled>true</Enabled></LogonTrigger>
          </Triggers>
          <Settings>
            <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <AllowHardTerminate>true</AllowHardTerminate>
            <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
          </Settings>
          <Actions Context="Author">
            <Exec><Command>"{exePath}"</Command></Exec>
          </Actions>
        </Task>
        """;

    var xmlPath = Path.Combine(Path.GetTempPath(), "RoutinesLenovoBridgeTask.xml");
    File.WriteAllText(xmlPath, xml, Encoding.Unicode);
    var psi = new ProcessStartInfo("schtasks.exe", $"/Create /TN \"RoutinesLenovoBridge\" /XML \"{xmlPath}\" /F")
    {
        UseShellExecute = true,
        Verb = "runas"
    };
    var proc = Process.Start(psi);
    proc?.WaitForExit();
    if (proc?.ExitCode == 0)
    {
        Process.Start(new ProcessStartInfo("schtasks.exe", "/Run /TN \"RoutinesLenovoBridge\"") { UseShellExecute = true, Verb = "runas" })?.WaitForExit();
        Console.WriteLine("Scheduled task RoutinesLenovoBridge installed and started.");
    }
}

internal sealed class LenovoWmiController
{
    private const string WmiScope = @"root\wmi";

    public BridgeResponse Handle(BridgeRequest req)
    {
        try
        {
            return req.Command switch
            {
                "get_state" => GetHardwareState(),
                "set_thermal_mode" => SetThermalMode(req.Value ?? "balanced"),
                "set_conservation_mode" => SetConservationMode(bool.TryParse(req.Value, out var b) && b),
                "set_keyboard_light" => SetKeyboardLight(int.TryParse(req.Value, out var lvl) ? lvl : 1),
                "set_winkey_lock" => SetGameZoneInt("SetWinKeyStatus", bool.TryParse(req.Value, out var l) && l ? 1 : 0, "Win-Key Lock"),
                "set_touchpad_enabled" => SetGameZoneInt("SetTPStatus", bool.TryParse(req.Value, out var tp) && tp ? 1 : 0, "Touchpad"),
                _ => new BridgeResponse(false, $"Unknown command '{req.Command}'")
            };
        }
        catch (Exception ex)
        {
            return new BridgeResponse(false, ex.Message);
        }
    }

    private BridgeResponse GetHardwareState()
    {
        var data = new Dictionary<string, object?>
        {
            ["thermal_mode"] = MapThermalModeFromInt(GetGameZoneInt("GetSmartFanMode") ?? GetGameZoneInt("GetThermalMode")),
            ["conservation_mode"] = (GetGameZoneInt("GetPowerChargeMode") ?? 0) == 1,
            ["keyboard_light"] = GetGameZoneInt("GetKeyboardLight") ?? 0,
            ["winkey_locked"] = (GetGameZoneInt("GetWinKeyStatus") ?? 0) == 1,
            ["touchpad_enabled"] = (GetGameZoneInt("GetTPStatus") ?? 1) == 1,
            ["cpu_temp_c"] = GetGameZoneInt("GetCPUTemp"),
            ["gpu_temp_c"] = GetGameZoneInt("GetGPUTemp")
        };
        return new BridgeResponse(true, "OK", data);
    }

    private BridgeResponse SetThermalMode(string mode)
    {
        var normalized = mode.Trim().ToLowerInvariant();
        var code = normalized switch
        {
            "quiet" => 1,
            "balanced" => 2,
            "performance" => 3,
            _ => 2
        };
        return SetGameZoneInt("SetSmartFanMode", code, $"Thermal mode -> {normalized}");
    }

    private BridgeResponse SetConservationMode(bool enabled)
    {
        // Standard Lenovo ACPI Feature ID 0x03 (Conservation Mode) via LENOVO_OTHER_METHOD.SetFeatureValue
        // Value 1 = Conservation ON (80% cap), 0 = OFF. Fallback checks battery charge mode.
        using var instance = GetFirstInstance("LENOVO_OTHER_METHOD");
        if (instance is null)
            return new BridgeResponse(false, "LENOVO_OTHER_METHOD WMI instance unavailable");

        using var inParams = instance.GetMethodParameters("SetFeatureValue");
        inParams["IDs"] = (uint)0x03000001; // Conservation toggle capability ID on Lenovo Vantage/Legion/LOQ
        inParams["value"] = (uint)(enabled ? 1 : 0);
        instance.InvokeMethod("SetFeatureValue", inParams, null);
        return new BridgeResponse(true, $"Battery Conservation Mode -> {(enabled ? "ON (80% cap)" : "OFF")}");
    }

    private BridgeResponse SetKeyboardLight(int level)
    {
        var clamped = Math.Clamp(level, 0, 2);
        return SetGameZoneInt("SetKeyboardLight", clamped, $"Keyboard light -> {clamped}");
    }

    private static string MapThermalModeFromInt(int? val) => val switch
    {
        1 => "quiet",
        2 => "balanced",
        3 => "performance",
        _ => "balanced"
    };

    private static int? GetGameZoneInt(string methodName)
    {
        try
        {
            using var instance = GetFirstInstance("LENOVO_GAMEZONE_DATA");
            if (instance is null) return null;
            using var outParams = instance.InvokeMethod(methodName, null, null);
            return outParams?["Data"] is null ? null : Convert.ToInt32(outParams["Data"]);
        }
        catch
        {
            return null;
        }
    }

    private static BridgeResponse SetGameZoneInt(string methodName, int dataValue, string label)
    {
        using var instance = GetFirstInstance("LENOVO_GAMEZONE_DATA");
        if (instance is null)
            return new BridgeResponse(false, "LENOVO_GAMEZONE_DATA instance unavailable");

        using var inParams = instance.GetMethodParameters(methodName);
        inParams["Data"] = (uint)dataValue;
        instance.InvokeMethod(methodName, inParams, null);
        return new BridgeResponse(true, $"{label} set to {dataValue}");
    }

    private static ManagementObject? GetFirstInstance(string className)
    {
        using var searcher = new ManagementObjectSearcher(WmiScope, $"SELECT * FROM {className}");
        foreach (ManagementObject obj in searcher.Get())
            return obj;
        return null;
    }
}
