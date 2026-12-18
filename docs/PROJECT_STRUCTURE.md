# Project Structure & Folder Guide

This document explains every folder, subfolder, and file across the **Modes & Routines** monorepo.

---

## Root Directory

| File | Description |
|---|---|
| `README.md` | Overview, visuals, architecture summary, and quickstart commands |
| `ARCHITECTURE.md` | High-level system architecture and two-process Windows privilege boundary spec |
| `MASTER_PROMPT.md` | Complete standalone specification prompt for regenerating or extending the platform |
| `package.json` | Root npm workspace scripts (`build:schema`, `test:schema`, `build:ui`, `dev:ui`, `build:cloud`, `test:cloud`) |
| `.gitignore` | Excludes `node_modules/`, `dist/`, `bin/`, `obj/`, `publish/`, `.env`, SQLite `.db`, and local runtime configs |
| `.env.example` | Template of optional environment variables (runtime works out-of-the-box without secrets) |
| `.github/workflows/ci.yml` | GitHub Actions workflow running Node/TS and `.NET 8` builds & tests on every push to `main` |

---

## `packages/schema`

Single source of truth shared between the React Control Center and Cloud Relay.

- `routine.schema.json` — JSON Schema Draft 2020-12 validating Modes, Routines, nested TriggerGroups, ActionSteps, and Trust Tiers.
- `package.json` & `tsconfig.json` — TypeScript workspace package configuration (`@routines/schema`).
- `src/index.ts` — Shared TypeScript interfaces, `SENSOR_CATALOG` (24 sensors), `ACTION_CATALOG` (26 actions), `CloudRelayEnvelope`, and `validateRoutineBundle`.
- `src/index.test.ts` — Automated tests for bundle validation, duplicate ID rejection, Trust Tier bounds, and catalogs.

---

## `apps/windows-engine`

`.NET 8` multi-project Windows automation solution (`RoutinesEngine.sln`):

### `src/Routines.Core`
Platform-independent core orchestration & cryptography:
- `Models/RoutineModels.cs` — C# models mirroring `routine.schema.json` (`ModeDefinition`, `RoutineDefinition`, `StateLayer`, `ResourceBaseline`, `AuditEntry`, `PendingApproval`).
- `Engine/Interfaces.cs` — `IStateStore`, `IActionExecutor`, and `IApprovalGate` contracts.
- `Engine/ConditionEvaluator.cs` — Evaluates nested `ALL`/`ANY` rules, regex, ranges, `changed` edges, and midnight-wrapping time windows.
- `Engine/ReversibleStateStack.cs` — Layered priority state ownership, baseline capture/restore, manual override protection, and crash recovery.
- `Engine/AutomationOrchestrator.cs` — Coordinates sensor snapshots, exclusive Modes, debounce/cooldowns, anti-loop protection, variable interpolation, and Trust Tiers.
- `Storage/SqliteStateStore.cs` — WAL-mode SQLite persistence for baselines, active stack layers, always-allowed approvals, and audit timeline.
- `Security/CryptoVault.cs` — AES-256-GCM authenticated encryption, PBKDF2-HMAC-SHA256 (`310,000` iterations), Windows DPAPI local secret vaulting, and anonymous SHA-256 device ID hashing.

### `src/Routines.Windows`
Native Windows 11 sensors, Win32/COM actions, and UI automation:
- `Interop/NativeMethods.cs` — Win32 P/Invoke (`EnumDisplaySettingsW`, `ChangeDisplaySettingsExW`, `PowerSetActiveOverlayScheme`, `GetLastInputInfo`, `LockWorkStation`), Core Audio COM (`MMDeviceEnumerator`, `IAudioEndpointVolume`, `IPolicyConfig`), and Bluetooth (`bthprops.cpl`).
- `Interop/InputAndUiHelper.cs` — 64-bit `SendInput` Unicode typing & key chord dispatch, window focusing, and Windows UI Automation (`System.Windows.Automation`) element invocation/value filling.
- `Sensors/WindowsSensorMonitor.cs` — Combines Windows system events (`PowerModeChanged`, `DisplaySettingsChanged`, `SessionSwitch`, `WmiMonitorBrightnessEvent`, Downloads `FileSystemWatcher`) with lightweight polling for foreground/fullscreen apps, Bluetooth devices, Wi-Fi SSID, and mic/camera consent state.
- `Executors/WindowsActionExecutor.cs` — Executes all Windows settings, smart app/folder/URL launches, UIA interactions, PowerShell tasks, Downloads sorting, and forwards `lenovo.*` actions to the elevated bridge.
- `Services/LenovoBridgeClient.cs` — Named-pipe client communicating with `Routines.LenovoBridge`.

