import test from "node:test";
import assert from "node:assert/strict";
import { validateRoutineBundle, SENSOR_CATALOG, ACTION_CATALOG } from "./index.js";

test("validates well-formed routine bundle", () => {
  const result = validateRoutineBundle({
    version: "1.0",
    modes: [{ id: "work", name: "Work", actions: [{ action: "system.dnd", params: { enabled: true }, reversible: true }] }],
    routines: [
      {
        id: "battery_saver",
        name: "Battery Saver",
        enabled: true,
        trigger: { logic: "ALL", conditions: [{ sensor: "power.ac_connected", op: "eq", value: false }] },
        actions: [{ action: "display.refresh_rate", params: { hz: 60 }, reversible: true }]
      }
    ]
  });
  assert.equal(result.valid, true);
  assert.equal(result.errors.length, 0);
});

test("rejects duplicate ids and invalid trust tier", () => {
  const result = validateRoutineBundle({
    version: "1.0",
    modes: [],
    routines: [
      {
        id: "dup_id",
        name: "One",
        enabled: true,
        trust_tier: 9 as unknown as 1,
        trigger: { logic: "ALL", conditions: [] },
        actions: []
      },
      {
        id: "dup_id",
        name: "Two",
        enabled: true,
        trigger: { logic: "ALL", conditions: [] },
        actions: []
      }
    ]
  });
  assert.equal(result.valid, false);
  assert.ok(result.errors.some((e) => e.includes("Duplicate routine id")));
  assert.ok(result.errors.some((e) => e.includes("invalid trust_tier")));
});

test("catalog contains Lenovo and Windows core capabilities", () => {
  assert.ok(SENSOR_CATALOG.some((s) => s.id === "lenovo.thermal_mode"));
  assert.ok(ACTION_CATALOG.some((a) => a.id === "lenovo.conservation_mode"));
  assert.ok(ACTION_CATALOG.some((a) => a.id === "display.refresh_rate"));
});
