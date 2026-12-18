# How It Works — Engine Mechanics & Architecture

![Hybrid Local + Cloud Automation Architecture](images/architecture-diagram.jpg)

---

## 1. Event-Driven Sensor Bus (`WindowsSensorMonitor`)

Instead of blindly executing scripts in a tight loop, `WindowsSensorMonitor` combines **OS push notifications** with lightweight state diffs:

1. **System Events:** Subscribes to `SystemEvents.PowerModeChanged`, `SystemEvents.DisplaySettingsChanged`, `SystemEvents.SessionSwitch` (lock/unlock), `WmiMonitorBrightnessEvent`, and `FileSystemWatcher` on `%USERPROFILE%\Downloads`.
2. **Active Context Sensors:** Reads foreground process & fullscreen window bounds (`GetForegroundWindow` + `MonitorFromWindow`), connected Bluetooth devices (`bthprops.cpl` `BluetoothFindFirstDevice`), universal mic & camera usage across all apps (`CapabilityAccessManager\ConsentStore`), Wi-Fi SSID, and idle seconds (`GetLastInputInfo`).
3. **Evaluation Pass:** Every sensor update feeds into `AutomationOrchestrator.UpdateSensorsAsync(patch)`, which compares current and previous snapshots through `ConditionEvaluator`.

---

## 2. The Reversible State Stack (`ReversibleStateStack`)

![Autonomous Task & Reversible State Flow](images/autonomous-workflow.jpg)

This is what makes desktop routines behave reliably like **Samsung Modes & Routines**:

1. **Baseline Capture (Layer 0):** Before the *first* active routine modifies a `resource_key` (e.g., `display.brightness`), `ReversibleStateStack` reads the live Windows state and writes it to the SQLite `baselines` table.
2. **Priority Layering (Layers 1..N):** Suppose *Battery Saver* (`priority: 30`) sets brightness to `40%`, and *Gaming Mode* (`priority: 80`) later activates and sets brightness to `90%`. Both layers are persisted in `active_layers`; the highest `(Priority, EnteredAtUtc)` owner wins (`90%`).
3. **Ordered Unwinding:** When *Gaming Mode* exits, `ReversibleStateStack` removes Gaming's layer and restores *Battery Saver*'s `40%` — **not** the original pre-Battery-Saver brightness. Only when *Battery Saver* also exits does it restore Layer 0 (`baseline`) and delete the baseline record.
4. **Manual Override Protection:** If a routine sets brightness to `40%` and *you* manually move the Windows brightness slider, `WmiMonitorBrightnessEvent` fires outside the engine's write timestamp window (`> 1.5s`), calling `MarkManualOverrideAsync("display.brightness")`. The engine flags active layers as `user_overridden = true`, stops fighting your slider, and preserves your manual setting when the routine exits.
5. **Crash & Reboot Recovery:** Because `baselines` and `active_layers` are persisted in WAL-mode SQLite, `RecoverStaleSessionsAsync()` runs on startup and cleanly rolls back any orphaned active session left behind by an unexpected shutdown.

---

## 3. Autonomous In-App Task & UI Execution

When you enter a prompt such as:
> `open antigravity -> in antigravity open folder m:\my-project`
or
> `open notepad -> type Weekly Summary`

1. `NaturalLanguageRoutineCompiler` splits sequential clauses (`->`, `then`, `;`) and maps them to deterministic `ActionStep`s (or delegates to Gemini API when an API key is configured).
2. `WindowsActionExecutor` resolves known app aliases (`antigravity`, `vscode`, `chrome`, `terminal`, `explorer`, folders, URLs) and runs steps sequentially:
   - `app.launch` starts the target (passing project folder paths directly to IDEs when supported).
   - `app.focus` restores minimized windows and brings the target process to the foreground (`SetForegroundWindow`).
   - `app.wait` pauses cleanly for UI render time.
   - `input.hotkey` & `input.type` dispatch 64-bit-safe `SendInput` key chords (`Ctrl+Shift+P`, `Ctrl+K Ctrl+O`) and Unicode text.
   - `ui.click_element` traverses the live Windows UI Automation tree (`AutomationElement`) to find controls by `Name` or `AutomationId` and invokes `InvokePattern`, `ValuePattern`, or `SelectionItemPattern`.
   - `system.shell` runs PowerShell commands (Trust Tier 3 gated) and captures output into routine variables.

---

## 4. Two-Process Windows Privilege Boundary

On Windows 11, standard user sessions can control display refresh rates, panel brightness, Core Audio, Dark Mode, apps, and UI Automation, **but `root\wmi\LENOVO_GAMEZONE_DATA` requires Administrator privilege**.

To avoid running the entire UI and web server elevated:
- **`Routines.Host`** runs un-elevated in your desktop session.
- **`Routines.LenovoBridge`** optionally runs elevated via a one-time Task Scheduler registration (`HighestAvailable`) and exposes an ACL-protected Named Pipe (`\\.\pipe\RoutinesLenovoBridge`) accepting **only** typed JSON hardware commands (`get_state`, `set_thermal_mode`, `set_conservation_mode`, `set_keyboard_light`, `set_winkey_lock`, `set_touchpad_enabled`).
