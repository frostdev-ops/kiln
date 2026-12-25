// Pack Studio groups a mod and its settings part (settingsFor) as the Mods list does: one row, one choice for both, both
// in the pack. A player took the two same-named rows for duplicates and could have removed one of them.
import { expect, test } from "bun:test";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { renderToStaticMarkup } from "react-dom/server";
import type { LibraryEntry, LibraryVersion, ModKind, Profile, ProfileMod, Studio, StudioMod } from "../src/api/commands";
import { qk } from "../src/api/hooks";
import { emptyMods } from "../src/api/kinds";
import { displayRows } from "../src/shell/mods";
import { modRows, pairsListed } from "../src/shell/pairs";
import ModsTab from "../src/studio/ModsTab";
import CreditsTab from "../src/studio/CreditsTab";
import { addRefs, addableRows, creditRows, packRows, pairedCredits, withChoice, withIncluded } from "../src/studio/pairs";
import { sk, useAnalysis } from "../src/studio/state";

const hash = (s: string) => `kdh1:${s.padEnd(64, "0").slice(0, 64)}`;
const ver = (id: string, extra: Partial<LibraryVersion> = {}): LibraryVersion => ({
  version: "1.0.0", hash: hash(id), folder: `library/${id}/1.0.0`, imported: "2026-12-16T00:00:00Z", side: "client", clients: "none",
  size: 256, source: null, manifestId: null, manifest: null, ...extra,
});
const lib = (kind: ModKind, id: string, name: string, extra: Partial<LibraryVersion> = {}): LibraryEntry => ({ kind, id, name, versions: [ver(id, extra)] });
const settings = (kind: ModKind, id: string): Partial<LibraryVersion> => ({ settingsFor: { engine: kind, id }, manifest: { id, settingsFor: { engine: kind, id } } });
const pm = (id: string, enabled = true): ProfileMod => ({ id, version: "1.0.0", hash: hash(id), enabled });
const sm = (kind: ModKind, id: string, name: string, extra: Partial<StudioMod> = {}): StudioMod => ({
  kind, id, name, version: "1.0.0", hash: hash(id), enabled: true, dep: "required", env: { client: "required", server: "unsupported" }, ...extra,
});

const radiance = lib("greeneye", "radiance", "Radiance");
const radianceSettings = lib("kiln", "radiance-controls", "Radiance", settings("greeneye", "radiance"));

const profile = (mods: Partial<Record<ModKind, ProfileMod[]>>): Profile => ({
  format: 1, id: "p1", name: "Main", created: "2026-12-16T00:00:00Z", updated: "2026-12-16T00:00:00Z", generation: 1, notes: "",
  mods: { ...emptyMods(), ...mods }, dropins: [], dataDir: "shared", server: null,
});

/** The Mods tab as it first draws, with the Library and the pack's profile already read. */
function draw(mods: StudioMod[], library: LibraryEntry[], p: Profile): string {
  const studio: Studio = {
    dir: "", mods, credits: {}, profileName: p.name, layerFiles: 0, revision: "one",
    source: { format: 1, kind: "pack-source", id: "pack1", name: "Pack", version: "1.0.0", profile: p.id, mods: {}, overrides: [], visibility: "link", created: "", updated: "" },
  };
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity } } });
  qc.setQueryData(qk.library(null), library);
  qc.setQueryData(qk.profile(p.id), p);
  qc.setQueryData(sk.get("pack1"), studio);
  useAnalysis.getState().set("pack1", { stamp: "one" }); // no analysis runs while the tab is only drawn
  return renderToStaticMarkup(<QueryClientProvider client={qc}><ModsTab studio={studio} gameId={null} /></QueryClientProvider>);
}
const rows = (html: string) => [...html.matchAll(/data-testid="studio-mod-([^"]+)"/g)].map((m) => m[1]);

test("a pair is one row, at the gameplay mod's place", () => {
  const html = draw(
    [sm("kiln", "radiance-controls", "Radiance"), sm("greeneye", "radiance", "Radiance")],
    [radiance, radianceSettings],
    profile({ kiln: [pm("radiance-controls")], greeneye: [pm("radiance")] }),
  );
  expect(rows(html)).toEqual(["radiance"]);
  expect(html).toContain("+ Kiln settings");
});

test("two mods with the same name that declare no pair stay two rows", () => {
  const html = draw(
    [sm("kiln", "legacy-map-ui", "Legacy Map"), sm("greeneye", "legacy-map-core", "Legacy Map")],
    [lib("kiln", "legacy-map-ui", "Legacy Map"), lib("greeneye", "legacy-map-core", "Legacy Map")],
    profile({ kiln: [pm("legacy-map-ui")], greeneye: [pm("legacy-map-core")] }),
  );
  expect(rows(html).sort()).toEqual(["legacy-map-core", "legacy-map-ui"]);
  expect(html).not.toContain("Kiln settings");
});

