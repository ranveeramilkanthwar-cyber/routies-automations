# Encryption, Hashing & Security Architecture

This repository is designed so anyone can clone `main` publicly and run every component out of the box **without** exposing personal data, machine hostnames, or plaintext credentials.

---

## 1. Zero Personal Data & Zero Hardcoded Secrets in Git

- **No committed credentials:** `.gitignore` blocks `.env`, `cloud.json`, `routines.json`, `*.db`, `*.key`, and `*.pem`.
- **Anonymous device fingerprinting:** By default, `CloudConfig.DeviceId` hashes `Environment.MachineName` via `SHA-256` (`CryptoVault.HashIdentifier(...)`) so your real laptop hostname is never broadcast.
- **Ephemeral CSPRNG runtime provisioning:** When cloned from `main` without preconfigured `.env` secrets, both `Routines.Host` (`RandomNumberGenerator.GetBytes(32)`) and `CloudRelay` (`crypto.randomBytes(32)`) automatically provision 256-bit cryptographically random secrets at startup.

---

## 2. Cryptographic Primitives (`CryptoVault` & `cryptoVault.ts`)

Both the `.NET 8` Windows Engine (`Routines.Core/Security/CryptoVault.cs`) and the TypeScript Cloud Relay (`apps/cloud-relay/src/core/cryptoVault.ts`) implement matching, industry-standard cryptography:

| Purpose | Algorithm & Parameters | Format |
|---|---|---|
| **Authenticated Encryption** | **AES-256-GCM** (96-bit random nonce, 128-bit auth tag) with **PBKDF2-HMAC-SHA256** (`310,000` iterations, 16-byte random salt) | `enc:v1:<salt>:<nonce>:<tag>:<ciphertext>` |
| **Password / Pin Hashing** | **PBKDF2-HMAC-SHA256** (`310,000` iterations, 16-byte random salt) + constant-time `FixedTimeEquals` / `timingSafeEqual` verification | `pbkdf2:v1:310000:<salt>:<hash>` |
| **Windows Local Secret Vault** | **Windows DPAPI** (`ProtectedData.Protect`, `DataProtectionScope.CurrentUser` with application entropy) wrapping `SharedSecret` & `AiApiKey` inside `%LOCALAPPDATA%\RoutinesAutomations\cloud.json` | `dpapi:v1:<base64>` |
| **Cloud Envelope Integrity** | **HMAC-SHA256** signing of JSON intent payloads verified via constant-time comparison before execution | Hex digest in `signature` field |

---

## 3. Protection Against Remote Code Execution (RCE)

When the Cloud Relay is connected over `WSS`, the laptop **never** accepts shell scripts or arbitrary executable payloads from the internet.

`CloudRelayClient.HandleCloudMessageAsync` enforces:
1. Valid HMAC-SHA256 signature verified with `CryptographicOperations.FixedTimeEquals`.
2. Strict allowlist of typed intent kinds:
   - `activate_mode` (`modeId`)
   - `deactivate_mode`
   - `run_routine` (`routineId`, routed through local Trust Tiers)
   - `sensor_patch` (updates `cloud.*` sensor values)

Only locally authored, locally trusted routines decide what actions run on your Windows machine.
