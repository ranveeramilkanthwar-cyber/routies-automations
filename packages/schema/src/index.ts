export type TrustTier = 1 | 2 | 3;

export type ConditionOperator =
  | "eq"
  | "neq"
  | "gt"
  | "gte"
  | "lt"
  | "lte"
  | "contains"
  | "matches"
  | "in"
  | "between"
  | "changed";

export type SensorValue = string | number | boolean | string[] | null;

export interface Condition {
  sensor: string;
  op: ConditionOperator;
  value?: SensorValue | [number, number] | [string, string];
  negate?: boolean;
}

export interface TriggerGroup {
  logic: "ALL" | "ANY";
  conditions: Array<Condition | TriggerGroup>;
}

export function isTriggerGroup(node: Condition | TriggerGroup): node is TriggerGroup {
  return "logic" in node && Array.isArray((node as TriggerGroup).conditions);
}

export interface ActionStep {
  id?: string;
  action: string;
  params?: Record<string, unknown>;
  reversible?: boolean;
  resource_key?: string;
  trust_tier?: TrustTier;
  delay_ms?: number;
  save_as?: string;
  condition?: Condition;
}

export interface ModeDefinition {
  id: string;
  name: string;
  icon?: string;
  color?: string;
  priority?: number;
  auto_trigger?: TriggerGroup | null;
  actions: ActionStep[];
  on_exit?: "auto_reverse" | "keep";
}

export interface RoutineDefinition {
  id: string;
  name: string;
  description?: string;
  category?: "system" | "hardware" | "focus" | "files" | "cloud" | "ai" | "custom";
  enabled: boolean;
  target?: "local" | "cloud" | "hybrid";
  mode_id?: string | null;
  priority?: number;
  trust_tier?: TrustTier;
  debounce_ms?: number;
  cooldown_seconds?: number;
  trigger_kind?: "state" | "event" | "schedule";
  trigger: TriggerGroup;
  actions: ActionStep[];
  on_exit?: "auto_reverse" | "keep";
  cloud_cron?: string | null;
  wake_ttl_seconds?: number;
}

export interface RoutineBundle {
  version: "1.0";
  modes: ModeDefinition[];
  routines: RoutineDefinition[];
}

export interface SensorDescriptor {
  id: string;
  label: string;
  category: "power" | "network" | "display" | "apps" | "audio" | "hardware" | "time" | "files" | "cloud";
  valueType: "boolean" | "number" | "string" | "string[]";
  unit?: string;
  description: string;
}

export interface ActionDescriptor {
  id: string;
  label: string;
  category: "display" | "audio" | "power" | "lenovo" | "system" | "apps" | "files" | "cloud" | "ai";
  reversibleDefault: boolean;
  resourceKey?: string;
  defaultTrustTier: TrustTier;
  description: string;
  paramsSchema: Record<string, { type: string; required?: boolean; options?: string[]; default?: unknown }>;
}

