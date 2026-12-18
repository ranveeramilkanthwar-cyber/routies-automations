import http from "node:http";
import { WebSocketServer } from "ws";
import { generateEphemeralSecret } from "../core/cryptoVault.js";
import { CloudRelayCore } from "../core/relayCore.js";

const PORT = Number(process.env.PORT ?? 8787);
const SECRET = process.env.ROUTINES_CLOUD_SECRET || generateEphemeralSecret();
if (!process.env.ROUTINES_CLOUD_SECRET) {
  console.log("[CloudRelay] Generated ephemeral 256-bit CSPRNG secret for this session (set ROUTINES_CLOUD_SECRET for persistence).");
}

const core = new CloudRelayCore(SECRET);
const outboundForwarders = {
  telegramBotToken: process.env.TELEGRAM_BOT_TOKEN ?? "",
  telegramChatId: process.env.TELEGRAM_CHAT_ID ?? "",
  discordWebhookUrl: process.env.DISCORD_WEBHOOK_URL ?? "",
  customWebhookUrl: process.env.FORWARD_WEBHOOK_URL ?? ""
};

async function forwardOutbound(deviceId: string, channel: string, message: string): Promise<void> {
  if (outboundForwarders.telegramBotToken && outboundForwarders.telegramChatId) {
    await fetch(`https://api.telegram.org/bot${outboundForwarders.telegramBotToken}/sendMessage`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ chat_id: outboundForwarders.telegramChatId, text: `[${deviceId}/${channel}] ${message}` })
    }).catch(() => undefined);
  }
  if (outboundForwarders.discordWebhookUrl) {
    await fetch(outboundForwarders.discordWebhookUrl, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ content: `**[${deviceId}]** (${channel}): ${message}` })
    }).catch(() => undefined);
  }
  if (outboundForwarders.customWebhookUrl) {
    await fetch(outboundForwarders.customWebhookUrl, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ deviceId, channel, message, timestamp: new Date().toISOString() })
    }).catch(() => undefined);
  }
}

function readBody(req: http.IncomingMessage): Promise<string> {
  return new Promise((resolve, reject) => {
    const chunks: Buffer[] = [];
    req.on("data", (c) => chunks.push(c));
    req.on("end", () => resolve(Buffer.concat(chunks).toString("utf8")));
    req.on("error", reject);
  });
}

function sendJson(res: http.ServerResponse, status: number, body: unknown): void {
  res.writeHead(status, {
    "Content-Type": "application/json",
    "Access-Control-Allow-Origin": "*",
    "Access-Control-Allow-Headers": "Content-Type, Authorization, x-webhook-secret",
    "Access-Control-Allow-Methods": "GET, POST, OPTIONS"
  });
  res.end(JSON.stringify(body));
}

