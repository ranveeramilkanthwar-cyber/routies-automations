import test from "node:test";
import assert from "node:assert/strict";
import { decryptAesGcm, encryptAesGcm, hashSecretSalted, verifySaltedSecretHash } from "../core/cryptoVault.js";
import { CloudRelayCore } from "../core/relayCore.js";

test("delivers immediately when online and signs payload with HMAC", () => {
  const core = new CloudRelayCore("secret-key");
  const received: string[] = [];
  core.registerConnection("loq-laptop", (msg) => received.push(msg));

  const res = core.enqueueOrDeliver("loq-laptop", { kind: "activate_mode", modeId: "work" });
  assert.equal(res.status, "delivered");
  assert.equal(received.length, 1);

  const envelope = JSON.parse(received[0]);
  assert.equal(envelope.type, "intent");
  assert.equal(envelope.signature, core.computeHmac(JSON.stringify(envelope.payload)));
});

test("queues intents while asleep, expires stale TTL, and drains live items on reconnect", () => {
  const core = new CloudRelayCore("secret-key");
  const t0 = 1_000_000;

  // Short TTL intent expires before reconnect
  core.enqueueOrDeliver("loq-laptop", { kind: "run_routine", routineId: "stale" }, 5, t0);
  // Longer TTL phone away event survives
  core.enqueueOrDeliver("loq-laptop", { kind: "sensor_patch", sensors: { "cloud.phone_mode": "away" } }, 120, t0);

  assert.equal(core.getPendingQueue("loq-laptop", t0 + 1000).length, 2);

  const delivered: string[] = [];
  const drained = core.registerConnection("loq-laptop", (msg) => delivered.push(msg), t0 + 30_000);

  assert.equal(drained.length, 1);
  assert.equal(delivered.length, 1);
  const env = JSON.parse(delivered[0]);
  assert.equal(env.type, "wake_queue_drain");
  assert.equal(env.payload.sensors["cloud.phone_mode"], "away");
});

test("24/7 cloud cron queues routine when laptop is asleep and prevents duplicate same-day firing", () => {
  const core = new CloudRelayCore("secret-key");
  core.upsertCron({
    id: "morning_brief",
    name: "Morning Brief",
    hhmmUtc: "08:30",
    deviceId: "loq-laptop",
    intentPayload: { kind: "run_routine", routineId: "morning_brief" },
    wakeTtlSeconds: 7200
  });

  const targetTime = new Date("2026-12-18T08:30:10.000Z");
  const first = core.evaluateCrons(targetTime);
  const second = core.evaluateCrons(targetTime);

  assert.equal(first.length, 1);
  assert.equal(first[0].status, "queued");
  assert.equal(second.length, 0);
});

test("encrypts sensitive payloads with AES-256-GCM and verifies PBKDF2 hashes", () => {
  const secret = "runtime-passphrase";
  const envelope = encryptAesGcm("webhook-token-xyz", secret);
  assert.ok(envelope.startsWith("enc:v1:"));
  assert.ok(!envelope.includes("webhook-token-xyz"));
  assert.equal(decryptAesGcm(envelope, secret), "webhook-token-xyz");

  const hash = hashSecretSalted("user-pin-secret");
  assert.equal(verifySaltedSecretHash("user-pin-secret", hash), true);
  assert.equal(verifySaltedSecretHash("wrong-pin", hash), false);
});
