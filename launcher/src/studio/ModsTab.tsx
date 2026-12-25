// Mods (DESIGN 3.1): the profile's mods as the pack carries them, each the exact Library version (pinned by kdh1);
// required, optional on or optional off (players switch optional ones in the preview), which sides need it, and where
// it comes from (the analysis, so the Credits step is mostly done already). Add from the Library or a file; remove. A mod
// and its settings part are one row (./pairs.ts, the Mods list's own pairing), which opens for one part only.
import { Fragment, useMemo, useState } from "react";
import { useQueryClient } from "@tanstack/react-query";
import * as api from "../api/commands";
import type { GameId, ImportReport, LibraryRef, Studio, StudioMod } from "../api/commands";
import { useLibrary, useProfile } from "../api/hooks";
import { useT } from "../i18n";
import { defaultVersion, setCompanionOptOut } from "../shell/mods";
import { withoutRows } from "../shell/removeMod";
import { Badge, Button, Modal, Select, Spinner, WellInput, pickPaths, runTask, toast } from "../ui";
import { addRefs, addableRows, depOf, packRows, sidesOf, withChoice, type Dep, type PackRow, type Sides } from "./pairs";
import { latestSource, matchWord, refreshStudio, useAnalysisOf, useSaveSource } from "./state";

export default function ModsTab({ studio: st, gameId }: { studio: Studio; gameId: GameId | null }) {
  const t = useT();
  const qc = useQueryClient();
  const save = useSaveSource(st.source.id);
  const an = useAnalysisOf(st);
  const [adding, setAdding] = useState(false);
  const [open, setOpen] = useState<Record<string, boolean>>({});
  // which two entries are one mod is in the Library's manifests and the pack's profile
  const lib = useLibrary(null);
  const profile = useProfile(st.source.profile);
  const rows = useMemo(() => packRows(st.mods, lib.data, profile.data), [st.mods, lib.data, profile.data]);
  const credit = (m: StudioMod) => an.report?.credits.find((c) => c.kind === m.kind && c.id === m.id);
  /** One change (the need or the sides) on top of the latest source: two quick changes keep each other. */
  const setChoice = (parts: StudioMod[], change: { dep?: Dep; sides?: Sides }) => {
    const base = latestSource(qc, st.source.id, st.source);
    save.mutate({ ...base, mods: withChoice(base.mods, parts, change) }, { onError: (e) => toast.error(e) });
  };
  const remove = async (parts: StudioMod[]) => {
    try {
      const p = await api.profileGet(st.source.profile);
      const next = { ...p, mods: { ...p.mods }, companionOptOuts: [...(p.companionOptOuts ?? [])] };
      withoutRows(next, parts.map((m) => ({ kind: m.kind, id: m.id, key: m.kind + "/" + m.id })));
      await api.profileSave(next);
      refreshStudio(qc, st.source.id);
    } catch (e) { toast.error(e, t("studio.mods.removeFailed", { name: parts[0].name })); }
  };
  /** "Include again": the settings part a row leaves out, into the pack's profile, switched as its mod is. */
  const include = async (row: PackRow) => {
    const part = row.offer;
    const version = part?.lib ? defaultVersion(part.lib) : undefined;
    if (!part?.kind || !version) return;
    try {
      const p = await api.profileGet(st.source.profile);
      const entry = { id: part.id, version: version.version, hash: version.hash, enabled: row.mod.enabled };
      const next = { ...p, mods: { ...p.mods, [part.kind]: [...(p.mods[part.kind] ?? []).filter((x) => x.id !== part.id), entry] }, companionOptOuts: [...(p.companionOptOuts ?? [])] };
      setCompanionOptOut(next, part.key, false);
      await api.profileSave(next);
      // an earlier choice of the part must not differ from its mod's
      const base = latestSource(qc, st.source.id, st.source);
      const mods = { ...base.mods };
      const dep = depOf(row.mod);
      if (dep === "required") delete mods[part.id];
      else mods[part.id] = { dep: "optional", default: dep === "on" };
      await api.studioSave(st.source.id, { ...base, mods });
      refreshStudio(qc, st.source.id);
    } catch (e) { toast.error(e, t("studio.mods.addFailed")); }
  };
  const addFile = async () => {
    if (!gameId) return;
    const paths = await pickPaths({ multiple: true, title: t("studio.mods.pickFile"), kind: "studioMods" });
    if (!paths?.length) return;
    try {
      const r = await runTask<ImportReport>(() => api.libraryImport(paths), { failed: t("studio.mods.addFailed") });
      const refs = [...r.imported, ...r.existing];
      if (refs.length) await api.libraryAddToProfile(gameId, st.source.profile, refs);
      refreshStudio(qc, st.source.id);
    } catch { /* toasted */ }
  };
  const need = (parts: StudioMod[], m: StudioMod, name = m.name) => (
    <Select value={depOf(m)} aria-label={t("studio.mods.needAria", { name })} data-testid={"studio-dep-" + m.id}
      onChange={(v) => setChoice(parts, { dep: v as Dep })}
      options={[{ value: "required", label: t("studio.mods.required") }, { value: "on", label: t("studio.mods.optionalOn") }, { value: "off", label: t("studio.mods.optionalOff") }]} />
  );
  const side = (parts: StudioMod[], m: StudioMod, name = m.name) => (
    <Select value={sidesOf(m.env)} aria-label={t("studio.mods.sidesAria", { name })} data-testid={"studio-sides-" + m.id}
      onChange={(v) => setChoice(parts, { sides: v as Sides })}
      options={[{ value: "both", label: t("studio.mods.both") }, { value: "client", label: t("studio.mods.client") }, { value: "server", label: t("studio.mods.server") }]} />
  );
  const source = (m: StudioMod) => {
    const c = credit(m);
    const own = m.credit ?? (c?.author ? { author: c.author, source: c.source ?? "" } : null);
    return own ? <span title={own.source}>{own.author}{c ? <span className="kst-dim"> · {t(matchWord(c.match))}</span> : null}</span>
      : an.running ? <span className="kst-dim">{t("studio.mods.checking")}</span> : <span className="kst-warn-text">{t("studio.mods.unknown")}</span>;
  };
  return (
    <section className="kst-section" data-testid="studio-mods">
      <div className="kst-row kst-between">
        <p className="kst-p">{t("studio.mods.lead", { profile: st.profileName ?? st.source.profile })}</p>
        <div className="kst-row">
          <Button onClick={() => setAdding(true)} disabled={!gameId} data-testid="studio-add-library">{t("studio.mods.addLibrary")}</Button>
          <Button onClick={() => void addFile()} disabled={!gameId} data-testid="studio-add-file">{t("studio.mods.addFile")}</Button>
        </div>
      </div>
      {st.mods.length === 0 ? <p className="kst-p kst-dim" data-testid="studio-mods-empty">{t("studio.mods.empty")}</p> : lib.isLoading || profile.isLoading ? <Spinner /> : (
        <table className="kst-table">
          <thead><tr><th>{t("studio.mods.mod")}</th><th>{t("studio.mods.version")}</th><th>{t("studio.mods.need")}</th><th>{t("studio.mods.sides")}</th><th>{t("studio.mods.source")}</th><th /></tr></thead>
          <tbody>
            {rows.map((row) => {
              const m = row.mod, s = row.settings;
              const parts = s ? [m, s] : [m];
              const shown = !!open[m.kind + ":" + m.id];
              const part = s ?? row.offer;
              // the settings part is off when the pack leaves it out, or has it off while its mod is on
              const off = !s || (depOf(s) === "off" && depOf(m) !== "off");
              return (
                <Fragment key={m.kind + ":" + m.id}>
                  <tr data-testid={"studio-mod-" + m.id}>
                    <td>
                      <span className="kst-mod-name">{m.name}</span> <Badge>{m.kind}</Badge>
                      {part && (
                        <>{" "}
                          <button type="button" className={"k-mod-companion-pill" + (off ? " off" : "")} aria-expanded={shown} data-testid={"studio-pair-" + m.id}
                            title={t("companions.pairedBadgeTitle", { id: part.kind + ":" + part.id })} onClick={() => setOpen((o) => ({ ...o, [m.kind + ":" + m.id]: !shown }))}>
                            {off ? t("companions.pairedBadgeOff") : t("companions.pairedBadge")}
                          </button>
                        </>
                      )}
                      {row.note && <div className="kst-warn-text">{row.note}</div>}
                    </td>
                    <td className="kst-mono">{m.version}</td>
                    <td>{need(parts, m)}</td>
                    <td>{side(parts, m)}</td>
                    <td className="kst-source">{source(m)}</td>
                    <td><Button size="s" variant="ghost" onClick={() => void remove(parts)} data-testid={"studio-remove-" + m.id}>{t("common.remove")}</Button></td>
                  </tr>
                  {shown && s && (
                    <tr data-testid={"studio-part-" + s.id} className="kst-part">
                      <td><span className="kst-mod-name">{t("companions.label", { name: s.name })}</span> <Badge>{s.kind}</Badge></td>
                      <td className="kst-mono">{s.version}</td>
                      <td>{need([s], s, t("companions.label", { name: s.name }))}</td>
                      <td>{side([s], s, t("companions.label", { name: s.name }))}</td>
                      <td className="kst-source">{source(s)}</td>
                      <td><Button size="s" variant="ghost" onClick={() => void remove([s])} data-testid={"studio-remove-" + s.id}>{t("companions.detailRemoveOnly")}</Button></td>
                    </tr>
                  )}
                  {shown && !s && row.offer && (
                    <tr data-testid={"studio-part-" + row.offer.id} className="kst-part">
                      <td><span className="kst-mod-name">{t("companions.label", { name: row.offer.name })}</span> <Badge>{row.offer.kind ?? "kiln"}</Badge></td>
                      <td className="kst-mono">{row.offer.version}</td>
                      <td colSpan={3} />
                      <td><Button size="s" variant="ghost" onClick={() => void include(row)} data-testid={"studio-include-" + row.offer.id}>{t("companions.detailInclude")}</Button></td>
                    </tr>
                  )}
                </Fragment>
              );
            })}
          </tbody>
        </table>
      )}
      {adding && gameId && <AddFromLibrary studio={st} gameId={gameId} onClose={() => setAdding(false)} />}
    </section>
  );
}

