# Cloud Relay & Samsung Phone Bridge Guide

![24/7 Cloud Relay & Phone Bridge](images/cloud-phone-bridge.jpg)

---

## 1. Local / Self-Hosted Node & Docker Relay

Start the Node relay locally:
```powershell
npm run build:cloud
$env:ROUTINES_CLOUD_SECRET = "your-strong-shared-secret"
npm run dev:cloud
```

Or deploy anywhere with Docker:
```bash
docker build -f apps/cloud-relay/Dockerfile -t routines-cloud-relay .
docker run -p 8787:8787 \
  -e ROUTINES_CLOUD_SECRET="your-strong-shared-secret" \
  -e TELEGRAM_BOT_TOKEN="..." \
  -e TELEGRAM_CHAT_ID="..." \
  routines-cloud-relay
```

---

## 2. Cloudflare Workers Adapter

`apps/cloud-relay/src/adapters/cfWorker.ts` + `wrangler.toml` provide a serverless Cloudflare Workers entrypoint with scheduled cron triggers (`*/5 * * * *`). Set `ROUTINES_CLOUD_SECRET` via `wrangler secret put ROUTINES_CLOUD_SECRET`.

---

## 3. Pairing Samsung Modes & Routines (Android -> Laptop)

On your Samsung phone (using **Modes & Routines** + **Send HTTP Request** or **MacroDroid / Tasker / n8n**):

- **Endpoint:** `POST https://<your-relay-host>/api/phone/webhook`
- **Headers:**
  - `Content-Type: application/json`
  - `x-webhook-secret: <ROUTINES_CLOUD_SECRET>`
- **Body:**
  ```json
  {
    "deviceId": "<your-hashed-device-id>",
    "mode": "away",
    "ttlSeconds": 600
  }
  ```

When the laptop is awake, `CloudRelayCore` signs the `sensor_patch` (`cloud.phone_mode: "away"`) with HMAC-SHA256 and delivers it over the outbound WebSocket in milliseconds. If the laptop is asleep, it enters the **Wake Queue** and delivers upon reconnect if within `ttlSeconds`.