test("half a pair is a row of its own, as in the Mods list", () => {
  // the settings part alone says what it misses; the gameplay mod alone says its settings are off
  const alone = draw([sm("kiln", "radiance-controls", "Radiance")], [radiance, radianceSettings], profile({ kiln: [pm("radiance-controls")] }));
  expect(rows(alone)).toEqual(["radiance-controls"]);
  expect(alone).toContain("Settings only. Import or enable greeneye:radiance for gameplay.");
  const gameplay = draw([sm("greeneye", "radiance", "Radiance")], [radiance, radianceSettings], profile({ greeneye: [pm("radiance")] }));
  expect(rows(gameplay)).toEqual(["radiance"]);
  expect(gameplay).toContain("Kiln settings off");
});

test("the pack's rows are the Mods list's rows", () => {
  const library = [radiance, radianceSettings, lib("kiln", "worst-map-hd", "Worst Map HD")];
  const p = profile({ kiln: [pm("radiance-controls"), pm("worst-map-hd")], greeneye: [pm("radiance")] });
  const mods = [sm("kiln", "radiance-controls", "Radiance"), sm("kiln", "worst-map-hd", "Worst Map HD"), sm("greeneye", "radiance", "Radiance")];
  const listed = displayRows(modRows(library, p)).filter((r) => r.entry).map((r) => r.key).sort();
  expect(packRows(mods, library, p).map((r) => r.mod.kind + "/" + r.mod.id).sort()).toEqual(listed);
  expect(pairsListed(library, p)).toBe(1);
});

test("two settings parts for one mod pair with neither, and a settings part left on without its mod is its own row", () => {
  const other = lib("kiln", "radiance-extra", "Radiance", settings("greeneye", "radiance"));
  const two = profile({ kiln: [pm("radiance-controls"), pm("radiance-extra")], greeneye: [pm("radiance")] });
  const mods = [sm("kiln", "radiance-controls", "Radiance"), sm("kiln", "radiance-extra", "Radiance"), sm("greeneye", "radiance", "Radiance")];
  expect(packRows(mods, [radiance, radianceSettings, other], two)).toHaveLength(3);
  const off = profile({ kiln: [pm("radiance-controls")], greeneye: [pm("radiance", false)] });
  const parts = [sm("kiln", "radiance-controls", "Radiance"), sm("greeneye", "radiance", "Radiance", { enabled: false, dep: "optional", default: false })];
  expect(packRows(parts, [radiance, radianceSettings], off)).toHaveLength(2);
  expect(pairsListed([radiance, radianceSettings], off)).toBe(0);
});

test("one choice covers both; a part that names one side keeps it", () => {
  const game = sm("greeneye", "radiance", "Radiance", { env: { client: "required", server: "required" } });
  const part = sm("kiln", "radiance-controls", "Radiance", { side: "client" });
  expect(withChoice({}, [game, part], { dep: "off" })).toEqual({
    radiance: { dep: "optional", default: false },
    "radiance-controls": { dep: "optional", default: false, env: { client: "required", server: "unsupported" } },
  });
  expect(withChoice({}, [game, part], { sides: "server" })).toEqual({
    radiance: { dep: "required", env: { client: "unsupported", server: "required" } },
    "radiance-controls": { dep: "required", env: { client: "required", server: "unsupported" } },
  });
  // the same id in two engines has one choice: the mod's
  expect(withChoice({}, [game, { ...part, id: "radiance" }], { sides: "server" })).toEqual({ radiance: { dep: "required", env: { client: "unsupported", server: "required" } } });
});

test("a settings part included again gets its mod's choice, and never replaces it", () => {
  const optional = { dep: "optional", default: true, env: { client: "required", server: "unsupported" } } as const;
  const game = sm("greeneye", "radiance", "Radiance", { dep: "optional", default: true });
  // what it had before counts no more
  expect(withIncluded({ radiance: optional, "radiance-controls": { dep: "required" } }, game, { id: "radiance-controls" }))
    .toEqual({ radiance: optional, "radiance-controls": optional });
  // off in the profile, required in the pack: said for the part too
  expect(withIncluded({}, sm("greeneye", "radiance", "Radiance", { enabled: false, env: { client: "required", server: "required" } }), { id: "radiance-controls" }))
    .toEqual({ "radiance-controls": { dep: "required" } });
  // its own files name one side
  expect(withIncluded({}, sm("greeneye", "radiance", "Radiance", { env: { client: "required", server: "required" } }), { id: "radiance-controls", side: "client" }))
    .toEqual({ "radiance-controls": { dep: "required", env: { client: "required", server: "unsupported" } } });
  // one id, one choice
  expect(withIncluded({ radiance: optional }, game, { id: "radiance", side: "client" })).toEqual({ radiance: optional });
});