/** "Add from my Library": Library entries the profile does not list yet (newest version of each). A settings part is
 *  inside its mod's entry: one tick adds both. */
function AddFromLibrary({ studio: st, gameId, onClose }: { studio: Studio; gameId: GameId; onClose: () => void }) {
  const t = useT();
  const qc = useQueryClient();
  const lib = useLibrary(null);
  const profile = useProfile(st.source.profile);
  const [filter, setFilter] = useState("");
  const [picked, setPicked] = useState<Record<string, LibraryRef[]>>({});
  const [busy, setBusy] = useState(false);
  const rows = lib.isLoading || profile.isLoading ? [] : addableRows(lib.data ?? [], st.mods, profile.data, filter);
  const add = async () => {
    setBusy(true);
    try {
      await api.libraryAddToProfile(gameId, st.source.profile, Object.values(picked).flat());
      refreshStudio(qc, st.source.id);
      onClose();
    } catch (e) { toast.error(e, t("studio.mods.addFailed")); } finally { setBusy(false); }
  };
  return (
    <Modal open onClose={onClose} title={t("studio.mods.addLibrary")} width={600}
      footer={<><Button variant="ghost" onClick={onClose}>{t("common.cancel")}</Button>
        <Button variant="primary" loading={busy} disabled={!Object.keys(picked).length} onClick={() => void add()} data-testid="studio-add-confirm">{t("studio.mods.addN", { count: Object.keys(picked).length })}</Button></>}>
      <WellInput label={t("studio.mods.filter")} value={filter} onChange={(e) => setFilter(e.target.value)} data-esc-clears />
      <ul className="kst-pick" data-testid="studio-library">
        {rows.map((row) => {
          const e = row.entry, v = e.versions[0];
          const key = e.kind + ":" + e.id;
          return (
            <li key={key}>
              <label className="kst-tick">
                <input type="checkbox" className="k-check" checked={!!picked[key]} data-testid={"studio-lib-" + e.id}
                  onChange={(ev) => setPicked((p) => { const n = { ...p }; if (ev.target.checked) n[key] = addRefs(row); else delete n[key]; return n; })} />
                <span>{e.name} <span className="kst-dim kst-mono">{v.version}</span> <Badge>{e.kind}</Badge>
                  {row.settings ? <> <span className="k-mod-companion-pill">{t("companions.pairedBadge")}</span></>
                    : row.optedOut ? <> <span className="k-mod-companion-pill off">{t("companions.pairedBadgeOff")}</span></> : null}
                </span>
              </label>
            </li>
          );
        })}
        {!rows.length && <li className="kst-dim">{t("studio.mods.libraryEmpty")}</li>}
      </ul>
    </Modal>
  );
}