### `src/Routines.LenovoBridge`
Optional elevated Windows helper:
- `BridgeProtocol.cs` — Typed `BridgeRequest` / `BridgeResponse` records.
- `Program.cs` — ACL-restricted Named Pipe server (`\\.\pipe\RoutinesLenovoBridge`) exposing allowlisted `LENOVO_GAMEZONE_DATA` & `LENOVO_OTHER_METHOD` WMI controls, plus `--install-task` Task Scheduler installer.

### `src/Routines.CloudClient`
- `CloudRelayClient.cs` — Outbound WebSocket (`WSS`) client with exponential reconnect backoff, constant-time HMAC-SHA256 signature verification, typed intent dispatch, and `NaturalLanguageRoutineCompiler` (Gemini API + deterministic multi-step offline compiler).

### `src/Routines.Host`
- `Program.cs` — User-session Windows Tray icon (`NotifyIcon`) + Kestrel HTTP REST API (`127.0.0.1:48321`) + static UI file host + DPAPI-protected `cloud.json` loader + interactive `InteractiveApprovalGate`.

### `tests/Routines.Core.Tests`
- `ConditionEvaluatorTests.cs` — Tests overnight windows, nested `ALL`/`ANY`, `negate`, `in`, and `changed`.
- `ReversibleStateStackTests.cs` — Tests priority stacking, manual override preservation, SQLite crash recovery, Mode switching, and Trust Tier 3 approvals.
- `CloudAndCompilerTests.cs` — Tests multi-step app/folder AI compiler, HMAC signature enforcement, and AES-256-GCM/PBKDF2 `CryptoVault`.

---

## `apps/desktop-ui`

Samsung Modes & Routines visual web dashboard (`@routines/desktop-ui`):
- `index.html`, `vite.config.ts`, `tsconfig.json`, `package.json` — Vite + React 18 + TypeScript configuration.
- `src/main.tsx`, `src/styles.css`, `src/vite-env.d.ts` — Dark-glass One UI-inspired theme and entrypoint.
- `src/api.ts` — Same-origin / local engine REST API client.
- `src/RoutineBuilderModal.tsx` — Visual `If -> Then -> Reverse` rule editor.
- `src/App.tsx` — Modes cards, Routine cards, AI Prompt Bar (`Build Routine` + `Run Task Now`), Trust Tier 3 banner, Live Sensors & State Stack view, Cloud & Phone Bridge settings, and Audit Timeline.

---

## `apps/cloud-relay`

Portable 24/7 Cloud Relay & Phone Bridge (`@routines/cloud-relay`):
- `src/core/cryptoVault.ts` — Node AES-256-GCM, PBKDF2-SHA256 salted hashing, and HMAC-SHA256 helpers.
- `src/core/relayCore.ts` — Platform-agnostic relay core: device token auth, Wake Queue with TTL expiration & reconnect drain, 24/7 cron scheduler, and Samsung Phone webhook handler.
- `src/adapters/nodeServer.ts` — Standalone Node HTTP + WebSocket server with optional Telegram, Discord, and webhook forwarding.
- `src/adapters/cfWorker.ts` & `wrangler.toml` — Cloudflare Workers + Cron Trigger adapter.
- `Dockerfile` — Container build for self-hosted VPS/cloud deployment.
- `src/tests/relay.test.ts` — Automated tests for online HMAC delivery, Wake Queue TTL drain, cron deduplication, and AES-GCM encryption.

---

## `scripts` & `templates`

- `templates/starter-routines.json` — Preconfigured Modes and Routines ready on first launch.
- `scripts/start-all.ps1` — Starts Cloud Relay, Windows Engine Tray, and UI dev server.
- `scripts/install-lenovo-bridge.ps1` — Publishes self-contained `Routines.LenovoBridge` and registers the elevated logon Scheduled Task.
- `scripts/install-autostart.ps1` — Registers background startup at user logon.

---

## `docs`

- `docs/images/*.jpg` — Visual dashboard, architecture, autonomous workflow, and cloud bridge graphics.
- `docs/PROJECT_STRUCTURE.md`, `docs/WORKINGS_AND_ARCHITECTURE.md`, `docs/ENCRYPTION_AND_SECURITY.md`, `docs/CLOUD_AND_PHONE_BRIDGE.md` — Detailed technical guides.
