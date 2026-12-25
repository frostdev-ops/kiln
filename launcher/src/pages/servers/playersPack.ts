// (0.2.0-dev.32.37) The players' pack picker's rules (ServerPlayersPack.tsx; tested in unit/players-pack.test.ts).
import type { LibraryEntry } from "../../api/commands";
import { modRows } from "../../shell/pairs";
import { SERVER_KINDS } from "./serverModsModel";

/** A Library entry only players need: a kind no server folder takes, or a copy made for the game client. */
export function clientOnly(e: LibraryEntry): boolean {
  return !SERVER_KINDS.includes(e.kind) || e.versions.some((v) => v.side === "client");
}

/** The picker's rows: Library mods the server does not run (no pack layers or player layers), client-only ones first,
 *  then by name; `q` filters by name or id. */
export function pickRows(library: LibraryEntry[], onServer: { kind: string; id: string }[], q = ""): LibraryEntry[] {
  const needle = q.trim().toLowerCase();
  return library
    .filter((e) => e.versions.length > 0 && !e.id.startsWith("pack.") && !e.id.startsWith("local."))
    .filter((e) => !onServer.some((m) => m.kind === e.kind && m.id === e.id))
    .filter((e) => !needle || `${e.name} ${e.id}`.toLowerCase().includes(needle))
    .sort((a, b) => Number(clientOnly(b)) - Number(clientOnly(a)) || a.name.localeCompare(b.name, undefined, { sensitivity: "base" }));
}

const keyOf = (m: { kind: string; id: string }) => m.kind + "/" + m.id;

/** "<kind>/<id>" of a settings part -> that of its mod, by the Mods list's own pairing over the Library. */
export function partsOf(library: readonly LibraryEntry[]): Map<string, string> {
  return new Map(modRows(library, null).flatMap((r): [string, string][] => (r.pairedInto ? [[r.key, r.pairedInto]] : [])));
}

/** A card of the picker: a mod with the settings part that goes with it (one tick for both). `settings`: the entry is a
 *  settings part standing alone, because its mod is the server's or it was picked without its mod. */
export interface PickRow { entry: LibraryEntry; part: LibraryEntry | null; settings: boolean }

/** pickRows with every settings part inside its mod's card; `q` finds a card by either's name or id. `picked` ("<kind>/
 *  <id>"): what the pack has already; a settings part in it without its mod keeps a card of its own, so it can be seen. */
export function pickPairs(library: readonly LibraryEntry[], onServer: { kind: string; id: string }[], q = "", picked: ReadonlySet<string> = new Set()): PickRow[] {
  const parts = partsOf(library);
  const offered = pickRows([...library], onServer);
  const listed = new Set(offered.map(keyOf));
  const mod = (e: LibraryEntry) => parts.get(keyOf(e)) ?? "";
  const inside = (e: LibraryEntry) => listed.has(mod(e)) && (!picked.has(keyOf(e)) || picked.has(mod(e)));
  const needle = q.trim().toLowerCase();
  const found = (e: LibraryEntry | null) => !!e && `${e.name} ${e.id}`.toLowerCase().includes(needle);
  return offered.filter((e) => !inside(e))
    .map((entry) => ({ entry, part: offered.find((e) => inside(e) && mod(e) === keyOf(entry)) ?? null, settings: parts.has(keyOf(entry)) }))
    .filter((r) => !needle || found(r.entry) || found(r.part));
}

/** The picks after a card's tick: the mod and its settings part go in and out together. */
export function togglePick(picks: ReadonlySet<string>, r: PickRow): Set<string> {
  const next = new Set(picks);
  const on = !next.has(keyOf(r.entry));
  for (const e of [r.entry, r.part]) if (e) { if (on) next.add(keyOf(e)); else next.delete(keyOf(e)); }
  return next;
}

/** How many mods the picks are: a mod with its settings part is one. */
export const countPicks = (picks: ReadonlySet<string>, rows: readonly PickRow[]) =>
  picks.size - rows.filter((r) => r.part && picks.has(keyOf(r.entry)) && picks.has(keyOf(r.part))).length;
