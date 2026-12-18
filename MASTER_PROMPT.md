# Master Prompt — Samsung Modes & Routines + Autonomous Windows & Cloud Automation Platform

Use this master prompt verbatim if you want to recreate, extend, or evolve this entire system cleanly from scratch in another workspace or with another coding agent:

---

```text
Build a production-grade "Samsung Modes & Routines + Autonomous Desktop & Cloud Agent" automation platform for Windows 11 laptops (with optional Lenovo GameZone/Vantage WMI hardware controls).

Do NOT build a simple one-shot task scheduler or hardcoded script runner. Build a declarative, event-driven, crash-safe automation platform with reversible state management, Lenovo hardware control, autonomous in-app UI/task execution, a Samsung-style visual Control Center, an AI natural-language multi-step compiler, and a 24/7 Cloud Relay + Phone Bridge.

### 1. Core Engine & Architecture (`.NET 8` Windows Native + SQLite)
Design a monorepo with:
- `packages/schema`: Single authoritative JSON Schema (`routine.schema.json`) + TypeScript types (`ModeDefinition`, `RoutineDefinition`, `TriggerGroup`, `Condition`, `ActionStep`, `TrustTier`, `SENSOR_CATALOG`, `ACTION_CATALOG`, `CloudRelayEnvelope`, validator + tests).
- `apps/windows-engine`: `.NET 8` solution (`Routines.Core`, `Routines.Windows`, `Routines.LenovoBridge`, `Routines.CloudClient`, `Routines.Host`, `Routines.Core.Tests`).
- `apps/desktop-ui`: React + TypeScript + Vite Samsung Modes & Routines Control Center, served both in dev (`:5173`) and statically by `Routines.Host` (`:48321`).
- `apps/cloud-relay`: Portable TypeScript Cloud Relay & 24/7 Runner supporting both self-hosted Node/Docker (`ws`) and Cloudflare Workers (`wrangler.toml`), with HMAC-SHA256 device authentication, Wake Queue with TTL expiration & reconnect drain, 24/7 cron scheduler, outbound forwarding (Telegram/Discord/Webhook), and Samsung Phone webhook sync.

### 2. Required Core Engine Mechanics (`Routines.Core`)
- **Modes vs. Routines:**
  - Modes (`work`, `gaming`, `meeting`, `sleep`) are mutually exclusive global contexts; activating one cleanly reverses the previous mode.
  - Routines are independent `If -> Then -> Reverse` rules (state-based, event-based, or scheduled) that stack concurrently.
- **Reversible State Stack (`ReversibleStateStack` + `SqliteStateStore`):**
  - Capture the baseline value ONLY before the first active owner modifies a `resource_key` and persist both `baselines` and `active_layers` in SQLite (WAL mode).
  - Resolve overlapping routines deterministically by `(Priority DESC, EnteredAtUtc DESC)`: when a higher-priority routine exits, restore the next lower-priority routine's desired value; only restore baseline when the last owner exits.
  - **Manual User Override Protection:** When `WmiMonitorBrightnessEvent` (or equivalent sensor) detects the user manually changed a managed setting outside the engine's own write window, mark the active layers as `user_overridden = true` so the engine never fights the user or clobbers their manual setting on exit.
  - **Crash / Reboot Recovery:** On startup (`RecoverStaleSessionsAsync`), roll back any stale active layers left behind by a crash or unexpected shutdown to their persisted baseline before evaluating rules.
- **Condition Evaluator (`ConditionEvaluator`):**
  - Nested `ALL` / `ANY` trigger trees, `negate`, numeric operators (`eq`, `neq`, `gt`, `gte`, `lt`, `lte`, `between`), string/array operators (`contains`, `matches`, `in`), edge-triggered `changed` operator against previous snapshot, and midnight-wrapping time windows (e.g., `["23:00", "07:00"]`).
- **Debounce, Cooldown & Anti-Recursion:** Prevent flapping sensors from re-firing and prevent a routine from recursively triggering itself.
- **3 Trust Tiers ("On My Behalf" Safety):**
  - Tier 1: Silent & reversible local adjustments.
  - Tier 2: Autonomous workflows & notifications (`files.organize_downloads`, `app.launch`, in-app UI automation) with audit logging.
  - Tier 3: High-impact/external actions (`power.lock`, `app.close`, `system.shell`, cloud-triggered host actions) gated by an interactive approval queue (`Approve Once` / `Allow Always` persisted in SQLite / `Deny`).

### 3. Windows 11 & Lenovo LOQ Hardware Capability Pack
- **Two-Process Security Boundary for Lenovo WMI:**
  - Because `root\wmi\LENOVO_GAMEZONE_DATA` returns `Access denied` from standard non-admin user sessions on Windows 11, run `Routines.Host` un-elevated in the user session and isolate privileged hardware calls in an optional elevated helper `Routines.LenovoBridge` (registered via Task Scheduler with `HighestAvailable`).
  - Communicate over an ACL-protected Named Pipe (`\\.\pipe\RoutinesLenovoBridge`) accepting ONLY strictly allowlisted typed JSON commands (`get_state`, `set_thermal_mode`, `set_conservation_mode`, `set_keyboard_light`, `set_winkey_lock`, `set_touchpad_enabled`) — never arbitrary shell strings.
- **Windows Sensors (`WindowsSensorMonitor`):**
  - Power/AC/Battery (`SystemInformation.PowerStatus`, `PowerModeChanged`), Session lock/unlock (`SessionSwitch`), Idle duration (`GetLastInputInfo`), External monitor count & Refresh Rate (`EnumDisplaySettingsW`), Screen brightness + manual override detection (`WmiMonitorBrightness` & `WmiMonitorBrightnessEvent`), Foreground process & fullscreen check (`GetForegroundWindow` + `MonitorFromWindow`), Running processes, Connected Bluetooth devices (`bthprops.cpl` `BluetoothFindFirstDevice`), Universal Mic & Camera active detection (`HKCU\...\CapabilityAccessManager\ConsentStore`), Wi-Fi SSID (`netsh wlan show interfaces`), Downloads folder `FileSystemWatcher`, and local time/weekday.
- **Windows & Autonomous In-App Actions (`WindowsActionExecutor` + `InputAndUiHelper`):**
  - System controls: `display.brightness`, `display.refresh_rate` (`ChangeDisplaySettingsExW`), `audio.master_volume` & `audio.default_output` (Core Audio COM `MMDeviceEnumerator` / `IAudioEndpointVolume` / `IPolicyConfig`), `audio.media_pause`, `power.mode` (`PowerSetActiveOverlayScheme`), `power.lock`, `system.dark_mode` (`Personalize` registry + `WM_SETTINGCHANGE`), `system.dnd`, `system.toast`, `files.organize_downloads`.
  - Autonomous App, UI & Shell actions:
    - `app.launch` (smart alias & local path resolver supporting apps like Antigravity IDE, VS Code, Chrome, folders via `explorer.exe`, URLs, and launching IDEs directly onto a workspace folder via `args`).
    - `app.focus` (`ShowWindow` + `SetForegroundWindow`).
    - `app.wait` (timed step delays).
    - `input.hotkey` (64-bit-safe `SendInput` `KEYBDINPUT` chords like `Ctrl+Shift+P`, `Ctrl+K Ctrl+O`, `/`).
    - `input.type` (Unicode `KEYEVENTF_UNICODE` typing + optional `Enter`).
    - `ui.click_element` (Windows UI Automation `System.Windows.Automation` search by `Name` / `AutomationId` + `InvokePattern` / `ValuePattern` / `SelectionItemPattern`).
    - `system.shell` (PowerShell task execution returning stdout as `OutputVariable`).

### 4. Natural-Language Multi-Step Compiler & Control Center UI
- **AI Compiler (`NaturalLanguageRoutineCompiler`):**
  - Uses Gemini REST API when an API key is configured, with a fast zero-dependency deterministic multi-step offline compiler built in that parses `->` / `then` / `;` chains (e.g. `"open antigravity ide -> in antigravity open folder m:\project"`, `"open notepad -> type hello"`, `"when unplugged below 30% set 60Hz and quiet thermal mode"`).
- **Samsung-Style React UI (`apps/desktop-ui`):**
  - Top live status pills (`Local Engine Live`, `Lenovo LOQ Bridge`, `Cloud Tunnel Connected`), AI prompt bar with both **Build Routine** and **Run Task Now**, Trust Tier 3 approval banner, exclusive Modes cards, visual `If -> Then -> Reverse` Routine Cards + Builder modal, Live Sensors & State Stack viewer, Cloud & Samsung Phone webhook tab, and Audit Timeline.

### 5. Cloud Relay & Security Requirements
- **Outbound-Only Tunnel:** Laptop initiates an outbound `WSS` connection with `x-device-id` and HMAC-SHA256 `x-device-token` (zero open inbound ports on the laptop).
- **Signed Intents Only:** Cloud Relay signs payloads with HMAC-SHA256; `CloudRelayClient` verifies signatures with constant-time comparison and only dispatches typed intents (`activate_mode`, `deactivate_mode`, `run_routine`, `sensor_patch`) — never remote code execution.
- **Sleep / Wake Queue:** Cloud crons and phone webhooks enqueue laptop-targeted intents with a `wakeTtlSeconds` expiration when the laptop is asleep and drain non-expired intents on reconnect.

### 6. Verification Requirements
- Provide automated tests for schema validation (`node --test`), cloud relay HMAC/Wake Queue TTL/cron deduplication (`node --test`), and `.NET 8` xUnit tests covering condition evaluation, priority conflict resolution, manual user override preservation, SQLite crash recovery, Mode switching, Trust Tier 3 approval persistence, HMAC intent verification, and multi-step natural-language compilation.
- Provide launcher scripts (`scripts/start-all.ps1`, `scripts/install-lenovo-bridge.ps1`, `scripts/install-autostart.ps1`) and ensure everything builds and passes tests cleanly.
```
