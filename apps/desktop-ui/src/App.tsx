import { useEffect, useRef, useState } from "react";
import {
  Activity,
  Briefcase,
  Cloud,
  Cpu,
  Gamepad2,
  Moon,
  Play,
  Plus,
  ShieldAlert,
  Sparkles,
  Video,
  Zap
} from "lucide-react";
import type { RoutineBundle, RoutineDefinition } from "@routines/schema";
import starterTemplates from "../../../templates/starter-routines.json";
import {
  activateMode,
  compileNaturalLanguage,
  deactivateMode,
  fetchBundle,
  fetchLenovoStatus,
  fetchState,
  resolveApproval,
  runAutonomousTask,
  runRoutineNow,
  saveBundle,
  updateCloudConfig,
  type EngineStateResponse
} from "./api";
import { RoutineBuilderModal } from "./RoutineBuilderModal";

const MODE_ICONS: Record<string, JSX.Element> = {
  briefcase: <Briefcase size={20} />,
  gamepad: <Gamepad2 size={20} />,
  video: <Video size={20} />,
  moon: <Moon size={20} />
};

export default function App() {
  const [bundle, setBundle] = useState<RoutineBundle>(starterTemplates as RoutineBundle);
  const [engineOnline, setEngineOnline] = useState(false);
  const [state, setState] = useState<EngineStateResponse | null>(null);
  const [lenovoStatus, setLenovoStatus] = useState<{ ok: boolean; message: string } | null>(null);
  const [tab, setTab] = useState<"routines" | "sensors" | "cloud" | "audit">("routines");
  const [prompt, setPrompt] = useState("");
  const [editing, setEditing] = useState<RoutineDefinition | null | "new">(null);

  const [cloudUrl, setCloudUrl] = useState("http://127.0.0.1:8787");
  const [cloudWs, setCloudWs] = useState("ws://127.0.0.1:8787/ws");
  const [cloudEnabled, setCloudEnabled] = useState(true);
  const [cloudSecret, setCloudSecret] = useState("");
  const [aiApiKey, setAiApiKey] = useState("");
  const cloudFormHydrated = useRef(false);

  async function refresh() {
    try {
      const [b, s, lenovo] = await Promise.all([fetchBundle(), fetchState(), fetchLenovoStatus()]);
      setBundle(b);
      setState(s);
      setLenovoStatus(lenovo);
      setEngineOnline(true);
      if (!cloudFormHydrated.current) {
        cloudFormHydrated.current = true;
        setCloudEnabled(s.cloud.enabled);
        setCloudUrl(s.cloud.relayHttpUrl);
        setCloudWs(s.cloud.relayWsUrl);
      }
    } catch {
      setEngineOnline(false);
    }
  }

  useEffect(() => {
    void refresh();
    const id = setInterval(() => void refresh(), 2500);
    return () => clearInterval(id);
  }, []);

  async function persistBundle(next: RoutineBundle) {
    setBundle(next);
    if (engineOnline) await saveBundle(next);
  }

  async function handleToggleRoutine(id: string) {
    const next: RoutineBundle = {
      ...bundle,
      routines: bundle.routines.map((r) => (r.id === id ? { ...r, enabled: !r.enabled } : r))
    };
    await persistBundle(next);
  }

  async function handleSaveRoutine(routine: RoutineDefinition) {
    const exists = bundle.routines.some((r) => r.id === routine.id);
    const routines = exists
      ? bundle.routines.map((r) => (r.id === routine.id ? routine : r))
      : [routine, ...bundle.routines];
    await persistBundle({ ...bundle, routines });
    setEditing(null);
  }

  async function handleCompilePrompt() {
    if (!prompt.trim()) return;
    if (engineOnline) {
      const compiled = await compileNaturalLanguage(prompt);
      setEditing(compiled);
    } else {
      setEditing({
        id: `ai_draft_${Date.now().toString().slice(-4)}`,
        name: prompt.slice(0, 42),
        description: `Compiled draft: ${prompt}`,
        category: "ai",
        enabled: true,
        target: "local",
        trigger: { logic: "ALL", conditions: [{ sensor: "power.ac_connected", op: "eq", value: false }] },
        actions: [{ action: "display.refresh_rate", params: { hz: 60 }, reversible: true }],
        on_exit: "auto_reverse"
      });
    }
    setPrompt("");
  }

  async function handleRunAutonomousNow() {
    if (!prompt.trim() || !engineOnline) return;
    await runAutonomousTask(prompt);
    setPrompt("");
    await refresh();
  }

  const activeModeId = state?.activeModeId ?? null;
  const activeRoutines = new Set(state?.activeRoutineIds ?? []);

  return (
    <div className="app-shell">
      <header className="topbar">
        <div className="brand">
          <h1>Modes &amp; Routines</h1>
          <p>Windows 11 &middot; Lenovo Vantage WMI &middot; Reversible Engine &middot; 24/7 Cloud &amp; AI</p>
        </div>
        <div className="status-pills">
          <span className={`pill ${engineOnline ? "ok" : "warn"}`}>
            <Zap size={14} /> {engineOnline ? "Local Engine Live" : "Preview Mode (Start Routines.Host)"}
          </span>
          <span className={`pill ${lenovoStatus?.ok ? "ok" : "warn"}`}>
            <Cpu size={14} /> {lenovoStatus?.ok ? "Lenovo LOQ Bridge Ready" : "Lenovo Bridge Optional"}
          </span>
          <span className={`pill ${state?.cloud.connected ? "ok" : ""}`}>
            <Cloud size={14} /> {state?.cloud.connected ? "Cloud Tunnel Connected" : "Cloud Offline"}
          </span>
        </div>
      </header>

      <div className="ai-bar">
        <Sparkles size={18} color="#93c5fd" style={{ marginTop: 4 }} />
        <input
          value={prompt}
          onChange={(e) => setPrompt(e.target.value)}
          onKeyDown={(e) => e.key === "Enter" && void handleCompilePrompt()}
          placeholder="Give an autonomous task or routine: e.g. 'open antigravity -> in antigravity open folder m:\\routies automations' or 'when unplugged below 30% set 60Hz'"
        />
        <button className="btn" onClick={() => void handleCompilePrompt()}>Build Routine</button>
        <button className="btn primary" disabled={!engineOnline} onClick={() => void handleRunAutonomousNow()}>
          <Play size={14} /> Run Task Now
        </button>
      </div>

      {state?.pendingApprovals?.map((req) => (
        <div className="approval-banner" key={req.approvalId}>
          <div style={{ display: "flex", alignItems: "center", gap: 10 }}>
            <ShieldAlert size={20} color="#fcd34d" />
            <div>
              <strong>Trust Tier 3 Approval: {req.routineName}</strong>
              <div style={{ fontSize: "0.84rem", color: "#fde68a" }}>{req.summary}</div>
            </div>
          </div>
          <div style={{ display: "flex", gap: 8 }}>
            <button className="btn primary small" onClick={() => void resolveApproval(req.approvalId, "once").then(refresh)}>Approve Once</button>
            <button className="btn small" onClick={() => void resolveApproval(req.approvalId, "always").then(refresh)}>Allow Always</button>
            <button className="btn danger small" onClick={() => void resolveApproval(req.approvalId, "deny").then(refresh)}>Skip</button>
          </div>
        </div>
      ))}

      <div className="section-title">
        <span>Modes (Mutually Exclusive Presets)</span>
        {activeModeId && (
          <button className="btn small" onClick={() => void deactivateMode().then(refresh)}>Turn Off Active Mode</button>
        )}
      </div>

      <div className="modes-grid">
        {bundle.modes.map((mode) => {
          const isActive = activeModeId === mode.id;
          return (
            <button
              key={mode.id}
              className={`mode-card ${isActive ? "active" : ""}`}
              onClick={() => void (isActive ? deactivateMode() : activateMode(mode.id)).then(refresh)}
            >
              <div style={{ color: mode.color ?? "#93c5fd" }}>{MODE_ICONS[mode.icon ?? "briefcase"] ?? <Zap size={20} />}</div>
              <h3>{mode.name}</h3>
              <span>{isActive ? "Active now (tap to reverse)" : `${mode.actions.length} reversible actions`}</span>
            </button>
          );
        })}
      </div>

      <nav className="tabs">
        <button className={`tab ${tab === "routines" ? "active" : ""}`} onClick={() => setTab("routines")}>
          Routines ({bundle.routines.length})
        </button>
        <button className={`tab ${tab === "sensors" ? "active" : ""}`} onClick={() => setTab("sensors")}>
          Live Sensors &amp; State Stack
        </button>
        <button className={`tab ${tab === "cloud" ? "active" : ""}`} onClick={() => setTab("cloud")}>
          Cloud &amp; Phone Bridge
        </button>
        <button className={`tab ${tab === "audit" ? "active" : ""}`} onClick={() => setTab("audit")}>
          Audit Timeline
        </button>
        <button className="btn primary small" style={{ marginLeft: "auto" }} onClick={() => setEditing("new")}>
          <Plus size={14} /> New Routine
        </button>
      </nav>

      {tab === "routines" && (
        <div className="routines-grid">
          {bundle.routines.map((r) => {
            const running = activeRoutines.has(r.id);
            return (
              <div className={`routine-card ${running ? "running" : ""}`} key={r.id}>
                <div className="card-head">
                  <div>
                    <h3>{r.name}</h3>
                    <p className="card-desc">{r.description || "Custom user automation"}</p>
                  </div>
                  <button
                    className={`switch ${r.enabled ? "on" : ""}`}
                    onClick={() => void handleToggleRoutine(r.id)}
                    aria-label={`Toggle ${r.name}`}
                  />
                </div>

                <div className="chips">
                  {r.trigger.conditions.map((c, i) => (
                    <span className="chip if" key={`if-${i}`}>
                      {"sensor" in c ? `IF ${c.sensor} ${c.op} ${JSON.stringify(c.value ?? "")}` : `GROUP(${c.logic})`}
                    </span>
                  ))}
                  {r.actions.map((a, i) => (
                    <span className="chip then" key={`act-${i}`}>
                      THEN {a.action}
                    </span>
                  ))}
                  {r.trust_tier === 3 && <span className="chip tier3">Tier 3 Approval</span>}
                  {r.on_exit !== "keep" && <span className="chip">Auto-Reverse</span>}
                </div>

                <div className="card-footer">
                  <span style={{ fontSize: "0.78rem", color: running ? "#6ee7b7" : "#94a3b8" }}>
                    {running ? "● Active" : `${r.target ?? "local"} · P${r.priority ?? 20}`}
                  </span>
                  <div style={{ display: "flex", gap: 8 }}>
                    <button className="btn small" onClick={() => void runRoutineNow(r.id).then(refresh)}>
                      <Play size={12} /> Run
                    </button>
                    <button className="btn small" onClick={() => setEditing(r)}>Edit</button>
                  </div>
                </div>
              </div>
            );
          })}
        </div>
      )}

      {tab === "sensors" && (
        <div className="panel">
          <h3 style={{ marginTop: 0, display: "flex", alignItems: "center", gap: 8 }}>
            <Activity size={18} /> Reversible State Stack &amp; Live Windows/Lenovo Sensors
          </h3>
          {state?.activeLayers?.length ? (
            <table className="table" style={{ marginBottom: 20 }}>
              <thead>
                <tr><th>Resource</th><th>Owner</th><th>Priority</th><th>Desired</th><th>Override</th></tr>
              </thead>
              <tbody>
                {state.activeLayers.map((l, i) => (
                  <tr key={i}>
                    <td><code>{l.resourceKey}</code></td>
                    <td>{l.ownerId}</td>
                    <td>{l.priority}</td>
                    <td><code>{JSON.stringify(l.desiredValue)}</code></td>
                    <td>{l.userOverridden ? "User Override Active" : "Managed"}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          ) : (
            <p className="card-desc" style={{ marginBottom: 18 }}>No active reversible overrides — system is currently at baseline.</p>
          )}
          <table className="table">
            <thead>
              <tr><th>Sensor Key</th><th>Live Value</th></tr>
            </thead>
            <tbody>
              {Object.entries(state?.sensors ?? {}).map(([k, v]) => (
                <tr key={k}>
                  <td><code>{k}</code></td>
                  <td><code>{JSON.stringify(v)}</code></td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}

      {tab === "cloud" && (
        <div className="panel">
          <h3 style={{ marginTop: 0 }}>24/7 Cloud Relay &amp; Samsung Phone Bridge</h3>
          <div className="form-row">
            <label>
              <input type="checkbox" checked={cloudEnabled} onChange={(e) => setCloudEnabled(e.target.checked)} /> Enable Cloud Relay
            </label>
          </div>
          <div className="form-row">
            <input className="input" style={{ flex: 1 }} value={cloudUrl} onChange={(e) => setCloudUrl(e.target.value)} placeholder="Relay HTTP URL" />
            <input className="input" style={{ flex: 1 }} value={cloudWs} onChange={(e) => setCloudWs(e.target.value)} placeholder="Relay WS URL" />
            <input className="input" type="password" value={cloudSecret} onChange={(e) => setCloudSecret(e.target.value)} placeholder="Shared Secret" />
            <input className="input" type="password" value={aiApiKey} onChange={(e) => setAiApiKey(e.target.value)} placeholder="Optional Gemini API Key (full LLM planner)" />
            <button
              className="btn primary"
              onClick={() => void updateCloudConfig({
                enabled: cloudEnabled,
                relayHttpUrl: cloudUrl,
                relayWsUrl: cloudWs,
                sharedSecret: cloudSecret || undefined,
                aiApiKey: aiApiKey || undefined
              }).then(refresh)}
            >
              Save &amp; Reconnect
            </button>
          </div>
          <p className="card-desc">
            Trigger your laptop from Samsung Modes &amp; Routines on your phone (or Tasker / curl / n8n) via signed webhook:
          </p>
          <pre className="codebox">{`POST ${cloudUrl}/api/phone/webhook
Headers:
  Content-Type: application/json
  x-webhook-secret: <your-secret>
Body:
  { "deviceId": "${state?.cloud.deviceId ?? "loq-laptop"}", "mode": "away" }`}</pre>
        </div>
      )}

      {tab === "audit" && (
        <div className="panel">
          <h3 style={{ marginTop: 0 }}>Execution &amp; Reversal Timeline</h3>
          <table className="table">
            <thead>
              <tr><th>Time</th><th>Routine / Mode</th><th>Event</th><th>Details</th></tr>
            </thead>
            <tbody>
              {(state?.audit ?? []).map((a) => (
                <tr key={a.id}>
                  <td>{new Date(a.timestampUtc).toLocaleTimeString()}</td>
                  <td>{a.ownerName}</td>
                  <td><code>{a.eventType}</code></td>
                  <td style={{ color: a.success ? "#cbd5e1" : "#fca5a5" }}>{a.summary}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}

      {editing && (
        <RoutineBuilderModal
          initial={editing === "new" ? null : editing}
          onSave={(r) => void handleSaveRoutine(r)}
          onClose={() => setEditing(null)}
        />
      )}
    </div>
  );
}
