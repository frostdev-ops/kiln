// The Mods list's rule for a mod and its Kiln settings part, case by case, from the table the game's Mods page is tested
// with too (managed/tests/Kiln.Ui.Tests/ModPairsTests.cs): the two decide the same.   bun test unit/mod-pairs-table.test.ts
import { expect, test } from "bun:test";
import table from "../../schema/fixtures/mod-pairs.json";
import type { FoundMod, LibraryEntry, ModKind, Profile, ProfileMod } from "../src/api/commands";
import { emptyMods } from "../src/api/kinds";
import { t } from "../src/i18n";
import { buildRows } from "../src/shell/mods";

interface Mod { id: string; settingsFor?: string; off?: boolean; gone?: boolean; folder?: boolean; reported?: string }

const split = (key: string) => {
  const at = key.indexOf("/");
  return { engine: key.slice(0, at) as ModKind, id: key.slice(at + 1) };
};
const hash = (id: string) => `kdh1:${id.padEnd(64, "0").slice(0, 64)}`;

function library(m: Mod): LibraryEntry {
  const { engine, id } = split(m.id);
  const unreadable = m.settingsFor === "?";
  return {
    kind: engine, id, name: id,
    versions: [{
      version: "1.0.0", hash: hash(id), folder: `library/${engine}/${id}/1.0.0`, imported: "2026-01-01T00:00:00Z", side: "client", clients: "none",
      size: 1, source: null, manifestId: m.reported ?? null, manifest: unreadable ? { settingsFor: 7 } : null,
      ...(m.settingsFor && !unreadable ? { settingsFor: split(m.settingsFor) } : {}),
    }],
  };
}

function found(m: Mod): FoundMod {
  const { engine, id } = split(m.id);
  return {
    kind: engine, id, name: id, version: "1.0.0", path: engine === "kiln" ? `kiln/mods/${id}` : `${engine}/${id}`, state: "loads", via: "kiln",
    reason: "", ...(m.settingsFor ? { settingsFor: split(m.settingsFor) } : {}),
  };
}

function profile(mods: Mod[]): Profile {
  const lists = emptyMods() as Record<ModKind, ProfileMod[]>;
  for (const m of mods.filter((x) => !x.folder)) {
    const { engine, id } = split(m.id);
    lists[engine].push({ id, version: "1.0.0", hash: hash(id), enabled: !m.off });
  }
  return {
    format: 1, id: "p", name: "Test", created: "2026-01-01T00:00:00Z", updated: "2026-01-01T00:00:00Z", generation: 1, notes: "", mods: lists,
    dropins: [], dataDir: "shared", server: null,
  };
}

for (const c of table.cases as { name: string; mods: Mod[]; pairs: string[]; alone?: string[] }[])
  test(c.name, () => {
    const rows = buildRows({
      library: c.mods.filter((m) => !m.folder && !m.gone).map(library), profile: profile(c.mods), preview: null,
      found: c.mods.filter((m) => m.folder).map(found), launch: null, retained: [], xhlHost: null,
    });
    const pairs = rows.flatMap((r) => (r.pairedCompanion ? [`${r.kind}/${r.id} + ${r.pairedCompanion.kind}/${r.pairedCompanion.id}`] : []));
    expect(pairs.sort()).toEqual([...c.pairs].sort());
    const alone = rows.filter((r) => r.settingsFor && r.wontRun === t("companions.inactive", { id: r.settingsFor.replace("/", ":") }));
    if (c.alone) expect(alone.map((r) => `${r.kind}/${r.id}`).sort()).toEqual([...c.alone].sort());
  });
