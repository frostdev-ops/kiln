// Pack Studio groups a mod and its settings part (settingsFor) as the Mods list does: one row, one choice for both, both
// in the pack. A player took the two same-named rows for duplicates and could have removed one of them.
import { expect, test } from "bun:test";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { renderToStaticMarkup } from "react-dom/server";
import type { LibraryEntry, LibraryVersion, ModKind, Profile, ProfileMod, Studio, StudioMod } from "../src/api/commands";
import { qk } from "../src/api/hooks";
import { emptyMods } from "../src/api/kinds";
import ModsTab from "../src/studio/ModsTab";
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