test("add from the Library: one entry for a pair, one tick adds both, a left out part stays out", () => {
  const library = [radiance, radianceSettings];
  const empty = profile({});
  const listed = addableRows(library, [], empty, "");
  expect(listed.map((r) => r.entry.id)).toEqual(["radiance"]);
  expect(addRefs(listed[0]).map((r) => r.kind + "/" + r.id)).toEqual(["greeneye/radiance", "kiln/radiance-controls"]);
  // found by its settings part's id as well
  expect(addableRows(library, [], empty, "radiance-controls").map((r) => r.entry.id)).toEqual(["radiance"]);
  const optedOut = addableRows(library, [], { ...empty, companionOptOuts: ["kiln/radiance-controls"] }, "");
  expect(addRefs(optedOut[0]).map((r) => r.id)).toEqual(["radiance"]);
  expect(optedOut[0].optedOut).toBe(true);
  // the mod is in the pack: its settings part is in its row (Include again), not another entry here
  expect(addableRows(library, [sm("greeneye", "radiance", "Radiance")], profile({ greeneye: [pm("radiance")] }), "")).toEqual([]);
  // the settings part is in the pack: its mod is still offered, alone
  const half = addableRows(library, [sm("kiln", "radiance-controls", "Radiance")], profile({ kiln: [pm("radiance-controls")] }), "");
  expect(half.map((r) => [r.entry.id, r.settings])).toEqual([["radiance", null]]);
});

test("one credit row for a pair, two when the parts are credited differently", () => {
  const p = profile({ kiln: [pm("radiance-controls")], greeneye: [pm("radiance")] });
  const mods = [sm("kiln", "radiance-controls", "Radiance"), sm("greeneye", "radiance", "Radiance")];
  const library = [radiance, radianceSettings];
  const by = (map: Record<string, { author: string; source: string }>) => creditRows(mods, library, p, (m) => map[m.id])
    .map((r) => ({ ids: r.mods.map((m) => m.id), part: r.part }));
  const one = { author: "a", source: "https://example.test/a" };
  expect(by({})).toEqual([{ ids: ["radiance", "radiance-controls"], part: false }]);
  expect(by({ radiance: one })).toEqual([{ ids: ["radiance", "radiance-controls"], part: false }]);
  expect(by({ radiance: one, "radiance-controls": { author: "b", source: "https://example.test/b" } }))
    .toEqual([{ ids: ["radiance"], part: false }, { ids: ["radiance-controls"], part: true }]);
  // one author, one link still missing: no other credit
  expect(by({ radiance: one, "radiance-controls": { author: "a", source: "" } })).toEqual([{ ids: ["radiance", "radiance-controls"], part: false }]);
  // opened by the creator, to credit the settings part on its own
  expect(creditRows(mods, library, p, () => one, { "greeneye/radiance": true }).map((r) => r.mods.map((m) => m.id))).toEqual([["radiance"], ["radiance-controls"]]);
  const none = { author: "", source: "" };
  const pair = [["radiance", "radiance-controls"]] as const;
  expect(pairedCredits({ radiance: one, "radiance-controls": none }, pair, {})).toEqual({ radiance: one, "radiance-controls": one });
  expect(pairedCredits({ radiance: { author: "a", source: "" }, "radiance-controls": one }, pair, {})).toEqual({ radiance: one, "radiance-controls": one });
  expect(pairedCredits({ radiance: one, "radiance-controls": { author: "b", source: "" } }, pair, {}))
    .toEqual({ radiance: one, "radiance-controls": { author: "b", source: "" } });
  expect(pairedCredits({ radiance: one, "radiance-controls": none }, pair, { "radiance-controls": true })).toEqual({ radiance: one, "radiance-controls": none });
  // the tab draws them so
  const studio: Studio = {
    dir: "", mods, credits: {}, profileName: p.name, layerFiles: 0, revision: "one",
    source: { format: 1, kind: "pack-source", id: "pack1", name: "Pack", version: "1.0.0", profile: p.id, mods: {}, overrides: [], visibility: "link", created: "", updated: "" },
  };
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity } } });
  qc.setQueryData(qk.library(null), library);
  qc.setQueryData(qk.profile(p.id), p);
  useAnalysis.getState().set("pack1", { stamp: "one" });
  const html = renderToStaticMarkup(<QueryClientProvider client={qc}><CreditsTab studio={studio} /></QueryClientProvider>);
  expect([...html.matchAll(/<tr data-testid="studio-credit-([^"]+)"/g)].map((m) => m[1])).toEqual(["radiance"]);
  expect(html).toContain('data-testid="studio-credit-pair-radiance"');
});
