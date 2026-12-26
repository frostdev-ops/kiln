// Pack Studio's rows: a mod and its settings part (settingsFor) are one row, grouped by the Mods list's own pairing
// (shell/pairs.ts). One choice and one Remove cover both, both go into the pack, and the row opens for someone who wants
// one part only.
import type { LibraryEntry, LibraryRef, PackCredit, PackEnv, Profile, Side, StudioMod, StudioModChoice } from "../api/commands";
import { modRows } from "../shell/pairs";
import { defaultVersion, hasCompanionOptOut, type ModRow } from "../shell/mods";

export type Dep = "required" | "on" | "off";
export type Sides = "both" | "client" | "server";
export const depOf = (m: StudioMod): Dep => (m.dep === "required" ? "required" : m.default === false ? "off" : "on");
export const sidesOf = (e: PackEnv): Sides => (e.server === "unsupported" ? "client" : e.client === "unsupported" ? "server" : "both");
export const envOf = (s: Sides): PackEnv => s === "client" ? { client: "required", server: "unsupported" } : s === "server" ? { client: "unsupported", server: "required" } : { client: "required", server: "required" };

const keyOf = (m: { kind: string; id: string }) => m.kind + "/" + m.id;

export interface PackRow {
  mod: StudioMod;
  /** Its settings part, when the pack has both. */
  settings: StudioMod | null;
  /** A settings part the Library has for it and the pack leaves out. */
  offer: ModRow | null;
  /** What the Mods list says of a settings part that has no mod to go with (a warning). */
  note: string | null;
}

/** The pack's mods as the table lists them, in the pack's order; a settings part is inside its mod's row. */
export function packRows(mods: readonly StudioMod[], library: readonly LibraryEntry[] | null | undefined, profile: Profile | null | undefined): PackRow[] {
  const byKey = new Map(modRows(library, profile).map((r) => [r.key, r]));
  const inPack = new Map(mods.map((m) => [keyOf(m), m]));
  return mods.flatMap((m): PackRow[] => {
    const r = byKey.get(keyOf(m));
    if (r?.pairedInto && inPack.has(r.pairedInto)) return [];
    const part = r?.pairedCompanion;
    const settings = part ? inPack.get(part.key) ?? null : null;
    const note = r?.settingsFor && !r.pairedInto && r.note?.tone === "warn" ? r.note.text : null;
    return [{ mod: m, settings, offer: part && !settings ? part : null, note }];
  });
}

type CreditOf = { author?: string | null; source?: string | null } | undefined;
const said = (c: CreditOf) => !!(c?.author || c?.source);
/** One author, and one of the two has no link yet: no other credit, only a less complete one. */
const lacksLink = (a: CreditOf, b: CreditOf) => !!a?.author && a.author === b?.author && (!a.source || !b.source);

/** The Credits tab's rows: one for a pair, its credit written to both parts. When the two are credited differently
 *  (`of`: what is saved or identified), or the creator opened the row (`apart`, by the mod's key), each has a row, the
 *  settings part's marked as such (`part`). Two parts with one id have one credit, and so one row. */
export function creditRows(mods: readonly StudioMod[], library: readonly LibraryEntry[] | null | undefined, profile: Profile | null | undefined,
  of: (m: StudioMod) => CreditOf, apart: Readonly<Record<string, boolean>> = {}): { mods: StudioMod[]; part: boolean }[] {
  return packRows(mods, library, profile).flatMap(({ mod, settings }) => {
    if (!settings) return [{ mods: [mod], part: false }];
    const a = of(mod), b = of(settings);
    const differ = said(a) && said(b) && !lacksLink(a, b) && ((a!.author ?? "") !== (b!.author ?? "") || (a!.source ?? "") !== (b!.source ?? ""));
    const two = mod.id !== settings.id && (differ || !!apart[keyOf(mod)]);
    return two ? [{ mods: [mod], part: false }, { mods: [settings], part: true }] : [{ mods: [mod, settings], part: false }];
  });
}

/** The credits with what one part of a pair (`pairs`: ids) lacks taken from the other: all of it, or the link of the
 *  same author. What the creator typed (`touched`) stays as it is. */