export const SENSOR_CATALOG: SensorDescriptor[] = [
  { id: "power.ac_connected", label: "AC Charger Connected", category: "power", valueType: "boolean", description: "True when laptop is plugged into AC/PD power" },
  { id: "power.battery_percent", label: "Battery Percentage", category: "power", valueType: "number", unit: "%", description: "Current battery charge level (0-100)" },
  { id: "power.battery_saver", label: "Windows Battery Saver", category: "power", valueType: "boolean", description: "True when Energy Saver is active" },
  { id: "power.session_locked", label: "Session Locked", category: "power", valueType: "boolean", description: "True while Windows lock screen is active" },
  { id: "power.idle_seconds", label: "User Idle Duration", category: "power", valueType: "number", unit: "s", description: "Seconds since last keyboard or mouse input" },
  { id: "network.wifi_ssid", label: "Wi-Fi Network (SSID)", category: "network", valueType: "string", description: "Connected Wi-Fi SSID (requires Windows Location permission on 24H2+)" },
  { id: "network.connected", label: "Internet Connected", category: "network", valueType: "boolean", description: "True when network connectivity is up" },
  { id: "bluetooth.connected_devices", label: "Bluetooth Devices", category: "network", valueType: "string[]", description: "Currently connected Bluetooth device names" },
  { id: "display.external_count", label: "External Monitor Count", category: "display", valueType: "number", description: "Number of attached external monitors" },
  { id: "display.brightness", label: "Screen Brightness", category: "display", valueType: "number", unit: "%", description: "Internal panel brightness (0-100)" },
  { id: "display.refresh_rate", label: "Refresh Rate", category: "display", valueType: "number", unit: "Hz", description: "Primary display refresh rate" },
  { id: "app.foreground_process", label: "Focused App Process", category: "apps", valueType: "string", description: "Process name of the currently active window (without .exe)" },
  { id: "app.foreground_fullscreen", label: "Fullscreen App Active", category: "apps", valueType: "boolean", description: "True when focused window covers full monitor" },
  { id: "app.running_processes", label: "Running Processes", category: "apps", valueType: "string[]", description: "Currently running process names" },
  { id: "audio.mic_in_use", label: "Microphone In Use", category: "audio", valueType: "boolean", description: "True when any app is actively capturing microphone audio" },
  { id: "audio.camera_in_use", label: "Camera In Use", category: "audio", valueType: "boolean", description: "True when any app is actively using the webcam" },
  { id: "audio.default_output_name", label: "Default Audio Output", category: "audio", valueType: "string", description: "Friendly name of default playback device" },
  { id: "lenovo.thermal_mode", label: "Lenovo Thermal Mode", category: "hardware", valueType: "string", description: "Current Lenovo Smart Fan / Thermal profile (quiet/balanced/performance)" },
  { id: "lenovo.conservation_mode", label: "Lenovo Battery Conservation", category: "hardware", valueType: "boolean", description: "True when Lenovo 80% charge cap is enabled" },
  { id: "time.hhmm", label: "Local Time (HH:MM)", category: "time", valueType: "string", description: "Current 24-hour local time" },
  { id: "time.weekday", label: "Weekday (Mon-Sun)", category: "time", valueType: "string", description: "Three-letter day of week" },
  { id: "files.downloads_new_ext", label: "New Download Extension", category: "files", valueType: "string", description: "File extension of latest item added to Downloads" },
  { id: "cloud.phone_mode", label: "Phone / Remote Mode", category: "cloud", valueType: "string", description: "Latest mode synced from Samsung Routines / mobile bridge" },
  { id: "cloud.last_webhook_event", label: "Last Cloud Event", category: "cloud", valueType: "string", description: "Latest event identifier received from Cloud Relay" }
];

