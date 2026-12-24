// The "Add mods" file dialog offers every package the Library imports (player report of 13 Nov 2026: a .rar or .7z
// was not even shown). The archive list is kiln_manage::library::archive_kind's own, read from the crate's source, so
// a format the crate learns and the dialog lacks fails here.
import { describe, expect, test } from "bun:test";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { followModFiles, MOD_FILE_EXTENSIONS, modFileFilters } from "../src/shell/modFiles";

const library = readFileSync(join(import.meta.dir, "..", "..", "crates", "kiln-manage", "src", "library.rs"), "utf8");

test("the dialog offers every archive kind the Library unpacks, and DLLs", () => {
  const body = /fn archive_kind\(path: &Path\)[^{]*\{([\s\S]*?)\n\}/.exec(library)?.[1] ?? "";
  const archives = [...body.matchAll(/"([a-z0-9]+)" => Some\(ArchiveKind::/g)].map((m) => m[1]);
  expect(archives).toEqual(["zip", "7z", "rar"]);
  for (const ext of [...archives, "dll"]) expect(MOD_FILE_EXTENSIONS).toContain(ext);
  expect(modFileFilters(true)).toEqual([{ name: "Mods", extensions: MOD_FILE_EXTENSIONS }]);
});

// review findings 5 and B3: Linux's dialogs (GTK, the desktop portal) match `*.<ext>` case-sensitively, so MOD.7Z and
// then NightOwl.Zip or mod.Rar stayed hidden; a class per letter takes every case (GTK 3 and 4 checked by hand)
test("on Linux each extension is one glob that takes every letter case; Windows and macOS get the plain extensions", () => {
  const linux = modFileFilters(false)[0].extensions;
  expect(linux).toEqual(["[zZ][iI][pP]", "7[zZ]", "[rR][aA][rR]", "[dD][lL][lL]", "[kK][iI][lL][nN]"]);
  // the glob "*.<ext>" as rfd builds it, read as GTK reads it (character classes, no case folding)
  const re = linux.map((e) => new RegExp(`^.*\\.${e}$`));
  const shown = (name: string) => re.some((r) => r.test(name));
  for (const n of ["NightOwl.Zip", "a.zip", "B.ZIP", "mod.Rar", "x.rAR", "c.7Z", "d.7z", "Plug.Dll"]) expect(shown(n)).toBe(true);
  for (const n of ["notes.txt", "a.zipx", "zip"]) expect(shown(n)).toBe(false);
  expect(modFileFilters(true)[0].extensions).toEqual(["zip", "7z", "rar", "dll", "kiln"]);
});

// (0.2.0-dev.33.31) An open launcher that sits there asks the backend nothing: the files the system handed it are taken
// once when the window listens, and after that only when the backend says some wait.
describe("files the system handed the launcher", () => {
  const settle = () => new Promise((r) => setTimeout(r, 0));

  test("taken once at the start and once per word of the backend, never by a timer", async () => {
    const timers: unknown[] = [];
    const real = globalThis.setInterval;
    globalThis.setInterval = ((...a: unknown[]) => { timers.push(a); return 0; }) as unknown as typeof setInterval;
    let say: () => void = () => {};
    let off = 0, asked = 0;
    let waiting: string[] = [];
    const got: string[][] = [];
    try {
      const stop = followModFiles(async (changed) => { say = changed; return () => { off++; }; },
        async () => { asked++; const out = waiting; waiting = []; return out; }, (p) => got.push(p));
      await settle();
      expect(asked).toBe(1);
      expect(got).toEqual([]);
      waiting = ["/tmp/a.kiln"];
      say();
      await settle();
      expect(asked).toBe(2);
      expect(got).toEqual([["/tmp/a.kiln"]]);
      stop();
      say();
      await settle();
      expect([asked, off]).toEqual([2, 1]);
      expect(timers).toEqual([]);
    } finally {
      globalThis.setInterval = real;
    }
  });

  // the backend's word can be missing: no listener (listen refused), a watcher that ended. The window coming to the front
  // after the double-click asks too.
  test("also taken when the window gets the focus, until stopped", async () => {
    const win = new EventTarget();
    let asked = 0;
    const got: string[][] = [];
    const stop = followModFiles(() => Promise.reject(new Error("no events")), async () => (++asked === 2 ? ["/tmp/b.kiln"] : []), (p) => got.push(p), win);
    await settle();
    expect(asked).toBe(1);
    win.dispatchEvent(new Event("focus"));
    await settle();
    expect([asked, got]).toEqual([2, [["/tmp/b.kiln"]]]);
    stop();
    win.dispatchEvent(new Event("focus"));
    await settle();
    expect(asked).toBe(2);
  });

  test("stopped before the listener is there: it is let go and nothing is asked", async () => {
    let off = 0, asked = 0;
    const stop = followModFiles(async () => () => { off++; }, async () => { asked++; return []; }, () => {});
    stop();
    await settle();
    expect([asked, off]).toEqual([0, 1]);
  });
});
