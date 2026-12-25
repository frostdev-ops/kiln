// Mods that change the game outside Kiln (kiln_manage::outside_mods): the row's mark while one is on, what the add
// says and keeps for "Last adds", and Doctor's words. A warning only: never a switch, a count or a block.
import { expect, test } from "bun:test";
import type { DoctorFinding, FoundMod, ImportReport, LibraryEntry, ModKind, Profile, ProfileMod } from "../src/api/commands";
import { emptyMods } from "../src/api/kinds";
import { t } from "../src/i18n";
import { doctorWords } from "../src/pages/doctor/words";
import { detailsAction, leftOutLine, loadRecent, skippedLine, staysIfDetails, summarize } from "../src/shell/importResult";
import { buildRows, countLine, type ModInputs } from "../src/shell/mods";
import { outsideText } from "../src/shell/outsideMods";

const hash = (s: string) => `kdh1:${s.padEnd(64, "0").slice(0, 64)}`;
const lib = (kind: ModKind, id: string, outside?: string): LibraryEntry => ({
  kind, id, name: id, versions: [{ version: "1.0.0", hash: hash(id), folder: `library/${kind}/${id}`, imported: "2026-12-24T00:00:00Z", side: "both", clients: "mod",
    size: 1000, source: null, manifestId: null, manifest: null, ...(outside ? { outside } : {}) }],
});
const pm = (id: string, enabled = true): ProfileMod => ({ id, version: "1.0.0", hash: hash(id), enabled });
const profile = (mods: Partial<Record<ModKind, ProfileMod[]>>): Profile => ({
  format: 1, id: "p", name: "P", created: "", updated: "", generation: 1, notes: "", mods: { ...emptyMods(), ...mods }, dropins: [], dataDir: "shared", server: null,
});
const inputs = (x: Partial<ModInputs>): ModInputs => ({ library: [], profile: null, preview: null, found: [], launch: null, retained: [], xhlHost: null, ...x });

const WAYFARER = "Wayfarer changes the game directly, in places Kiln and its mods use too. While it is on, some of Kiln's features or other mods can stop working, "
  + "and a game update can break it. Kiln doesn't step aside for it. You can keep using it; if something acts up, try without it first. Better: ask its author for a Kiln version.";

test("its row carries the mark while it is on, and nothing else changes", () => {
  const library = [lib("greeneye", "wayfarer-pack", "Wayfarer"), lib("greeneye", "find"), lib("eml", "rusty_core", "Rusty Core")];
  const rows = buildRows(inputs({ library, profile: profile({ greeneye: [pm("wayfarer-pack"), pm("find")], eml: [pm("rusty_core", false)] }) }));
  const row = (id: string) => rows.find((r) => r.id === id)!;
  expect(row("wayfarer-pack").outside).toEqual({ text: "Changes the game outside Kiln", tone: "warn", title: WAYFARER });
  // on and counted like any mod
  expect(row("wayfarer-pack").on).toBe(true);
  expect(row("wayfarer-pack").wontRun).toBeNull();
  expect(row("wayfarer-pack").note).toBeNull();
  expect(countLine(rows).text).toBe("2 mods on, 1 off.");
  // another Greeneye mod, and a marked one that is off
  expect(row("find").outside).toBeUndefined();
  expect(row("rusty_core").outside).toBeUndefined();
});

test("a mod the game folder loads by itself carries it too, one that does not load does not", () => {
  const f = (id: string, state: FoundMod["state"], outside?: string): FoundMod =>
    ({ kind: "greeneye", name: id, id, version: "0.2.0", path: `greeneye/${id}`, state, reason: "", ...(outside ? { outside } : {}) });
  const rows = buildRows(inputs({ profile: profile({}), found: [f("wayfarer-pack", "loads", "Wayfarer"), f("find", "loads")] }));
  expect(rows.find((r) => r.id === "wayfarer-pack")!.outside).toEqual({ text: "Changes the game outside Kiln", tone: "warn", title: WAYFARER });
  expect(rows.find((r) => r.id === "find")!.outside).toBeUndefined();
  expect(buildRows(inputs({ profile: profile({}), found: [f("wayfarer-pack", "off", "Wayfarer")] }))[0].outside).toBeUndefined();
});

const report = (outside?: string[], skipped: ImportReport["skipped"] = []): ImportReport => ({
  imported: [{ kind: "greeneye", id: "wayfarer-pack", version: "0.2.0", hash: hash("w") }], existing: [], skipped, notes: [],
  names: { "greeneye/wayfarer-pack": "Wayfarer - Floating Backpack and Menus" }, ...(outside ? { outside } : {}),
});

test("the add says it, stays until closed and keeps it for Last adds", () => {
  const sum = summarize(report(["Wayfarer"]));
  expect(sum.taken).toEqual(["Wayfarer - Floating Backpack and Menus"]);
  expect(sum.outside).toEqual(["Wayfarer"]);
  expect(leftOutLine(sum)).toBe(WAYFARER);
  const d = { heading: "Added", summary: sum };
  expect(staysIfDetails(d)).toEqual({ ms: 0 });
  expect(detailsAction(d).map((a) => a.label)).toEqual([t("shell.importResult.details")]);
  // beside a file that was left out, the warning comes first
  expect(leftOutLine(summarize(report(["Wayfarer"], [{ path: "x/readme.txt", reason: "not a mod" }])))).toBe(`${WAYFARER} readme.txt: not a mod.`);
  // a "not needed" line is shared by a batch's toasts without the warning, so that it is still said once (drop.tsx)
  const carried = { ...report(["Wayfarer"]), notes: [{ path: "x/dinput8.dll", text: "Kiln loads it itself" }] };
  expect(skippedLine(summarize(carried))).toBe("Kiln loads it itself.");
  expect(leftOutLine(summarize(carried))).toBe(`${WAYFARER} Kiln loads it itself.`);
  // an add without one reads as before, and so does an entry kept by an older launcher
  const plain = summarize(report());
  expect(plain.outside).toBeUndefined();
  expect(leftOutLine(plain)).toBeUndefined();
  expect(staysIfDetails({ heading: "Added", summary: plain })).toEqual({});
  expect(Array.isArray(loadRecent())).toBe(true);
});

test("several are said in one warning", () => {
  expect(outsideText(["Rusty Core", "World Edit"])).toStartWith("Rusty Core, World Edit change the game directly");
  expect(outsideText(["Rusty Core", "World Edit"])).toContain("ask their authors for a Kiln version");
});

test("Doctor's line, in the launcher's words", () => {
  const f: DoctorFinding = { id: "outside-mods", check: "outside-mods", level: "warning", title: "backend title", text: "backend text", args: { mods: "Wayfarer", count: "1" } };
  expect(doctorWords(t, f)).toEqual({ title: "Wayfarer changes the game outside Kiln", text: WAYFARER });
  expect(doctorWords(t, { ...f, args: { mods: "Rusty Core, World Edit", count: "2" } }).title).toBe("Rusty Core, World Edit change the game outside Kiln");
});
