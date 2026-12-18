# Modes & Routines — Windows 11 & Cloud Autonomous Automation Platform

> A **Samsung Modes & Routines**-inspired automation platform for Windows 11 laptops — combining a **crash-safe Reversible State Stack**, **Lenovo GameZone/Vantage WMI hardware control**, **autonomous in-app UI & shell execution**, an **AI multi-step routine compiler**, and a **24/7 Cloud Relay + Samsung Phone Bridge**.

![Modes & Routines Control Center Preview](docs/images/dashboard-overview.jpg)

---

## Why This Project Exists

Traditional desktop automation tools (Task Scheduler, Power Automate, AutoHotkey) are built around one-shot imperative scripts. **Modes & Routines** brings the declarative Samsung experience to Windows 11:

- **If → Then → Auto-Reverse:** Capture baseline state automatically before a routine modifies brightness, refresh rate, thermal profile, Do Not Disturb, or audio volume — and restore the exact baseline when the condition ends.
- **Priority Conflict Resolution & Override Guard:** Overlapping routines stack cleanly by priority in SQLite, and manual adjustments (such as dragging the brightness slider yourself) are preserved instead of overwritten.
- **Autonomous App & UI Tasks:** Go beyond system toggles — launch apps with workspace folders (`antigravity`, `vscode`, `chrome`), focus windows, send 64-bit `SendInput` hotkeys and Unicode text, click/fill native controls via **Windows UI Automation (UIA)**, and run PowerShell tasks gated by Trust Tiers.
- **24/7 Cloud Relay & Phone Sync:** Maintain an outbound-only HMAC-SHA256 authenticated `WSS` tunnel (zero open firewall ports) with a **Wake Queue (TTL)** so cloud crons and Samsung Phone webhooks still deliver when your laptop wakes up.
- **Zero Plaintext Secrets in Repo:** Built-in **AES-256-GCM + PBKDF2-HMAC-SHA256 + Windows DPAPI** protection and CSPRNG runtime secret provisioning mean cloning `main` runs immediately with zero personal data or hardcoded credentials.

---

## System Architecture

![Hybrid Local + Cloud Automation Architecture](docs/images/architecture-diagram.jpg)

```mermaid
flowchart LR
    UI["Samsung-Style React UI (:48321 / :5173)"] -->|"REST / Local API"| Host["Routines.Host (.NET 8 Tray & Engine)"]
    Host -->|"SQLite WAL"| Stack["Reversible State Stack"]
    Host -->|"Win32 / COM / UIA"| Win["Windows 11 Sensors & Actions"]
    Host <-->|"ACL Named Pipe"| Bridge["Routines.LenovoBridge (Optional Elevated WMI)"]
    Host <-->|"Outbound WSS + HMAC-SHA256"| Relay["24/7 Cloud Relay (Node / Cloudflare Workers)"]
    Phone["Samsung Phone / Webhooks"] -->|"Signed HTTPS POST"| Relay
```

---

## How Autonomous Workflows & Reversibility Work

![Autonomous Task & Reversible State Flow](docs/images/autonomous-workflow.jpg)

### Trust Tiers ("On My Behalf" Guardrails)

| Tier | Scope | Execution Policy |
|---|---|---|
| **Tier 1** | Reversible local tweaks (`display.brightness`, `display.refresh_rate`, `lenovo.thermal_mode`, `system.dnd`) | Silent auto-execution + tracked in Reversible State Stack |
| **Tier 2** | Autonomous workflows (`app.launch`, `input.type`, `ui.click_element`, `files.organize_downloads`, `cloud.webhook`) | Autonomous execution + desktop toast + audit entry |
| **Tier 3** | High-impact or external/shell actions (`system.shell`, `power.lock`, `app.close`, remote cloud intents) | Interactive **Approve Once / Allow Always / Deny** gate |

---

## 24/7 Cloud Relay & Phone Bridge

![24/7 Cloud Relay & Phone Bridge](docs/images/cloud-phone-bridge.jpg)

