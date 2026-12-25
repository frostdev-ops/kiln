// Mods that change the game outside Kiln (kiln_manage::outside_mods, which knows them): the launcher's words for the
// warning, where a mod is added, on its row while it is on, and in Doctor. A warning only: adding, switching on and
// playing work as for any mod.
import { t } from "../i18n";

/** A text to send to a mod's author. */
export const SHARE_AUTHOR_URL = "https://frostdev.io/kiln/why#share-author";

/** The warning about the mods `names` (the backend's names for them). */
export const outsideText = (names: readonly string[]): string => t("shell.outside.text", { mods: names.join(", "), count: names.length });
