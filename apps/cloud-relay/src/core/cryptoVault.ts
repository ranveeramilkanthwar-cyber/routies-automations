import { createCipheriv, createDecipheriv, createHmac, pbkdf2Sync, randomBytes, timingSafeEqual } from "node:crypto";

const PREFIX = "enc:v1:";
const ITERATIONS = 310_000;

export function generateEphemeralSecret(bytes = 32): string {
  return randomBytes(bytes).toString("hex");
}

export function hashSecretSalted(secret: string): string {
  const salt = randomBytes(16);
  const derived = pbkdf2Sync(secret, salt, ITERATIONS, 32, "sha256");
  return `pbkdf2:v1:${ITERATIONS}:${salt.toString("base64")}:${derived.toString("base64")}`;
}

export function verifySaltedSecretHash(secret: string, stored: string): boolean {
  const parts = stored.split(":");
  if (parts.length !== 5 || parts[0] !== "pbkdf2" || parts[1] !== "v1") return false;
  const iters = Number(parts[2]);
  if (!Number.isFinite(iters) || iters < 10_000) return false;
  const salt = Buffer.from(parts[3], "base64");
  const expected = Buffer.from(parts[4], "base64");
  const actual = pbkdf2Sync(secret, salt, iters, expected.length, "sha256");
  return actual.length === expected.length && timingSafeEqual(actual, expected);
}

export function encryptAesGcm(plaintext: string, passphrase: string): string {
  const salt = randomBytes(16);
  const nonce = randomBytes(12);
  const key = pbkdf2Sync(passphrase, salt, ITERATIONS, 32, "sha256");
  const cipher = createCipheriv("aes-256-gcm", key, nonce);
  const encrypted = Buffer.concat([cipher.update(plaintext, "utf8"), cipher.final()]);
  const tag = cipher.getAuthTag();
  key.fill(0);
  return `${PREFIX}${salt.toString("base64")}:${nonce.toString("base64")}:${tag.toString("base64")}:${encrypted.toString("base64")}`;
}

export function decryptAesGcm(envelope: string, passphrase: string): string {
  if (!envelope.startsWith(PREFIX)) throw new Error("Invalid encrypted envelope prefix");
  const parts = envelope.slice(PREFIX.length).split(":");
  if (parts.length !== 4) throw new Error("Malformed AES-GCM envelope");
  const [saltB64, nonceB64, tagB64, dataB64] = parts;
  const key = pbkdf2Sync(passphrase, Buffer.from(saltB64, "base64"), ITERATIONS, 32, "sha256");
  try {
    const decipher = createDecipheriv("aes-256-gcm", key, Buffer.from(nonceB64, "base64"));
    decipher.setAuthTag(Buffer.from(tagB64, "base64"));
    const plain = Buffer.concat([decipher.update(Buffer.from(dataB64, "base64")), decipher.final()]);
    return plain.toString("utf8");
  } finally {
    key.fill(0);
  }
}

export function computeHmacSha256(secret: string, payload: string): string {
  return createHmac("sha256", secret).update(payload).digest("hex");
}