export function pairedCredits(credits: Record<string, PackCredit>, pairs: readonly (readonly [string, string])[], touched: Readonly<Record<string, true>>): Record<string, PackCredit> {
  const next = { ...credits };
  for (const [a, b] of pairs)
    for (const [to, from] of [[a, b], [b, a]])
      if (!touched[to] && said(next[from]) && (!said(next[to]) || (!next[to].source && lacksLink(next[to], next[from])))) next[to] = next[from];
  return next;
}

/** The choices once the settings part a row left out is in the pack again: what its mod has now, whatever the part had
 *  before. A part whose own files name one side keeps it; one with the mod's id has the mod's choice already. */
export function withIncluded(mods: Record<string, StudioModChoice>, mod: StudioMod, part: { id: string; side?: Side | null }): Record<string, StudioModChoice> {
  if (part.id === mod.id) return mods;
  const dep = depOf(mod), sides = part.side === "client" || part.side === "server" ? part.side : sidesOf(mod.env);
  return { ...mods, [part.id]: choice(dep, sides) };
}

const choice = (dep: Dep, sides: Sides): StudioModChoice =>
  ({ dep: dep === "required" ? "required" : "optional", ...(dep === "required" ? {} : { default: dep === "on" }), ...(sides === "both" ? {} : { env: envOf(sides) }) });

/** The choices after one change of a row: `parts` are the mod and, when it is in the pack, its settings part. A part
 *  whose own files name one side keeps it: a client-only settings part does not go to a server with its mod. */
export function withChoice(mods: Record<string, StudioModChoice>, parts: readonly StudioMod[], change: { dep?: Dep; sides?: Sides }): Record<string, StudioModChoice> {
  const next = { ...mods };
  const done = new Set<string>();
  parts.forEach((m, i) => {
    // one choice per mod id (a mod and its settings part may share it): the first part's
    if (done.has(m.id)) return;
    done.add(m.id);
    const prev = mods[m.id];
    const curDep: Dep = prev ? (prev.dep === "required" ? "required" : prev.default === false ? "off" : "on") : depOf(m);
    const curSides: Sides = prev ? sidesOf(prev.env ?? m.env) : sidesOf(m.env);
    const keeps = i > 0 && (m.side === "client" || m.side === "server");
    const dep = change.dep ?? curDep, sides = keeps ? curSides : change.sides ?? curSides;
    next[m.id] = choice(dep, sides);
  });
  return next;
}

/** Library entries "Add from my Library" lists: those the pack lacks, a settings part inside its mod's entry (when the
 *  pack or this list has the mod). `filter` finds an entry by its own name or id, or its settings part's. */
export function addableRows(library: readonly LibraryEntry[], mods: readonly StudioMod[], profile: Profile | null | undefined, filter: string) {
  const have = new Set(mods.map(keyOf));
  const byKey = new Map(modRows(library, profile).map((r) => [r.key, r]));
  const open = library.filter((e) => !have.has(e.kind + "/" + e.id) && !e.id.startsWith("pack.") && !e.id.startsWith("local."));
  const listed = new Set(open.map((e) => e.kind + "/" + e.id));
  const needle = filter.trim().toLowerCase();
  const found = (e: { name: string; id: string } | null | undefined) => !!e && (e.name + " " + e.id).toLowerCase().includes(needle);
  return open.flatMap((entry) => {
    const row = byKey.get(entry.kind + "/" + entry.id);
    const into = row?.pairedInto;
    if (into && (have.has(into) || listed.has(into))) return [];
    const part = row?.pairedCompanion;
    // the settings part goes in with its mod, unless the pack has it or the player left it out of this profile
    const optedOut = !!part && hasCompanionOptOut(profile?.companionOptOuts, part.key);
    const settings = part && !have.has(part.key) && !optedOut ? part.lib : null;
    if (needle && !found(entry) && !found(part ? { name: part.name, id: part.id } : null)) return [];
    return [{ entry, settings: settings ?? null, optedOut: optedOut && !!part && !have.has(part.key) }];
  });
}

/** The Library entries a tick adds: the mod's newest version, and its settings part's when it has one. */
export function addRefs(row: ReturnType<typeof addableRows>[number]): LibraryRef[] {
  const ref = (e: LibraryEntry, v: LibraryEntry["versions"][number]): LibraryRef => ({ kind: e.kind, id: e.id, version: v.version, hash: v.hash });
  const out = [ref(row.entry, row.entry.versions[0])];
  const v = row.settings ? defaultVersion(row.settings) : undefined;
  if (row.settings && v) out.push(ref(row.settings, v));
  return out;
}
