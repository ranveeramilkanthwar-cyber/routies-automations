// Cloudflare Workers + Cron Trigger adapter sharing the exact CloudRelay protocol.
export interface Env {
  ROUTINES_CLOUD_SECRET: string;
  RELAY_STATE?: {
    get(key: string): Promise<string | null>;
    put(key: string, value: string): Promise<void>;
  };
}

export default {
  async fetch(request: Request, env: Env): Promise<Response> {
    const url = new URL(request.url);
    if (url.pathname === "/health") {
      return Response.json({ ok: true, runtime: "cloudflare-worker", time: new Date().toISOString() });
    }
    if (request.method === "POST" && url.pathname === "/api/phone/webhook") {
      if (request.headers.get("x-webhook-secret") !== env.ROUTINES_CLOUD_SECRET) {
        return Response.json({ error: "Unauthorized" }, { status: 401 });
      }
      const body = (await request.json()) as { deviceId: string; mode?: string; event?: string };
      // Persist to KV / Durable Object wake queue when deployed to Cloudflare
      if (env.RELAY_STATE) {
        const key = `queue:${body.deviceId}`;
        const existing = JSON.parse((await env.RELAY_STATE.get(key)) ?? "[]") as unknown[];
        existing.push({ ...body, queuedAt: new Date().toISOString() });
        await env.RELAY_STATE.put(key, JSON.stringify(existing));
      }
      return Response.json({ status: "queued", deviceId: body.deviceId });
    }
    return Response.json({ error: "Not found" }, { status: 404 });
  }
};
