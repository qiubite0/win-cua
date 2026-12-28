import assert from "node:assert/strict";
import { WinCuaClient } from "../sdk/ts/index.mjs";

const client = new WinCuaClient({ agentId: "ts-sdk-test", autoStart: true });
const doc = await client.doctor();
assert.ok(String(doc.version).startsWith("8.0.") || String(doc.version).startsWith("7.0.") || String(doc.version).startsWith("6.0.") || String(doc.version).startsWith("5.0.") || doc.version === "4.5.0");
assert.equal(doc.uia3Active, true);

const sessResult = await client.withSession(async (c) => {
  const wins = await c.listWindows();
  assert.ok(Array.isArray(wins));
  const digest = await c.desktopDigest();
  assert.equal(digest.ok, true);
  return { windowCount: wins.length, monitorCount: digest.monitorCount };
});

const stepsRes = await client.runSteps([
  { op: "desktop_digest" },
  { op: "sleep", ms: 20 }
]);
assert.equal(stepsRes.ok, true);
assert.equal(stepsRes.stepsExecuted, 2);

console.log(`TS SDK OK (v${doc.version}, windows=${sessResult.windowCount}, monitors=${sessResult.monitorCount})`);