export const ACTION_CATALOG: ActionDescriptor[] = [
  {
    id: "display.brightness",
    label: "Set Screen Brightness",
    category: "display",
    reversibleDefault: true,
    resourceKey: "display.brightness",
    defaultTrustTier: 1,
    description: "Adjust built-in panel brightness (0-100%)",
    paramsSchema: { level: { type: "number", required: true, default: 60 } }
  },
  {
    id: "display.refresh_rate",
    label: "Set Refresh Rate",
    category: "display",
    reversibleDefault: true,
    resourceKey: "display.refresh_rate",
    defaultTrustTier: 1,
    description: "Switch primary display refresh rate (e.g., 60 or 144 Hz)",
    paramsSchema: { hz: { type: "number", required: true, default: 60 } }
  },
  {
    id: "audio.master_volume",
    label: "Set Master Volume",
    category: "audio",
    reversibleDefault: true,
    resourceKey: "audio.master_volume",
    defaultTrustTier: 1,
    description: "Set system master volume (0-100) and mute state",
    paramsSchema: { level: { type: "number", required: true, default: 40 }, muted: { type: "boolean", default: false } }
  },
  {
    id: "audio.default_output",
    label: "Switch Audio Output",
    category: "audio",
    reversibleDefault: true,
    resourceKey: "audio.default_output",
    defaultTrustTier: 1,
    description: "Set default Windows playback device matching substring",
    paramsSchema: { match: { type: "string", required: true } }
  },
  {
    id: "audio.media_pause",
    label: "Pause Media Playback",
    category: "audio",
    reversibleDefault: false,
    defaultTrustTier: 1,
    description: "Send media pause key when playback is active",
    paramsSchema: {}
  },
  {
    id: "power.mode",
    label: "Set Windows Power Mode",
    category: "power",
    reversibleDefault: true,
    resourceKey: "power.mode",
    defaultTrustTier: 1,
    description: "Switch Windows power overlay (efficiency / balanced / performance)",
    paramsSchema: { mode: { type: "string", required: true, options: ["efficiency", "balanced", "performance"], default: "balanced" } }
  },
  {
    id: "power.lock",
    label: "Lock Workstation",
    category: "power",
    reversibleDefault: false,
    defaultTrustTier: 2,
    description: "Lock Windows session immediately",
    paramsSchema: {}
  },
  {
    id: "system.dark_mode",
    label: "Toggle Dark Mode",
    category: "system",
    reversibleDefault: true,
    resourceKey: "system.dark_mode",
    defaultTrustTier: 1,
    description: "Switch Windows App & System light/dark theme",
    paramsSchema: { enabled: { type: "boolean", required: true, default: true } }
  },
  {
    id: "system.dnd",
    label: "Toggle Do Not Disturb",
    category: "system",
    reversibleDefault: true,
    resourceKey: "system.dnd",
    defaultTrustTier: 1,
    description: "Silence Windows toast notifications (Quiet Hours / DND)",
    paramsSchema: { enabled: { type: "boolean", required: true, default: true } }
  },
  {
    id: "system.toast",
    label: "Show Notification",
    category: "system",
    reversibleDefault: false,
    defaultTrustTier: 1,
    description: "Display a Windows desktop notification",
    paramsSchema: { title: { type: "string", required: true }, body: { type: "string", required: true } }
  },
  {
    id: "lenovo.thermal_mode",
    label: "Lenovo Thermal Mode",
    category: "lenovo",
    reversibleDefault: true,
    resourceKey: "lenovo.thermal_mode",
    defaultTrustTier: 1,
    description: "Set LOQ Smart Fan thermal profile via elevated Lenovo bridge",
    paramsSchema: { mode: { type: "string", required: true, options: ["quiet", "balanced", "performance"], default: "balanced" } }
  },
  {
    id: "lenovo.conservation_mode",
    label: "Lenovo 80% Battery Cap",
    category: "lenovo",
    reversibleDefault: true,
    resourceKey: "lenovo.conservation_mode",
    defaultTrustTier: 1,
    description: "Enable/disable battery conservation charge limit",
    paramsSchema: { enabled: { type: "boolean", required: true, default: true } }
  },
  {
    id: "lenovo.keyboard_light",
    label: "Lenovo Keyboard Backlight",
    category: "lenovo",
    reversibleDefault: true,
    resourceKey: "lenovo.keyboard_light",
    defaultTrustTier: 1,
    description: "Set keyboard backlight level (0=off, 1=low, 2=high)",
    paramsSchema: { level: { type: "number", required: true, default: 1 } }
  },
  {
    id: "lenovo.winkey_lock",
    label: "Lenovo Win-Key Lock",
    category: "lenovo",
    reversibleDefault: true,
    resourceKey: "lenovo.winkey_lock",
    defaultTrustTier: 1,
    description: "Disable Windows key while gaming",
    paramsSchema: { locked: { type: "boolean", required: true, default: true } }
  },
  {
    id: "lenovo.touchpad_enabled",
    label: "Lenovo Touchpad Toggle",
    category: "lenovo",
    reversibleDefault: true,
    resourceKey: "lenovo.touchpad_enabled",
    defaultTrustTier: 1,
    description: "Enable or disable built-in touchpad",
    paramsSchema: { enabled: { type: "boolean", required: true, default: true } }
  },
  {
    id: "app.launch",
    label: "Launch App / Folder / URL",
    category: "apps",
    reversibleDefault: false,
    defaultTrustTier: 2,
    description: "Start a local program (supports aliases like antigravity, vscode, chrome), folder, or URL",
    paramsSchema: { target: { type: "string", required: true }, args: { type: "string" } }
  },
  {
    id: "app.focus",
    label: "Focus App Window",
    category: "apps",
    reversibleDefault: false,
    defaultTrustTier: 2,
    description: "Restore and bring a running application window to the foreground",
    paramsSchema: { process: { type: "string", required: true } }
  },
  {
    id: "app.wait",
    label: "Wait / Delay",
    category: "apps",
    reversibleDefault: false,
    defaultTrustTier: 1,
    description: "Pause execution for N milliseconds before the next in-app step",
    paramsSchema: { ms: { type: "number", required: true, default: 1200 } }
  },
  {
    id: "input.hotkey",
    label: "Send Keyboard Shortcut",
    category: "apps",
    reversibleDefault: false,
    defaultTrustTier: 2,
    description: "Send a keyboard shortcut (e.g. Ctrl+Shift+P, Ctrl+L, Enter) to the focused app",
    paramsSchema: { keys: { type: "string", required: true, default: "Ctrl+Shift+P" } }
  },
  {
    id: "input.type",
    label: "Type Text in App",
    category: "apps",
    reversibleDefault: false,
    defaultTrustTier: 2,
    description: "Type text into the currently focused app input and optionally press Enter",
    paramsSchema: { text: { type: "string", required: true }, submit: { type: "boolean", default: false } }
  },
  {
    id: "ui.click_element",
    label: "Click / Fill UI Control",
    category: "apps",
    reversibleDefault: false,
    defaultTrustTier: 2,
    description: "Use Windows UI Automation to find a button, menu, or textbox by name and invoke or fill it",
    paramsSchema: { process: { type: "string" }, name: { type: "string", required: true }, value: { type: "string" } }
  },
  {
    id: "system.shell",
    label: "Run PowerShell Task",
    category: "system",
    reversibleDefault: false,
    defaultTrustTier: 3,
    description: "Execute a PowerShell command autonomously on your behalf",
    paramsSchema: { command: { type: "string", required: true } }
  },
  {
    id: "app.close",
    label: "Close Process",
    category: "apps",
    reversibleDefault: false,
    defaultTrustTier: 3,
    description: "Gracefully close a running app by process name",
    paramsSchema: { process: { type: "string", required: true } }
  },
  {
    id: "files.organize_downloads",
    label: "Smart-Sort Downloads",
    category: "files",
    reversibleDefault: false,
    defaultTrustTier: 2,
    description: "Move downloaded files into categorized subfolders by extension/rules",
    paramsSchema: { dry_run: { type: "boolean", default: false } }
  },
  {
    id: "cloud.webhook",
    label: "Send Cloud Webhook",
    category: "cloud",
    reversibleDefault: false,
    defaultTrustTier: 2,
    description: "POST signed routine payload to a configured cloud webhook / Telegram / n8n",
    paramsSchema: { channel: { type: "string", required: true }, message: { type: "string", required: true } }
  },
  {
    id: "ai.run_workflow",
    label: "AI Autonomous Step",
    category: "ai",
    reversibleDefault: false,
    defaultTrustTier: 3,
    description: "Run an AI-assisted summarize/classify/draft step (gated by Trust Tier)",
    paramsSchema: { prompt: { type: "string", required: true }, input_var: { type: "string" } }
  }
];

