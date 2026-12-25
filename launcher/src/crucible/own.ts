// "You made this pack" (kiln_manage::modpack::studio::OwnPack): a pack the player is about to install or join that they
// made in Pack Studio here. The dialogs lead with playing the pack's own profile, where the creator's settings are; a copy
// would keep settings of its own (AlphaNovaLight's split settings, dev.32). Pure (the strings only), tested in
// unit/crucible-own.test.tsx.
import type { OwnPack } from "../api/commands";
import { t } from "../i18n";

/** One line per mod that differs: "Lantern Glow: yours 1.3.0, the pack's 1.2.0", "Night Sky: only in your profile"; a
 *  mod's settings part is named as such ("Settings · Radiance: yours 1.1.0, the pack's 1.0.0"). */
export function ownDiffLines(own: OwnPack): string[] {
  return own.differs.map((d) => {
    const name = d.settingsFor ? t("companions.label", { name: d.name }) : d.name;
    return d.profile && d.pack ? t("crucible.own.diffBoth", { name, mine: d.profile, theirs: d.pack })
      : d.profile ? t("crucible.own.diffMine", { name, mine: d.profile }) : t("crucible.own.diffPack", { name, theirs: d.pack ?? "" });
  });
}

/** How the profile compares with the version shown ("the same mods as version 1.0.0", or how many differ: a mod and its
 *  settings part are one). */
export function ownSummary(own: OwnPack, version: string): string {
  const count = own.differs.filter((d) => !d.settingsFor || !own.differs.some((x) => x.kind === d.settingsFor!.engine && x.id === d.settingsFor!.id)).length;
  return count ? t("crucible.own.differs", { count, version }) : t("crucible.own.same", { version });
}

/** The dialog shows the "You made this pack" choice (not the copy's install) until the player picks Install a copy. */
export const leadsWithOwn = (m: { own: OwnPack | null; uploading: number | null } | undefined, copy: boolean) => !!m?.own && m.uploading == null && !copy;