const server = http.createServer(async (req, res) => {
  if (req.method === "OPTIONS") {
    sendJson(res, 204, {});
    return;
  }

  const url = new URL(req.url ?? "/", `http://${req.headers.host ?? "localhost"}`);

  if (req.method === "GET" && url.pathname === "/health") {
    sendJson(res, 200, { ok: true, service: "routines-cloud-relay", time: new Date().toISOString() });
    return;
  }

  if (req.method === "POST" && url.pathname === "/api/phone/webhook") {
    const auth = req.headers["x-webhook-secret"];
    if (auth !== SECRET) {
      sendJson(res, 401, { error: "Invalid webhook secret" });
      return;
    }
    const raw = await readBody(req);
    const parsed = JSON.parse(raw) as { deviceId: string; mode?: string; event?: string; ttlSeconds?: number };
    if (!parsed.deviceId) {
      sendJson(res, 400, { error: "deviceId required" });
      return;
    }
    const result = core.handlePhoneWebhook(parsed);
    sendJson(res, 200, result);
    return;
  }

  if (req.method === "POST" && url.pathname === "/api/intent") {
    const auth = req.headers["x-webhook-secret"];
    if (auth !== SECRET) {
      sendJson(res, 401, { error: "Invalid webhook secret" });
      return;
    }
    const raw = await readBody(req);
    const parsed = JSON.parse(raw) as { deviceId: string; payload: Record<string, unknown>; ttlSeconds?: number };
    const result = core.enqueueOrDeliver(parsed.deviceId, parsed.payload, parsed.ttlSeconds ?? 3600);
    sendJson(res, 200, result);
    return;
  }

  if (req.method === "POST" && url.pathname === "/api/outbound") {
    const raw = await readBody(req);
    const parsed = JSON.parse(raw) as { deviceId: string; channel: string; message: string; timestamp?: string };
    const saved = core.recordOutbound({
      deviceId: parsed.deviceId,
      channel: parsed.channel ?? "default",
      message: parsed.message ?? "",
      timestamp: parsed.timestamp ?? new Date().toISOString()
    });
    void forwardOutbound(saved.deviceId, saved.channel, saved.message);
    sendJson(res, 200, saved);
    return;
  }

  if (req.method === "POST" && url.pathname === "/api/outbound/config") {
    const raw = await readBody(req);
    const parsed = JSON.parse(raw) as Partial<typeof outboundForwarders>;
    if (parsed.telegramBotToken !== undefined) outboundForwarders.telegramBotToken = parsed.telegramBotToken;
    if (parsed.telegramChatId !== undefined) outboundForwarders.telegramChatId = parsed.telegramChatId;
    if (parsed.discordWebhookUrl !== undefined) outboundForwarders.discordWebhookUrl = parsed.discordWebhookUrl;
    if (parsed.customWebhookUrl !== undefined) outboundForwarders.customWebhookUrl = parsed.customWebhookUrl;
    sendJson(res, 200, { ok: true });
    return;
  }

  if (req.method === "GET" && url.pathname === "/api/outbound") {
    sendJson(res, 200, core.getOutboundLogs());
    return;
  }

  if (req.method === "GET" && url.pathname === "/api/crons") {
    sendJson(res, 200, core.listCrons());
    return;
  }

  if (req.method === "POST" && url.pathname === "/api/crons") {
    const raw = await readBody(req);
    const rule = JSON.parse(raw);
    core.upsertCron(rule);
    sendJson(res, 200, { ok: true, id: rule.id });
    return;
  }

  if (req.method === "GET" && url.pathname.startsWith("/api/queue/")) {
    const deviceId = decodeURIComponent(url.pathname.slice("/api/queue/".length));
    sendJson(res, 200, { online: core.isDeviceOnline(deviceId), queued: core.getPendingQueue(deviceId) });
    return;
  }

  sendJson(res, 404, { error: "Not found" });
});

const wss = new WebSocketServer({ server, path: "/ws" });

wss.on("connection", (ws, req) => {
  const url = new URL(req.url ?? "/ws", `http://${req.headers.host ?? "localhost"}`);
  const deviceId = (req.headers["x-device-id"] as string) || url.searchParams.get("deviceId") || "";
  const token = req.headers["x-device-token"] as string | undefined;

  if (!deviceId || !core.verifyDeviceToken(deviceId, token)) {
    ws.close(4001, "Unauthorized device");
    return;
  }

  const drained = core.registerConnection(deviceId, (msg) => {
    if (ws.readyState === ws.OPEN) ws.send(msg);
  });
  console.log(`[CloudRelay] Device '${deviceId}' connected (drained ${drained.length} queued intents)`);

  ws.on("close", () => {
    core.unregisterConnection(deviceId);
    console.log(`[CloudRelay] Device '${deviceId}' disconnected`);
  });
});

setInterval(() => {
  const fired = core.evaluateCrons(new Date());
  if (fired.length > 0) console.log("[CloudRelay] Cron ticks:", fired);
}, 30_000);

server.listen(PORT, () => {
  console.log(`[CloudRelay] Listening on http://127.0.0.1:${PORT} (WS /ws)`);
});