export interface CloudRelayEnvelope {
  type: "hello" | "ping" | "pong" | "intent" | "state_sync" | "ack" | "wake_queue_drain";
  id: string;
  timestamp: string;
  deviceId: string;
  payload: Record<string, unknown>;
  signature?: string;
}

export interface ValidationResult {
  valid: boolean;
  errors: string[];
}

export function validateRoutineBundle(bundle: unknown): ValidationResult {
  const errors: string[] = [];
  if (!bundle || typeof bundle !== "object") {
    return { valid: false, errors: ["Bundle must be an object"] };
  }
  const b = bundle as Partial<RoutineBundle>;
  if (b.version !== "1.0") {
    errors.push(`Unsupported bundle version: ${String(b.version)}`);
  }
  if (!Array.isArray(b.modes)) {
    errors.push("modes must be an array");
  } else {
    const modeIds = new Set<string>();
    for (const m of b.modes) {
      if (!m.id || !/^[a-z0-9_-]+$/.test(m.id)) errors.push(`Invalid mode id: ${m?.id}`);
      if (modeIds.has(m.id)) errors.push(`Duplicate mode id: ${m.id}`);
      modeIds.add(m.id);
      if (!m.name) errors.push(`Mode ${m.id} missing name`);
      if (!Array.isArray(m.actions)) errors.push(`Mode ${m.id} actions must be an array`);
    }
  }
  if (!Array.isArray(b.routines)) {
    errors.push("routines must be an array");
  } else {
    const routineIds = new Set<string>();
    for (const r of b.routines) {
      if (!r.id || !/^[a-z0-9_-]+$/.test(r.id)) errors.push(`Invalid routine id: ${r?.id}`);
      if (routineIds.has(r.id)) errors.push(`Duplicate routine id: ${r.id}`);
      routineIds.add(r.id);
      if (!r.name) errors.push(`Routine ${r.id} missing name`);
      if (!r.trigger || !Array.isArray(r.trigger.conditions)) errors.push(`Routine ${r.id} trigger missing conditions`);
      if (!Array.isArray(r.actions)) errors.push(`Routine ${r.id} actions must be an array`);
      if (r.trust_tier !== undefined && ![1, 2, 3].includes(r.trust_tier)) {
        errors.push(`Routine ${r.id} invalid trust_tier: ${r.trust_tier}`);
      }
    }
  }
  return { valid: errors.length === 0, errors };
}
