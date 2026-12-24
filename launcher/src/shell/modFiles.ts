// The files a player can add as mods: what kiln_manage::library imports (library::archive_kind: zip, 7z and rar,
// unpacked into a private folder; a rar with a tool the PC has) and DLLs. Folders are dropped on the window (the file
// dialog picks files). The "Add mods" dialog and the hints that name the formats read this.
import { t } from "../i18n";

/** The file dialog's extensions, without the dot. */
export const MOD_FILE_EXTENSIONS = ["zip", "7z", "rar", "dll", "kiln"];

/** "zip" → "[zZ][iI][pP]": the extension in any letter case, as a glob. */
export const anyCase = (ext: string) => [...ext].map((c) => (c.toLowerCase() === c.toUpperCase() ? c : `[${c.toLowerCase()}${c.toUpperCase()}]`)).join("");

/** The "Add mods" dialog's filter for a platform. The Library takes an extension in any case (archive_kind lowers
 *  it), but Linux's dialogs match patterns case-sensitively. The dialog library (rfd 0.17, under tauri-plugin-dialog
 *  2.8) puts the extension unchanged after "*." on both of its Linux paths: GTK's gtk_file_filter_add_pattern
 *  (gtk3/file_dialog/dialog_ffi.rs) and the desktop portal's glob filters (xdg_desktop_portal.rs), whose GTK and GNOME
 *  backends hand the glob to the same GtkFileFilter. Its globs take character classes (checked with GTK 3 and 4:
 *  `*.[zZ][iI][pP]` takes NightOwl.Zip, a.zip and b.ZIP), so Linux gets one pattern per extension that matches every
 *  letter case. Windows matches `*.zip` without case and macOS by type: one plain pattern each. */
export function modFileFilters(windowsOrMac: boolean, extensions = MOD_FILE_EXTENSIONS): { name: string; extensions: string[] }[] {
  // the filter's name is read when the dialog opens (a getter), so it is in the language of that moment
  return [{ get name() { return t("shell.modFiles.filterName"); }, extensions: windowsOrMac ? extensions : extensions.map(anyCase) }];
}

/** The filter for this window's platform. */
const plain = typeof navigator !== "undefined" && /Windows|Macintosh|Mac OS X/i.test(navigator.userAgent);
export const MOD_FILE_FILTERS = modFileFilters(plain);
export const SERVER_MOD_FILE_FILTERS = modFileFilters(plain, [...MOD_FILE_EXTENSIONS, "kilnpack"]);

/** "zip, 7z, rar, folder or DLL", for a sentence. */
export const modFileWords = () => t("shell.modFiles.words");

/** Used by both window drops and associated-file opens. Packs require Crucible's preview, never Library import. */
export function takePackFiles(paths: string[], preview: (path: string) => void): string[] {
  const pack = paths.find(p => /\.kilnpack$/i.test(p));
  if (pack) preview(pack);
  return paths.filter(p => !/\.kilnpack$/i.test(p));
}

/** (0.2.0-dev.33.31) The files the system handed the launcher (a double-click: commands/mod_files.rs): taken once when
 *  the window listens, and then whenever the backend says some wait (`kiln://mod-files`, its watcher's word, again each
 *  second until they are taken), and when the window gets the focus, should that word be missing (a double-click brings
 *  the window to the front). No timer of its own: asking every second woke an open launcher for nothing. What was taken
 *  is delivered even after `stop`: it is read once. */
export function followModFiles(listen: (changed: () => void) => Promise<() => void>, take: () => Promise<string[]>,
  deliver: (paths: string[]) => void, front: EventTarget | undefined = globalThis.window): () => void {
  let live = true;
  let off: (() => void) | undefined;
  const run = () => void take().then((paths) => { if (paths.length) deliver(paths); }).catch(() => {});
  front?.addEventListener("focus", run);
  listen(() => { if (live) run(); }).then(
    (f) => { if (!live) return f(); off = f; run(); },
    () => { if (live) run(); });
  return () => { live = false; front?.removeEventListener("focus", run); off?.(); };
}
