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
 *  settings part standing alone, because its mod is the server's. */
export interface PickRow { entry: LibraryEntry; part: LibraryEntry | null; settings: boolean }

/** pickRows with every settings part inside its mod's card; `q` finds a card by either's name or id. */
export function pickPairs(library: readonly LibraryEntry[], onServer: { kind: string; id: string }[], q = ""): PickRow[] {
  const parts = partsOf(library);
  const offered = pickRows([...library], onServer);
  const listed = new Set(offered.map(keyOf));
  const inside = (e: LibraryEntry) => listed.has(parts.get(keyOf(e)) ?? "");
  const needle = q.trim().toLowerCase();
  const found = (e: LibraryEntry | null) => !!e && `${e.name} ${e.id}`.toLowerCase().includes(needle);
  return offered.filter((e) => !inside(e))
    .map((entry) => ({ entry, part: offered.find((e) => parts.get(keyOf(e)) === keyOf(entry)) ?? null, settings: parts.has(keyOf(entry)) }))
    .filter((r) => !needle || found(r.entry) || found(r.part));
}
