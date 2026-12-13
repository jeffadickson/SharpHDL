const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const assert = require("node:assert/strict");

const htmlPath = path.resolve(__dirname, "..", "docs", "pipeline", "index.html");
const html = fs.readFileSync(htmlPath, "utf8");

// 1. Extract and syntax-check every inline <script> block using node:vm
const scriptMatches = [...html.matchAll(/<script(?![^>]*\bsrc=)[^>]*>([\s\S]*?)<\/script>/gi)];
assert.ok(scriptMatches.length >= 1, "Expected at least one inline <script> block in docs/pipeline/index.html");
for (let i = 0; i < scriptMatches.length; i++) {
  new vm.Script(scriptMatches[i][1], { filename: `docs/pipeline/index.html#script-${i}` });
}

// 2. Verify all 5 workbench tabs exist
for (const tabId of ["tabPipeline", "tabRegs", "tabMem", "tabVcd", "tabHier"]) {
  assert.ok(html.includes(`data-tab="${tabId}"`), `Missing tab button for ${tabId}`);
  assert.ok(html.includes(`id="${tabId}"`), `Missing tab panel for ${tabId}`);
}

// 3. Verify offline presets (pipeline + TinyRisc16 Hello World) exist
assert.ok(html.includes("OFFLINE_PRESETS"), "Missing OFFLINE_PRESETS object");
assert.ok(html.includes("pipeline:"), "Missing offline pipeline preset");
assert.ok(html.includes("tinyrisc:"), "Missing offline tinyrisc preset");
assert.ok(html.includes("Hello, world!"), "Missing TinyRisc Hello, world! offline preset data");

// 4. Verify UnifiedDebugService live /api/ endpoints
for (const endpoint of [
  "/api/target",
  "/api/reset",
  "/api/step",
  "/api/stepBack",
  "/api/memory",
  "/api/vcd",
  "/api/hierarchy",
  "/api/schematic",
  "/api/snapshot"
]) {
  assert.ok(html.includes(endpoint), `Missing live API endpoint reference: ${endpoint}`);
}

console.log(`PASS: docs/pipeline/index.html verified (${scriptMatches.length} script(s), 5 tabs, offline presets, 9 /api/ endpoints).`);
