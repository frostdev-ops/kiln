// The Mods list's pairs for the lists that are not the Mods list (Pack Studio, a share's mod count, the players' pack,
// the command palette): which entry is the settings part of which mod is buildRows' own answer (./mods.ts), asked about
// the Library and one profile with no game and no last start. There is no second rule.
import type { LibraryEntry, Profile } from "../api/commands";
import { buildRows, type ModRow } from "./mods";

/** The Mods list's rows for a Library and a profile (null: no profile, the Library's entries alone). A settings part that
 *  belongs to a mod has `pairedInto` (the mod's "<kind>/<id>"), the mod has `pairedCompanion`. */
export function modRows(library: readonly LibraryEntry[] | null | undefined, profile: Profile | null | undefined): ModRow[] {
  return buildRows({ library: [...(library ?? [])], profile: profile ?? null, preview: null, found: [], launch: null, retained: [], xhlHost: null });
}

/** How many mods the profile lists twice over: a mod and its settings part count as one, as in the Mods list. */
export function pairsListed(library: readonly LibraryEntry[] | null | undefined, profile: Profile | null | undefined): number {
  return modRows(library, profile).filter((r) => r.entry && r.pairedCompanion?.entry).length;
}
