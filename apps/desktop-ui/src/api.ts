import type { RoutineBundle, RoutineDefinition } from "@routines/schema";

const ENGINE_URL =
  import.meta.env.VITE_ENGINE_URL ??
  (typeof window !== "undefined" && window.location.port === "48321" ? "" : "http://127.0.0.1:48321");

export interface EngineStateResponse {
  activeModeId: string | null;
  activeRoutineIds: string[];
  sensors: Record<string, unknown>;
  activeLayers: Array<{
    ownerId: string;
    resourceKey: string;
    actionName: string;
    priority: number;
    desiredValue: unknown;
    userOverridden: boolean;
  }>;
  pendingApprovals: Array<{
    approvalId: string;
    routineId: string;
    routineName: string;
    actionName: string;
    summary: string;
  }>;
  audit: Array<{
    id: number;
    timestampUtc: string;
    ownerId: string;
    ownerName: string;
    eventType: string;
    summary: string;
    success: boolean;
  }>;
  cloud: {
    enabled: boolean;
    connected: boolean;
    lastSyncUtc: string | null;
    relayHttpUrl: string;
    relayWsUrl: string;
    deviceId: string;
  };
}

export async function fetchBundle(): Promise<RoutineBundle> {
  const res = await fetch(`${ENGINE_URL}/api/bundle`);
  if (!res.ok) throw new Error(`HTTP ${res.status}`);
  return res.json();
}

export async function saveBundle(bundle: RoutineBundle): Promise<void> {
  const res = await fetch(`${ENGINE_URL}/api/bundle`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(bundle)
  });
  if (!res.ok) throw new Error(`HTTP ${res.status}`);
}

export async function fetchState(): Promise<EngineStateResponse> {
  const res = await fetch(`${ENGINE_URL}/api/state`);
  if (!res.ok) throw new Error(`HTTP ${res.status}`);
  return res.json();
}

export async function activateMode(id: string): Promise<void> {
  await fetch(`${ENGINE_URL}/api/modes/${encodeURIComponent(id)}/activate`, { method: "POST" });
}

export async function deactivateMode(): Promise<void> {
  await fetch(`${ENGINE_URL}/api/modes/deactivate`, { method: "POST" });
}

export async function runRoutineNow(id: string): Promise<void> {
  await fetch(`${ENGINE_URL}/api/routines/${encodeURIComponent(id)}/run`, { method: "POST" });
}

export async function resolveApproval(approvalId: string, decision: "once" | "always" | "deny"): Promise<void> {
  await fetch(`${ENGINE_URL}/api/approvals/${encodeURIComponent(approvalId)}`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ decision })
  });
}

export async function compileNaturalLanguage(prompt: string): Promise<RoutineDefinition> {
  const res = await fetch(`${ENGINE_URL}/api/ai/compile`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ prompt })
  });
  if (!res.ok) throw new Error(`HTTP ${res.status}`);
  return res.json();
}

export async function runAutonomousTask(prompt: string): Promise<{ ok: boolean; routine: RoutineDefinition }> {
  const res = await fetch(`${ENGINE_URL}/api/ai/run`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ prompt })
  });
  if (!res.ok) throw new Error(`HTTP ${res.status}`);
  return res.json();
}

export async function fetchLenovoStatus(): Promise<{ ok: boolean; message: string; data?: Record<string, unknown> }> {
  const res = await fetch(`${ENGINE_URL}/api/lenovo/status`);
  return res.json();
}

export async function updateCloudConfig(cfg: {
  enabled: boolean;
  relayHttpUrl: string;
  relayWsUrl: string;
  sharedSecret?: string;
  aiApiKey?: string;
}): Promise<void> {
  await fetch(`${ENGINE_URL}/api/cloud/config`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(cfg)
  });
}
