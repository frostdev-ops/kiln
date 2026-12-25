// Creature AI in blocks files: which actions and conditions the schema takes and which it refuses, and the sample's and the test mod's own
// blocks. Run: node schema/tests/npcai_blocks.mjs
import assert from "node:assert/strict";
import { readFileSync, readdirSync } from "node:fs";
import { createRequire } from "node:module";

const require = createRequire(new URL("../../launcher/package.json", import.meta.url));
const Ajv2020 = require("ajv/dist/2020.js");

const read = name => JSON.parse(readFileSync(new URL(`../${name}`, import.meta.url), "utf8"));
const ajv = new Ajv2020({ strict: false, validateFormats: false });
for (const name of ["common", "kiln-vfx", "kiln-quests"]) ajv.addSchema(read(`${name}.schema.json`));
const blocks = read("kiln-blocks.schema.json");
const whole = ajv.compile(blocks);

function check(kind, valid, invalid) {
  const validate = ajv.compile({ $ref: `${blocks.$id}#/$defs/${kind}` });
  for (const value of valid) assert.ok(validate(value), `${kind} ${JSON.stringify(value)}: ${JSON.stringify(validate.errors)}`);
  for (const value of invalid) assert.ok(!validate(value), `${kind} is taken: ${JSON.stringify(value)}`);
}

check("action", [
  { flee: true }, { on: "self", apply: "chilled" }, { summon: "imp" }, { summon: { creature: "imp", count: 16, seconds: 86400, side: "own" } },
  { play: "11111111-1111-1111-1111-111111111111", wait: true }, { type: "PauseAction" }, { type: "SetImmuneAction", immune: true },
], [
  { flee: false }, { summon: null }, { summon: { creature: " " } }, { summon: { creature: "x", count: 1.5 } }, { summon: { creature: "x", count: 17 } },
  { summon: { creature: "x", seconds: -1 } }, { heal: 0.1, summon: "x" }, { apply: null }, { heal: 2 }, { pause: [null, 1] }, {},
]);
check("condition", [
  { inCombat: false }, { state: ["Combat"] }, { enemiesNear: [2, 10] }, { alliesNear: { within: 10 } }, { summonsBelow: 0 }, { healthBelow: 0.5 },
  { not: { inCombat: true } }, { type: "RandomChanceConstrain", chance: 0.5 },
], [
  { summonsBelow: 1.5 }, { enemiesNear: [-1, 10] }, { state: "999" }, { chance: 0.1, hasTarget: true }, { state: [] }, { hitWithin: null }, { not: null },
]);
for (const folder of ["mods/tests/npcai-test/blocks", "mods/samples/CreatureAi/blocks"]) {
  const at = new URL(`../../${folder}/`, import.meta.url), files = readdirSync(at).filter(name => name.endsWith(".json"));
  assert.ok(files.length, `no blocks in ${folder}`);
  for (const name of files) assert.ok(whole(JSON.parse(readFileSync(new URL(name, at), "utf8"))), `${folder}/${name}: ${JSON.stringify(whole.errors)}`);
}
console.log("creature AI blocks schema checks passed");
