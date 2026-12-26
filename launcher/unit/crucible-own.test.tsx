// "You made this pack" (src/crucible/own.ts, OwnPack.tsx): the install and join dialogs of a pack the player made in
// Pack Studio here lead with Play your profile, offer Update your profile from the pack when its mods differ from the
// version shown, and keep Install a copy anyway as the second choice.   bun test unit/crucible-own.test.tsx
import { expect, test } from "bun:test";
import { renderToStaticMarkup } from "react-dom/server";
import type { OwnPack } from "../src/api/commands";
import { leadsWithOwn, ownDiffLines, ownSummary } from "../src/crucible/own";
import { OwnPackBody, OwnPackButtons } from "../src/crucible/OwnPack";

const own = (differs: OwnPack["differs"] = []): OwnPack => ({ studio: "shroudscrappersmodded", profile: "shroudscrappersmodded", profileName: "ShroudScrappersModded", differs });
const DIFFERS: OwnPack["differs"] = [
  { kind: "kiln", id: "more-hotbars", name: "More Hotbars", profile: "2.1.0", pack: "2.2.0" },
  { kind: "kiln", id: "night-sky", name: "Night Sky", profile: "0.3.1" },
  { kind: "native", id: "fps-unlock", name: "FPS Unlock", pack: "1.0.0" },
];
const testids = (html: string) => [...html.matchAll(/data-testid="([^"]+)"/g)].map((x) => x[1]);
const noop = () => {};

test("the dialog leads with the own profile until Install a copy anyway, never while the pack still uploads", () => {
  expect(leadsWithOwn({ own: own(), uploading: null }, false)).toBe(true);
  expect(leadsWithOwn({ own: own(), uploading: null }, true)).toBe(false);
  expect(leadsWithOwn({ own: own(), uploading: 40 }, false)).toBe(false);
  expect(leadsWithOwn({ own: null, uploading: null }, false)).toBe(false);
  expect(leadsWithOwn(undefined, false)).toBe(false);
});

test("the same mods: play your profile or install a copy, nothing to update", () => {
  const body = renderToStaticMarkup(<OwnPackBody own={own()} version="1.0.0" />);
  expect(body).toContain("You made this pack.");
  expect(body).toContain("Play your profile “ShroudScrappersModded”: your settings are there. A copy would keep settings of its own.");
  expect(body).toContain("Your profile has the same mods as version 1.0.0.");
  expect(testids(body)).toEqual(["crucible-own", "crucible-own-lead", "crucible-own-summary"]);
  const buttons = renderToStaticMarkup(<OwnPackButtons own={own()} busy={null} block={null} onPlay={noop} onUpdate={noop} onCopy={noop} />);
  // the first choice is the primary button, last in the footer; Install a copy anyway stays
  expect(testids(buttons)).toEqual(["crucible-own-copy", "crucible-own-play"]);
  expect(buttons).toContain("Install a copy anyway");
  expect(buttons).toMatch(/k-btn-primary[^>]*data-testid="crucible-own-play"|data-testid="crucible-own-play"[^>]*k-btn-primary/);
});

test("mods that differ are named, and Update your profile from the pack says it backs up first", () => {
  const o = own(DIFFERS);
  expect(ownSummary(o, "1.1.0")).toBe("Your profile differs from version 1.1.0 in 3 mods:");
  expect(ownSummary(own(DIFFERS.slice(0, 1)), "1.1.0")).toBe("Your profile differs from version 1.1.0 in 1 mod:");
  expect(ownDiffLines(o)).toEqual(["More Hotbars: yours 2.1.0, the pack's 2.2.0", "Night Sky 0.3.1: only in your profile", "FPS Unlock 1.0.0: only in the pack"]);
  const body = renderToStaticMarkup(<OwnPackBody own={o} version="1.1.0" hint="Close Enshrouded first." />);
  expect(testids(body)).toEqual(["crucible-own", "crucible-own-lead", "crucible-own-summary", "crucible-own-differs", "crucible-own-backup", "crucible-own-block"]);
  expect(body).toContain("Kiln backs up the profile and your saves first. Your settings stay as they are.");
  const buttons = renderToStaticMarkup(<OwnPackButtons own={o} busy={null} block={null} onPlay={noop} onUpdate={noop} onCopy={noop} />);
  expect(testids(buttons)).toEqual(["crucible-own-copy", "crucible-own-update", "crucible-own-play"]);
  expect(buttons).toContain("Update your profile from the pack");
});

test("a mod and its settings part count as one mod, and the settings' own versions are named", () => {
  const radiance = { kind: "greeneye", id: "radiance", name: "Radiance", profile: "2.1.0", pack: "2.0.0" } as const;
  const settings = { kind: "kiln", id: "radiance-controls", name: "Radiance", profile: "1.1.0", pack: "1.0.0", settingsFor: { engine: "greeneye", id: "radiance" } } as const;
  const both = own([radiance, settings]);
  expect(ownSummary(both, "1.1.0")).toBe("Your profile differs from version 1.1.0 in 1 mod:");
  expect(ownDiffLines(both)).toEqual(["Radiance: yours 2.1.0, the pack's 2.0.0", "Settings · Radiance: yours 1.1.0, the pack's 1.0.0"]);
  // the settings part alone is not mistaken for the mod
  const alone = own([settings]);
  expect(ownSummary(alone, "1.1.0")).toBe("Your profile differs from version 1.1.0 in 1 mod:");
  expect(ownDiffLines(alone)).toEqual(["Settings · Radiance: yours 1.1.0, the pack's 1.0.0"]);
});

test("Play waits while the game runs; everything waits while one choice runs", () => {
  const played = renderToStaticMarkup(<OwnPackButtons own={own(DIFFERS)} busy={null} block="Close Enshrouded first." onPlay={noop} onUpdate={noop} onCopy={noop} />);
  const tag = (html: string, id: string) => html.match(new RegExp(`<button[^>]*data-testid="${id}"[^>]*>`))?.[0] ?? "";
  expect(tag(played, "crucible-own-play")).toContain("disabled");
  expect(tag(played, "crucible-own-play")).toContain('title="Close Enshrouded first."');
  expect(tag(played, "crucible-own-copy")).not.toContain("disabled");
  const busy = renderToStaticMarkup(<OwnPackButtons own={own(DIFFERS)} busy="update" block={null} onPlay={noop} onUpdate={noop} onCopy={noop} />);
  for (const id of ["crucible-own-copy", "crucible-own-update", "crucible-own-play"]) expect(tag(busy, id)).toContain("disabled");
});

test("Update your profile from the pack waits while the game runs (its saves and mods are in use)", () => {
  const running = renderToStaticMarkup(<OwnPackButtons own={own(DIFFERS)} busy={null} block="Close Enshrouded first." updateBlock="Close Enshrouded first."
    onPlay={noop} onUpdate={noop} onCopy={noop} />);
  const tag = (html: string, id: string) => html.match(new RegExp(`<button[^>]*data-testid="${id}"[^>]*>`))?.[0] ?? "";
  expect(tag(running, "crucible-own-update")).toContain("disabled");
  expect(tag(running, "crucible-own-update")).toContain('title="Close Enshrouded first."');
  // no game chosen: Play waits, the update (the data folder only) does not
  const noGame = renderToStaticMarkup(<OwnPackButtons own={own(DIFFERS)} busy={null} block="Choose a game first." updateBlock={null} onPlay={noop} onUpdate={noop} onCopy={noop} />);
  expect(tag(noGame, "crucible-own-update")).not.toContain("disabled");
});
