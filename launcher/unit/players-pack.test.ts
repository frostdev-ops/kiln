// (0.2.0-dev.32.37) The players' pack picker (pages/servers/playersPack.ts): which Library mods it offers and in what order.
import { describe, expect, test } from "bun:test";
import type { LibraryEntry, LibraryVersion } from "../src/api/commands";
import { clientOnly, countPicks, partsOf, pickPairs, pickRows, togglePick } from "../src/pages/servers/playersPack";

const v = (version: string, side: LibraryVersion["side"]): LibraryVersion => ({ version, hash: "kdh1:" + version, side } as LibraryVersion);
const e = (kind: LibraryEntry["kind"], id: string, name: string, side: LibraryVersion["side"] = "both"): LibraryEntry => ({ kind, id, name, versions: [v("1.0.0", side)] });

describe("players' pack picker", () => {
  const lib = [
    e("kiln", "zeta-loot", "Zeta Loot"),
    e("kiln", "hud-plus", "HUD Plus", "client"),
    e("kiln", "isle-icons", "Isle Icons"),
    e("plugin", "fov", "Wide FOV", null),
    e("kiln", "pack.ember", "Ember (pack layer)"),
    e("kiln", "local.p1", "My changes"),
    { kind: "kiln", id: "gone", name: "Gone", versions: [] },
  ] as LibraryEntry[];

  test("client-only mods are a kind no server takes or a copy made for the game client", () => {
    expect(clientOnly(lib[1])).toBe(true);
    expect(clientOnly(lib[3])).toBe(true);
    expect(clientOnly(lib[0])).toBe(false);
  });

  test("offers what the server does not run, client-only first, never pack or player layers", () => {
    const rows = pickRows(lib, [{ kind: "kiln", id: "isle-icons" }]);
    expect(rows.map((r) => r.id)).toEqual(["hud-plus", "fov", "zeta-loot"]);
  });

  test("a mod and its settings part are one card; the part stands alone when the server runs its mod", () => {
    const part = { kind: "kiln", id: "radiance-controls", name: "Radiance",
      versions: [{ ...v("1.0.0", "client"), settingsFor: { engine: "greeneye", id: "radiance" } }] } as LibraryEntry;
    const pair = [e("greeneye", "radiance", "Radiance", "client"), part, e("kiln", "worst-map-hd", "Radiance")];
    expect([...partsOf(pair)]).toEqual([["kiln/radiance-controls", "greeneye/radiance"]]);
    const rows = pickPairs(pair, []);
    expect(rows.map((r) => [r.entry.id, r.part?.id ?? null, r.settings])).toEqual([["radiance", "radiance-controls", false], ["worst-map-hd", null, false]]);
    expect(pickPairs(pair, [], "radiance-controls").map((r) => r.entry.id)).toEqual(["radiance"]);
    expect(pickPairs(pair, [{ kind: "greeneye", id: "radiance" }]).map((r) => [r.entry.id, r.settings])).toEqual([["radiance-controls", true], ["worst-map-hd", false]]);
  });

  test("a pack that holds one half of a pair says so", () => {
    const part = { kind: "kiln", id: "radiance-controls", name: "Radiance",
      versions: [{ ...v("1.0.0", "client"), settingsFor: { engine: "greeneye", id: "radiance" } }] } as LibraryEntry;
    const pair = [e("greeneye", "radiance", "Radiance", "client"), part];
    const both = new Set(["greeneye/radiance", "kiln/radiance-controls"]);
    const [row] = pickPairs(pair, []);
    expect(togglePick(new Set(), row)).toEqual(both);
    expect(togglePick(both, row)).toEqual(new Set());
    expect(countPicks(both, [row])).toBe(1);
    // the mod alone, from before: one card that can take its settings part in
    const mod = new Set(["greeneye/radiance"]);
    expect(pickPairs(pair, [], "", mod).map((r) => [r.entry.id, r.part?.id])).toEqual([["radiance", "radiance-controls"]]);
    expect(countPicks(mod, [row])).toBe(1);
    expect(togglePick(mod, row)).toEqual(new Set());
    // the settings part alone: a card of its own, and the mod is not shown as picked
    const alone = new Set(["kiln/radiance-controls"]);
    const cards = pickPairs(pair, [], "", alone);
    expect(cards.map((r) => [r.entry.id, r.part?.id ?? null, r.settings]).sort()).toEqual([["radiance", null, false], ["radiance-controls", null, true]]);
    expect(countPicks(alone, cards)).toBe(1);
  });

  test("filters by name or id", () => {
    expect(pickRows(lib, [], "fov").map((r) => r.id)).toEqual(["fov"]);
    expect(pickRows(lib, [], "loot").map((r) => r.id)).toEqual(["zeta-loot"]);
  });
});
