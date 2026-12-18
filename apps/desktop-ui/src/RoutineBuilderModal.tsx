import { useState } from "react";
import {
  ACTION_CATALOG,
  SENSOR_CATALOG,
  type ActionStep,
  type Condition,
  type ConditionOperator,
  type RoutineDefinition
} from "@routines/schema";
import { Plus, Trash2, X } from "lucide-react";

interface Props {
  initial?: RoutineDefinition | null;
  onSave: (routine: RoutineDefinition) => void;
  onClose: () => void;
}

function parseInputValue(raw: string): string | number | boolean {
  const t = raw.trim();
  if (t === "true") return true;
  if (t === "false") return false;
  if (t !== "" && !Number.isNaN(Number(t))) return Number(t);
  return raw;
}

export function RoutineBuilderModal({ initial, onSave, onClose }: Props) {
  const [name, setName] = useState(initial?.name ?? "My Custom Routine");
  const [description, setDescription] = useState(initial?.description ?? "");
  const [category, setCategory] = useState<RoutineDefinition["category"]>(initial?.category ?? "custom");
  const [target, setTarget] = useState<NonNullable<RoutineDefinition["target"]>>(initial?.target ?? "local");
  const [logic, setLogic] = useState<"ALL" | "ANY">(initial?.trigger.logic ?? "ALL");
  const [onExit, setOnExit] = useState<"auto_reverse" | "keep">(initial?.on_exit ?? "auto_reverse");
  const [trustTier, setTrustTier] = useState<1 | 2 | 3>(initial?.trust_tier ?? 1);
  const [priority, setPriority] = useState<number>(initial?.priority ?? 30);

  const initialConds = (initial?.trigger.conditions ?? [{ sensor: "power.ac_connected", op: "eq", value: false }])
    .filter((c): c is Condition => "sensor" in c);
  const [conditions, setConditions] = useState<Condition[]>(initialConds);
  const [actions, setActions] = useState<ActionStep[]>(
    initial?.actions ?? [{ action: "display.refresh_rate", params: { hz: 60 }, reversible: true, resource_key: "display.refresh_rate" }]
  );

  function addCondition() {
    setConditions([...conditions, { sensor: SENSOR_CATALOG[0].id, op: "eq", value: true }]);
  }

  function addAction() {
    const first = ACTION_CATALOG[0];
    const defaults: Record<string, unknown> = {};
    for (const [k, v] of Object.entries(first.paramsSchema)) {
      if (v.default !== undefined) defaults[k] = v.default;
    }
    setActions([
      ...actions,
      { action: first.id, params: defaults, reversible: first.reversibleDefault, resource_key: first.resourceKey }
    ]);
  }

  function handleSubmit() {
    const slug = name
      .toLowerCase()
      .replace(/[^a-z0-9]+/g, "_")
      .replace(/^_|_$/g, "");
    onSave({
      id: initial?.id ?? `custom_${slug || "routine"}_${Date.now().toString().slice(-4)}`,
      name,
      description,
      category,
      enabled: initial?.enabled ?? true,
      target,
      priority,
      trust_tier: trustTier,
      trigger_kind: "state",
      trigger: { logic, conditions },
      actions,
      on_exit: onExit
    });
  }

  return (
    <div className="modal-backdrop">
      <div className="modal">
        <div className="card-head" style={{ marginBottom: 16 }}>
          <div>
            <h2 style={{ margin: 0 }}>{initial ? "Edit Routine" : "Create Custom Routine"}</h2>
            <p className="card-desc">Define triggers (If), actions (Then), reversibility, and trust tier.</p>
          </div>
          <button className="btn small" onClick={onClose}><X size={16} /></button>
        </div>

        <div className="form-row">
          <input className="input" style={{ flex: 2 }} value={name} onChange={(e) => setName(e.target.value)} placeholder="Routine name" />
          <select value={category} onChange={(e) => setCategory(e.target.value as RoutineDefinition["category"])}>
            <option value="system">System</option>
            <option value="hardware">Lenovo Hardware</option>
            <option value="focus">Focus</option>
            <option value="files">Files</option>
            <option value="cloud">Cloud</option>
            <option value="ai">AI</option>
            <option value="custom">Custom</option>
          </select>
          <select value={target} onChange={(e) => setTarget(e.target.value as "local" | "cloud" | "hybrid")}>
            <option value="local">Local Laptop</option>
            <option value="hybrid">Hybrid (Laptop + Cloud)</option>
            <option value="cloud">24/7 Cloud</option>
          </select>
        </div>

        <div className="form-row">
          <input className="input" style={{ width: "100%" }} value={description} onChange={(e) => setDescription(e.target.value)} placeholder="Description (optional)" />
        </div>

        <div className="form-row">
          <label>Priority: <input className="input" type="number" style={{ width: 72 }} value={priority} onChange={(e) => setPriority(Number(e.target.value))} /></label>
          <label>
            Trust Tier:{" "}
            <select value={trustTier} onChange={(e) => setTrustTier(Number(e.target.value) as 1 | 2 | 3)}>
              <option value={1}>Tier 1 — Silent Auto</option>
              <option value={2}>Tier 2 — Auto + Notify</option>
              <option value={3}>Tier 3 — Ask Before Running</option>
            </select>
          </label>
          <label>
            When routine ends:{" "}
            <select value={onExit} onChange={(e) => setOnExit(e.target.value as "auto_reverse" | "keep")}>
              <option value="auto_reverse">Reverse actions automatically</option>
              <option value="keep">Keep applied changes</option>
            </select>
          </label>
        </div>

        <div className="section-title">
          <span>IF ({logic === "ALL" ? "All conditions match" : "Any condition matches"})</span>
          <div style={{ display: "flex", gap: 8 }}>
            <select value={logic} onChange={(e) => setLogic(e.target.value as "ALL" | "ANY")}>
              <option value="ALL">ALL (AND)</option>
              <option value="ANY">ANY (OR)</option>
            </select>
            <button className="btn small" onClick={addCondition}><Plus size={14} /> Add Condition</button>
          </div>
        </div>

        {conditions.map((c, idx) => (
          <div className="form-row" key={idx}>
            <select
              value={c.sensor}
              onChange={(e) => {
                const next = [...conditions];
                next[idx] = { ...c, sensor: e.target.value };
                setConditions(next);
              }}
            >
              {SENSOR_CATALOG.map((s) => (
                <option key={s.id} value={s.id}>{s.label} ({s.id})</option>
              ))}
            </select>
            <select
              value={c.op}
              onChange={(e) => {
                const next = [...conditions];
                next[idx] = { ...c, op: e.target.value as ConditionOperator };
                setConditions(next);
              }}
            >
              {["eq", "neq", "gt", "gte", "lt", "lte", "contains", "in", "between", "changed"].map((op) => (
                <option key={op} value={op}>{op}</option>
              ))}
            </select>
            <input
              className="input"
              style={{ flex: 1 }}
              value={Array.isArray(c.value) ? JSON.stringify(c.value) : String(c.value ?? "")}
              onChange={(e) => {
                const next = [...conditions];
                const raw = e.target.value;
                let parsed: Condition["value"] = parseInputValue(raw);
                if (raw.trim().startsWith("[")) {
                  try { parsed = JSON.parse(raw); } catch { /* keep raw */ }
                }
                next[idx] = { ...c, value: parsed };
                setConditions(next);
              }}
              placeholder="Value (e.g. true, 30, [23:00, 07:00])"
            />
            <button className="btn small danger" onClick={() => setConditions(conditions.filter((_, i) => i !== idx))}>
              <Trash2 size={14} />
            </button>
          </div>
        ))}

        <div className="section-title">
          <span>THEN (Execute Actions)</span>
          <button className="btn small" onClick={addAction}><Plus size={14} /> Add Action</button>
        </div>

        {actions.map((a, idx) => (
          <div className="form-row" key={idx}>
            <select
              value={a.action}
              onChange={(e) => {
                const meta = ACTION_CATALOG.find((x) => x.id === e.target.value);
                const next = [...actions];
                next[idx] = {
                  action: e.target.value,
                  params: meta
                    ? Object.fromEntries(Object.entries(meta.paramsSchema).map(([k, v]) => [k, v.default ?? ""]))
                    : {},
                  reversible: meta?.reversibleDefault ?? false,
                  resource_key: meta?.resourceKey
                };
                setActions(next);
              }}
            >
              {ACTION_CATALOG.map((act) => (
                <option key={act.id} value={act.id}>{act.label} ({act.id})</option>
              ))}
            </select>
            <input
              className="input"
              style={{ flex: 1 }}
              value={JSON.stringify(a.params ?? {})}
              onChange={(e) => {
                const next = [...actions];
                try {
                  next[idx] = { ...a, params: JSON.parse(e.target.value) };
                  setActions(next);
                } catch { /* wait for valid JSON */ }
              }}
              placeholder='Params JSON e.g. {"hz": 60}'
            />
            <label style={{ fontSize: "0.8rem" }}>
              <input
                type="checkbox"
                checked={Boolean(a.reversible)}
                onChange={(e) => {
                  const next = [...actions];
                  next[idx] = { ...a, reversible: e.target.checked };
                  setActions(next);
                }}
              /> Reversible
            </label>
            <button className="btn small danger" onClick={() => setActions(actions.filter((_, i) => i !== idx))}>
              <Trash2 size={14} />
            </button>
          </div>
        ))}

        <div style={{ display: "flex", justifyContent: "flex-end", gap: 10, marginTop: 20 }}>
          <button className="btn" onClick={onClose}>Cancel</button>
          <button className="btn primary" onClick={handleSubmit}>Save Routine</button>
        </div>
      </div>
    </div>
  );
}
