// The words for a server's settings. The rows, their options, the difficulty presets and the user-group rights come from
// the backend in English (kiln_manage::server::settings). The launcher has them in every language under the same keys (the
// admin pages' lists) and shows the backend's own text only for a key it does not know. What is sent stays the identifier.
import { GAME_SETTINGS, optionLabel } from "../../admin/gameSettings";
import { formatLocale, hasKey, t } from "../../i18n";
import type { GameSettingSpec } from "./serverApi";

export function settingWords(spec: GameSettingSpec) {
  const known = GAME_SETTINGS.find((s) => s.key === spec.key);
  return {
    label: known?.label() ?? spec.label,
    hint: known?.hint?.() ?? spec.hint ?? "",
    options: (spec.options ?? []).map((value) => ({ value, label: optionLabel(value) })),
  };
}

export function presetLabel(preset: string): string {
  const key = `servers.control.settings.preset.${preset}`;
  return hasKey(key) ? t(key) : preset;
}

/** What a backup on a control-port server was made for: Kiln's own kinds (the Backups page's names) and the Docker
 *  image's reasons. */
const BACKUP_KEYS = new Map<string, string>([
  ["kilnctl", "servers.backups.tarball"], ["mods-off", "servers.backups.modsOff"], ["new-build", "servers.backups.newBuild"],
  ["missing-content", "servers.backups.missingContent"], ["replaced", "saveBackups.reason.restore"], ["pre-restore", "saveBackups.reason.restore"],
  ["manual", "saveBackups.reason.manual"], ["launcher", "saveBackups.reason.manual"],
  ["scheduled", "servers.control.backups.reason.scheduled"], ["startup", "servers.control.backups.reason.startup"],
  ["shutdown", "servers.control.backups.reason.shutdown"], ["update", "servers.control.backups.reason.update"],
  ["pre-update", "servers.control.backups.reason.update"], ["import", "servers.control.backups.reason.import"],
]);

/** A reason an admin typed is shown as it is. */
export function backupReason(reason: string): string {
  if (reason === "kiln") return "Kiln.Saves";
  const key = BACKUP_KEYS.get(reason);
  return key ? t(key) : reason;
}

const RIGHT_KEYS: Record<string, string> = {
  canKickBan: "kwDeck.players.rightKickBan", canAccessInventories: "kwDeck.players.rightAccessInventories", canEditBase: "kwDeck.players.rightEditBase",
  canEditWorld: "kwDeck.players.rightEditWorld", canExtendBase: "kwDeck.players.rightExtendBase",
};

export const rightLabel = (right: { key: string; label: string }): string => (RIGHT_KEYS[right.key] ? t(RIGHT_KEYS[right.key]) : right.label);

/** A number as the shown language writes it; `digits`: that many decimals. */
export const numberText = (n: number | undefined, digits?: number) =>
  n?.toLocaleString(formatLocale(), digits === undefined ? undefined : { minimumFractionDigits: digits, maximumFractionDigits: digits });
