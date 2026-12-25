// Pack Studio with a mod and its settings part (mock mode, ?companions=1): one row and one choice for both, the row
// opens for one part, and one tick adds both from the Library. KILN_STUDIO_SHOTS=<dir> saves screenshots.
import { expect, test, type Page } from "@playwright/test";
import { mkdirSync } from "node:fs";

const SHOTS = process.env.KILN_STUDIO_SHOTS;
const shot = async (page: Page, name: string) => { if (SHOTS) { mkdirSync(SHOTS, { recursive: true }); await page.screenshot({ path: SHOTS + "/" + name + ".png", fullPage: false, animations: "disabled" }); } };
type Mods = Record<string, { id: string; enabled: boolean }[]>;
const choices = (page: Page) => page.evaluate(() => (window as unknown as { __kilnStudioMock: { state: () => { source: { mods: Record<string, unknown> } }[] } }).__kilnStudioMock.state()[0].source.mods);
const profileIds = (page: Page) => page.evaluate(async () => {
  const m = (await import("/src/api/commands.ts")) as unknown as { profileGet: (id: string) => Promise<{ mods: Mods }> };
  const p = await m.profileGet("ember-run");
  return Object.entries(p.mods).flatMap(([kind, list]) => list.map((x) => kind + "/" + x.id));
});

test("a mod and its settings part are one row, one choice and one tick", async ({ page }) => {
  await page.goto("/?mock=1&companions=1#/studio/ember-run/mods");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  const table = page.getByTestId("studio-mods");
  await expect(table.getByTestId("studio-mod-unlock-map-markers")).toBeVisible();
  await expect(table.getByTestId("studio-mod-worst-map-controls")).toHaveCount(0);
  await expect(page.getByTestId("studio-pair-unlock-map-markers")).toHaveText("+ Kiln settings");
  // same name, no declared pair: two rows
  await expect(table.getByTestId("studio-mod-legacy-map-core")).toBeVisible();
  await expect(table.getByTestId("studio-mod-legacy-map-ui")).toBeVisible();
  await table.getByTestId("studio-mod-legacy-map-core").scrollIntoViewIfNeeded();
  await shot(page, "pack-maker-one-row");

  await page.getByTestId("studio-pair-unlock-map-markers").click();
  await expect(page.getByTestId("studio-part-worst-map-controls")).toContainText("Settings · Map");
  await shot(page, "pack-maker-row-open");

  await page.getByTestId("studio-dep-unlock-map-markers").selectOption("off");
  await expect.poll(() => choices(page)).toMatchObject({ "unlock-map-markers": { dep: "optional", default: false }, "worst-map-controls": { dep: "optional", default: false } });

  await page.getByTestId("studio-add-library").click();
  const library = page.getByTestId("studio-library");
  await expect(library.getByTestId("studio-lib-radiance")).toBeVisible();
  await expect(library.getByTestId("studio-lib-radiance-controls")).toHaveCount(0);
  await shot(page, "pack-maker-add");
  await library.getByTestId("studio-lib-radiance").check();
  await page.getByTestId("studio-add-confirm").click();
  await expect(page.getByTestId("studio-mod-radiance")).toBeVisible();
  expect(await profileIds(page)).toEqual(expect.arrayContaining(["greeneye/radiance", "kiln/radiance-controls"]));

  // Remove takes both; Remove settings only leaves the mod, which then offers its settings again
  await page.getByTestId("studio-remove-radiance").click();
  await expect(page.getByTestId("studio-mod-radiance")).toHaveCount(0);
  expect(await profileIds(page)).not.toContain("kiln/radiance-controls");
  await page.getByTestId("studio-remove-worst-map-controls").click();
  await expect(page.getByTestId("studio-pair-unlock-map-markers")).toHaveText("Kiln settings off");
  await page.getByTestId("studio-include-worst-map-controls").click();
  await expect(page.getByTestId("studio-pair-unlock-map-markers")).toHaveText("+ Kiln settings");
});

test("a settings part by someone else gets a credit of its own", async ({ page }) => {
  await page.goto("/?mock=1&companions=1#/studio/ember-run/credits");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  const credits = page.getByTestId("studio-credits");
  await expect(credits.getByTestId("studio-credit-unlock-map-markers")).toBeVisible();
  await expect(credits.getByTestId("studio-credit-worst-map-controls")).toHaveCount(0);
  await page.getByTestId("studio-credit-pair-unlock-map-markers").click();
  await expect(credits.getByTestId("studio-credit-worst-map-controls")).toContainText("Settings · Map");
  await page.getByTestId("studio-author-unlock-map-markers").fill("Iona");
  await page.getByTestId("studio-source-unlock-map-markers").fill("https://example.test/map");
  await page.getByTestId("studio-author-worst-map-controls").fill("Bram");
  await page.getByTestId("studio-source-worst-map-controls").fill("https://example.test/map-settings");
  await shot(page, "pack-maker-credits");
  await page.getByTestId("studio-credits-save").click();
  // saved: both people, and still two rows
  await expect(page.getByTestId("studio-credits-save")).toBeDisabled();
  await expect(page.getByTestId("studio-author-unlock-map-markers")).toHaveValue("Iona");
  await expect(page.getByTestId("studio-author-worst-map-controls")).toHaveValue("Bram");
});