- **Outbound-Only Tunnel:** The laptop initiates an authenticated outbound WebSocket (`WSS`) connection (`x-device-id` + HMAC-SHA256 `x-device-token`).
- **Sleep / Wake Queue:** Cloud crons and Samsung Phone webhooks queue laptop intents with a `wakeTtlSeconds` deadline while your laptop sleeps and drain valid items upon reconnect.
- **Zero Remote Code Execution:** Cloud messages only carry signed typed intents (`activate_mode`, `deactivate_mode`, `run_routine`, `sensor_patch`) — never raw scripts.

---

## Repository Folder Structure

| Path | Purpose |
|---|---|
| [`packages/schema`](docs/PROJECT_STRUCTURE.md#packagesschema) | Authoritative JSON Schema (`routine.schema.json`), TypeScript types, sensor/action catalogs, and schema tests |
| [`apps/windows-engine`](docs/PROJECT_STRUCTURE.md#appswindows-engine) | `.NET 8` solution (`Routines.Core`, `Routines.Windows`, `Routines.LenovoBridge`, `Routines.CloudClient`, `Routines.Host`, `Routines.Core.Tests`) |
| [`apps/desktop-ui`](docs/PROJECT_STRUCTURE.md#appsdesktop-ui) | Samsung-style React + TypeScript + Vite Control Center (also served statically by `Routines.Host`) |
| [`apps/cloud-relay`](docs/PROJECT_STRUCTURE.md#appscloud-relay) | Portable TypeScript Cloud Relay (`Node/Docker` + `Cloudflare Workers` adapters, Wake Queue, Cron, Telegram/Discord forwarding) |
| [`templates`](templates/starter-routines.json) | Ready-to-run starter Modes & Routines pack |
| [`scripts`](docs/PROJECT_STRUCTURE.md#scripts) | Windows setup, launcher, elevated Lenovo bridge installer, and logon autostart scripts |
| [`docs`](docs/WORKINGS_AND_ARCHITECTURE.md) | Deep documentation covering architecture, encryption/hashing, workings, and cloud deployment |

See the complete folder-by-folder breakdown in [`docs/PROJECT_STRUCTURE.md`](docs/PROJECT_STRUCTURE.md).

---

## Quick Start (Runs Cleanly Right From `main`)

### Prerequisites
- **Windows 11** (x64) with **.NET 8 SDK** and **Node.js 20+**

### 1. Install, Build & Run All Tests
```powershell
npm install
npm run build:schema
npm run test:schema
npm run build:cloud
npm run test:cloud
npm run build:ui
dotnet test apps\windows-engine\RoutinesEngine.sln
```

### 2. Launch Locally
```powershell
.\scripts\start-all.ps1
```
Open **`http://127.0.0.1:48321/`** (or Vite dev UI at `http://localhost:5173/`).

### 3. Optional Hardware Bridge & Auto-Start
```powershell
# One-time UAC registration for Lenovo GameZone/Vantage WMI controls
.\scripts\install-lenovo-bridge.ps1

# Optional auto-start at Windows sign-in
.\scripts\install-autostart.ps1
```

---

## Deep Documentation

- [`docs/PROJECT_STRUCTURE.md`](docs/PROJECT_STRUCTURE.md) — Every folder, subfolder, and file explained
- [`docs/WORKINGS_AND_ARCHITECTURE.md`](docs/WORKINGS_AND_ARCHITECTURE.md) — Sensor Bus, Reversible State Stack, UI Automation, and WMI Bridge internals
- [`docs/ENCRYPTION_AND_SECURITY.md`](docs/ENCRYPTION_AND_SECURITY.md) — AES-256-GCM, PBKDF2-HMAC-SHA256, DPAPI, HMAC intents, and privacy design
- [`docs/CLOUD_AND_PHONE_BRIDGE.md`](docs/CLOUD_AND_PHONE_BRIDGE.md) — Node/Docker, Cloudflare Workers, Telegram/Discord, and Samsung Phone setup
- [`MASTER_PROMPT.md`](MASTER_PROMPT.md) — Full architectural master specification prompt
