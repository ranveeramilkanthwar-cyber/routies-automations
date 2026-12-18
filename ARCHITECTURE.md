# Routines Automation — System Architecture & Specification

A Samsung Modes & Routines-inspired hybrid automation platform built for **Windows 11 laptops (with optional Lenovo GameZone/Vantage WMI support)**, combining:
1. **Event-driven Windows Sensors & Reversible State Stack** (local `.NET 8` daemon)
2. **Lenovo LOQ Hardware Pack** (elevated Named-Pipe helper for `LENOVO_GAMEZONE_DATA` / `LENOVO_LIGHTING_METHOD` / `LENOVO_OTHER_METHOD`)
3. **Samsung-Style Visual Routine Builder & Modes UI** (`React + TypeScript + Vite`)
4. **24/7 Cloud Relay, Wake Queue & Phone Bridge** (portable `TypeScript` service supporting both **Node/Docker** and **Cloudflare Workers**)
5. **"On My Behalf" AI Routine Compiler & Trust-Tiered Execution**

---

## 1. Core Mental Model

### Modes vs. Routines
- **Modes** (`work`, `gaming`, `meeting`, `study`, `sleep`, `travel`, `away`): Mutually exclusive global contexts. Activating one mode automatically deactivates any other active mode (reversing its managed properties cleanly).
- **Routines**: Independent `If -> Then -> Reverse` rules that evaluate against live sensors or one-shot events and can stack concurrently on top of the active Mode.

### Reversible State Stack (Layered Priority Resolution)
Every reversible resource key (e.g., `display.refresh_rate`, `display.brightness`, `power.mode`, `lenovo.thermal_mode`, `lenovo.conservation_mode`, `audio.master_volume`, `system.dark_mode`, `system.dnd`) resolves through a persisted stack:

```
Effective(key) =
  if UserOverridden(key) -> leave user's manual change untouched until active owners exit
  else if ActiveOwners(key) is non-empty -> highest (priority, enteredAt) owner's value
  else -> Baseline(key) captured before the first routine modified it
```

- **Crash / Reboot Safety:** Baseline snapshots and active stack layers are persisted atomically to disk (`SQLite`). On startup, any stale active session left behind by an unexpected reboot is rolled back cleanly to Baseline before evaluating fresh rules.
- **Anti-Loop & Debounce:** Routines support `debounce_ms` (preventing sensor flicker from re-firing) and `cooldown_seconds`, plus recursion guards so an action cannot trigger the routine that invoked it.

---

## 2. Two-Process Windows Privilege Boundary

Testing on Windows 11 Lenovo laptops confirmed:
- Standard user context **can** read `WmiMonitorBrightness`, switch display refresh rates, change Core Audio volume/default devices, watch foreground windows/mic/cam, set Dark Mode/DND, run local apps/files, and display WinRT toasts.
- `root\wmi\LENOVO_GAMEZONE_DATA` returns `Access denied` from a non-elevated context.

Therefore, Windows execution uses a **clean security boundary**:
1. **`Routines.Host` (User Session):** Runs without UAC as the signed-in user (tray icon, Core Audio, UI hooks, Toasts, HTTP/WS API for the React UI, Outbound WSS Cloud Client).
2. **`Routines.LenovoBridge` (Optional Elevated Helper):** Registered once via Windows Task Scheduler (`HighestAvailable`), listening on Named Pipe `\\.\pipe\RoutinesLenovoBridge` with ACL restricted to the current user + Administrators. Accepts **only strongly-typed JSON commands** (`GetHardwareState`, `SetThermalMode`, `SetConservationMode`, `SetKeyboardLight`, `SetTouchpadEnabled`, `SetWinKeyLocked`, `SetOverdrive`) — never arbitrary scripts or shell strings.

---

## 3. "On My Behalf" Trust Tiers

| Tier | Description | Execution Policy |
|---|---|---|
| `1` | Reversible local system & hardware adjustments (`display`, `audio`, `power`, `lenovo`, `dnd`) | Silent auto-execution + reversible state stack |
| `2` | Side-effecting local/cloud workflows (file sorting, notifications, safe status webhooks, morning digests) | Autonomous execution + summary audit entry & optional toast |
| `3` | High-impact or external-facing actions on user's behalf (sending emails/messages, deleting files, remote cloud-triggered host actions) | Actionable Windows Toast / UI approval gate (`Approve` / `Skip` / `Allow Always for Routine`) with configurable timeout |

---

## 4. Hybrid Cloud & Phone Bridge Security

- **Outbound-Only Tunnel:** The laptop initiates an outbound `WSS` connection to the Cloud Relay. No ports are opened on the laptop firewall.
- **Wake Queue with TTL:** When the laptop is asleep/offline, 24/7 cloud crons and webhooks still execute immediately (e.g., sending Telegram alerts) and queue laptop-targeted intents with an expiration TTL. When the laptop reconnects on wake, non-expired intents are delivered in order.
- **Signed Event Intents (Zero RCE):** Cloud messages and phone webhooks are authenticated with HMAC-SHA256 / Bearer device tokens and can **only** emit typed Events (`cloud.webhook`, `phone.mode_request`, `calendar.upcoming`) or named Routine/Mode intents—never raw code.

---

## 5. Repository Structure

- `packages/schema`: Authoritative JSON Schema + TypeScript catalog of sensors, operators, actions, trust tiers, and cloud protocol frames.
- `apps/windows-engine`: `.NET 8` solution (`Routines.Core`, `Routines.Windows`, `Routines.LenovoBridge`, `Routines.CloudClient`, `Routines.Host`, `Routines.Core.Tests`).
- `apps/desktop-ui`: React + TypeScript + Vite Samsung-style Modes & Routines control center.
- `apps/cloud-relay`: Portable TypeScript Cloud Relay & 24/7 Runner (`Node/Docker` + `Cloudflare Workers` adapters).
- `templates/starter-routines.json`: Prebuilt Modes and Routines covering Gaming, Call/Meeting, Battery Saver, Desk Dock, Sleep, Smart Downloads, and Phone Away Sync.
