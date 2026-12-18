import { createHmac, timingSafeEqual, randomUUID } from "node:crypto";
import type { CloudRelayEnvelope } from "@routines/schema";

export interface QueuedIntent {
  id: string;
  deviceId: string;
  payload: Record<string, unknown>;
  createdAtMs: number;
  expiresAtMs: number;
}

export interface CloudCronRule {
  id: string;
  name: string;
  hhmmUtc: string; // e.g. "03:30"
  deviceId: string;
  intentPayload: Record<string, unknown>;
  wakeTtlSeconds: number;
  webhookUrl?: string;
  lastRunDateUtc?: string;
}

export interface OutboundLogEntry {
  id: string;
  deviceId: string;
  channel: string;
  message: string;
  timestamp: string;
}

export type DeviceSender = (envelopeJson: string) => void;

export class CloudRelayCore {
  private readonly connections = new Map<string, DeviceSender>();
  private readonly wakeQueue = new Map<string, QueuedIntent[]>();
  private readonly crons = new Map<string, CloudCronRule>();
  private readonly outboundLogs: OutboundLogEntry[] = [];

  constructor(private readonly sharedSecret: string) {}

  computeHmac(data: string): string {
    return createHmac("sha256", this.sharedSecret).update(data).digest("hex");
  }

  verifyDeviceToken(deviceId: string, providedToken: string | undefined): boolean {
    if (!providedToken) return false;
    const expected = this.computeHmac(deviceId);
    const a = Buffer.from(expected, "utf8");
    const b = Buffer.from(providedToken.toLowerCase(), "utf8");
    return a.length === b.length && timingSafeEqual(a, b);
  }

  registerConnection(deviceId: string, sender: DeviceSender, nowMs = Date.now()): QueuedIntent[] {
    this.connections.set(deviceId, sender);
    return this.drainWakeQueue(deviceId, nowMs);
  }

  unregisterConnection(deviceId: string): void {
    this.connections.delete(deviceId);
  }

  isDeviceOnline(deviceId: string): boolean {
    return this.connections.has(deviceId);
  }

  getPendingQueue(deviceId: string, nowMs = Date.now()): QueuedIntent[] {
    const items = (this.wakeQueue.get(deviceId) ?? []).filter((q) => q.expiresAtMs > nowMs);
    this.wakeQueue.set(deviceId, items);
    return items;
  }

  enqueueOrDeliver(
    deviceId: string,
    payload: Record<string, unknown>,
    ttlSeconds = 3600,
    nowMs = Date.now()
  ): { status: "delivered" | "queued"; id: string } {
    const id = randomUUID();
    const sender = this.connections.get(deviceId);
    if (sender) {
      sender(this.buildSignedEnvelope("intent", deviceId, id, payload, nowMs));
      return { status: "delivered", id };
    }

    const list = this.getPendingQueue(deviceId, nowMs);
    list.push({
      id,
      deviceId,
      payload,
      createdAtMs: nowMs,
      expiresAtMs: nowMs + Math.max(1, ttlSeconds) * 1000
    });
    this.wakeQueue.set(deviceId, list);
    return { status: "queued", id };
  }

  drainWakeQueue(deviceId: string, nowMs = Date.now()): QueuedIntent[] {
    const sender = this.connections.get(deviceId);
    if (!sender) return [];
    const valid = this.getPendingQueue(deviceId, nowMs);
    this.wakeQueue.set(deviceId, []);
    for (const item of valid) {
      sender(this.buildSignedEnvelope("wake_queue_drain", deviceId, item.id, item.payload, nowMs));
    }
    return valid;
  }

  handlePhoneWebhook(body: {
    deviceId: string;
    mode?: string;
    event?: string;
    ttlSeconds?: number;
  }): { status: "delivered" | "queued"; id: string } {
    const payload: Record<string, unknown> = body.mode
      ? { kind: "sensor_patch", sensors: { "cloud.phone_mode": body.mode } }
      : { kind: "sensor_patch", sensors: { "cloud.last_webhook_event": body.event ?? "phone_ping" } };

    return this.enqueueOrDeliver(body.deviceId, payload, body.ttlSeconds ?? 600);
  }

  upsertCron(rule: CloudCronRule): void {
    this.crons.set(rule.id, rule);
  }

  listCrons(): CloudCronRule[] {
    return Array.from(this.crons.values());
  }

  evaluateCrons(now = new Date()): Array<{ cronId: string; status: "delivered" | "queued" }> {
    const hhmm = now.toISOString().slice(11, 16);
    const dateStr = now.toISOString().slice(0, 10);
    const results: Array<{ cronId: string; status: "delivered" | "queued" }> = [];

    for (const rule of this.crons.values()) {
      if (rule.hhmmUtc === hhmm && rule.lastRunDateUtc !== dateStr) {
        rule.lastRunDateUtc = dateStr;
        const delivery = this.enqueueOrDeliver(rule.deviceId, rule.intentPayload, rule.wakeTtlSeconds, now.getTime());
        results.push({ cronId: rule.id, status: delivery.status });
      }
    }
    return results;
  }

  recordOutbound(entry: Omit<OutboundLogEntry, "id">): OutboundLogEntry {
    const saved: OutboundLogEntry = { id: randomUUID(), ...entry };
    this.outboundLogs.unshift(saved);
    if (this.outboundLogs.length > 200) this.outboundLogs.length = 200;
    return saved;
  }

  getOutboundLogs(): OutboundLogEntry[] {
    return [...this.outboundLogs];
  }

  private buildSignedEnvelope(
    type: CloudRelayEnvelope["type"],
    deviceId: string,
    id: string,
    payload: Record<string, unknown>,
    nowMs: number
  ): string {
    const payloadJson = JSON.stringify(payload);
    const envelope: CloudRelayEnvelope = {
      type,
      id,
      timestamp: new Date(nowMs).toISOString(),
      deviceId,
      payload,
      signature: this.computeHmac(payloadJson)
    };
    return JSON.stringify(envelope);
  }
}
