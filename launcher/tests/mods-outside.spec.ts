// Mods that change the game outside Kiln (kiln_manage::outside_mods, `?outside`): a small mark on the row while one is
// on, its text one click away in the mod's details (the Deck too), the add's details and Doctor, and no switch taken away.
import { expect, test, type Page } from "@playwright/test";

/** A press and release on the Deck's native reader (src-tauri/src/deck/gamepad.rs). */
const press = async (page: Page, button: string) => {
  for (const pressed of [true, false])
    await page.evaluate(([b, p]) => (window as unknown as { __kilnMock: { emit: (n: string, v: unknown) => void } }).__kilnMock
      .emit("kiln://gamepad", { kind: "button", button: b, pressed: p, repeat: false, device: "event9" }), [button, pressed] as const);
  await page.waitForTimeout(60);
};
const ASK = "How to ask for a Kiln version";

test("a mod that changes the game outside Kiln is marked while it is on, with the text one click away", async ({ page }) => {
  await page.goto("/?outside#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  const list = page.locator(".k-hero").getByRole("list", { name: "Mods" });
  const row = (name: string) => list.getByRole("listitem").filter({ has: page.getByText(name, { exact: true }) });

  const mark = row("Wayfarer").getByTestId("mod-outside");
  await expect(mark).toHaveText("Changes the game outside Kiln", { timeout: 10_000 });
  await expect(row("Wayfarer").getByRole("switch")).toBeEnabled();
  // off, and a supported mod of the same engine: no mark
  await expect(row("Rusty Core")).toBeVisible();
  await expect(row("Rusty Core").getByTestId("mod-outside")).toHaveCount(0);
  await expect(row("Zoom Out").getByTestId("mod-outside")).toHaveCount(0);

  await mark.click();
  const details = page.getByTestId("mod-details-outside");
  await expect(details).toContainText("Wayfarer changes the game directly, in places Kiln and its mods use too.");
  await expect(details.getByRole("button", { name: "How to ask for a Kiln version" })).toBeVisible();

  // switched off, the mark goes; switched on again, it is back
  await row("Wayfarer").getByRole("switch").click();
  await expect(row("Wayfarer").getByTestId("mod-outside")).toHaveCount(0);
  await row("Wayfarer").getByRole("switch").click();
  await expect(row("Wayfarer").getByTestId("mod-outside")).toBeVisible();
});

for (const [look, query] of [["Classic", ""], ["Hearth Dusk", "&lookChoice=new"]] as const) {
  test(`the Deck marks it and says why behind Y (${look})`, async ({ page }) => {
    await page.goto(`/?deck=steamdeck&outside${query}#/deck/mods`);
    await page.locator(".k-splash").waitFor({ state: "detached" });
    const row = (id: string) => page.locator(`[data-deck-id="${id}"]`);
    const way = row("mod-greeneye-wayfarer-pack");
    await expect(way).toContainText("Changes the game outside Kiln", { timeout: 10_000 });
    const y = page.locator('.deck-hint[data-hint="y"]');
    // Classic has no mod details: Y is there for the marked mod only
    if (look === "Classic") {
      await row("mod-greeneye-zoom-out").focus();
      await expect(y).toHaveCount(0);
    }
    await way.focus();
    await expect(y).toContainText("Details");
    await press(page, "y");
    const say = page.getByTestId("mod-details-outside");
    await expect(say).toContainText("Wayfarer changes the game directly, in places Kiln and its mods use too.");
    await expect(row("detail-share-author")).toContainText(ASK);
    await press(page, "b");
    await expect(say).toHaveCount(0);
  });
}

/** The language, as Settings sets it. */
const speak = (page: Page, tag: string) => page.evaluate(async (language) => {
  const api = await import("/src/api/commands.ts");
  await api.appSettingsSet({ ...(await api.appSettingsGet()), language });
  const i18n = await import("/src/i18n/index.ts");
  await i18n.ensureLanguage(language);
  i18n.setLanguage(language);
}, tag);
const MARKS = { en: "Changes the game outside Kiln", it: "Modifica il gioco al di fuori di Kiln", ru: "Меняет игру помимо Kiln" };

for (const [width, height] of [[1024, 640], [1440, 900]] as const) {
  for (const density of ["comfortable", "compact"] as const) {
    test(`the mark never cuts the version: ${density} rows at ${width}`, async ({ page }) => {
      await page.setViewportSize({ width, height });
      await page.addInitScript((d) => localStorage.setItem("kiln.modDensity", d), density);
      await page.goto("/?outside&look=new#/about");
      await page.locator(".k-splash").waitFor({ state: "detached" });
      for (const [language, words] of Object.entries(MARKS)) {
        // from another page, as a player changes it
        await speak(page, language);
        await page.evaluate(() => { location.hash = "#/"; });
        await expect(page.locator(`.k-mods[data-density="${density}"]`)).toBeVisible({ timeout: 10_000 });
        const row = page.locator("ul.k-mods-list li.k-mod").filter({ has: page.getByTestId("mod-outside") });
        const mark = row.getByTestId("mod-outside");
        const readable = async (state: string) => {
          await expect(mark, `${language}, ${state}`).toHaveAccessibleName(words);
          await expect(mark, `${language}, ${state}`).toBeInViewport({ ratio: 1 });
          const cut = await row.evaluate((li) => {
            const right = (el: Element | null) => el!.getBoundingClientRect().right;
            const button = li.querySelector('[data-testid="mod-outside"]')!, note = li.querySelector(".k-mod-note");
            return { version: right(li.querySelector(".k-d6-mod-sub code")) - right(li.querySelector(".k-d6-mod-sub")), mark: right(button) - right(note), icon: right(button.querySelector("svg")) - right(button) };
          });
          expect(cut.version, `${language}, ${state}: the version is whole`).toBeLessThanOrEqual(0.5);
          expect(cut.mark, `${language}, ${state}: the mark is whole`).toBeLessThanOrEqual(0.5);
          expect(cut.icon, `${language}, ${state}: its icon is whole`).toBeLessThanOrEqual(0.5);
        };
        await mark.scrollIntoViewIfNeeded();
        await readable("the list");
        await mark.click();
        await expect(page.getByTestId("mod-details-outside")).toBeVisible();
        await mark.scrollIntoViewIfNeeded();
        await readable("beside the details");
        await page.evaluate(() => { location.hash = "#/about"; });
        await expect(mark).toHaveCount(0);
      }
    });
  }
}

test("on the Deck's Classic look a mod with a Kiln settings companion keeps that menu, which says it too", async ({ page }) => {
  await page.goto("/?deck=steamdeck&outside&companions#/deck/mods");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  const map = page.locator('[data-deck-id="mod-greeneye-unlock-map-markers"]');
  await expect(map).toContainText("Changes the game outside Kiln", { timeout: 10_000 });
  await map.focus();
  await expect(page.locator('.deck-hint[data-hint="y"]')).toContainText("Kiln settings");
  await press(page, "y");
  const menu = page.locator('[data-deck-dialog="companion"]');
  await expect(menu.locator('[data-deck-id="companion-toggle"]')).toBeVisible();
  await expect(menu.getByTestId("mod-details-outside")).toContainText("Map changes the game directly");
  await expect(menu.locator('[data-deck-id="detail-share-author"]')).toContainText(ASK);
});

const SAYS = "Lantern Glow changes the game directly, in places Kiln and its mods use too.";
const nxm = (page: Page, url: string) => page.evaluate((u) => (window as unknown as { __kilnNexusMock: { nxm: (u: string) => boolean } }).__kilnNexusMock.nxm(u), url);

test("a drop adds it, on, and says it once", async ({ page }) => {
  await page.goto("/?outside#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.locator(".k-door")).toHaveAccessibleName("Play Ember run", { timeout: 10_000 });
  const files = await page.evaluateHandle(() => { const d = new DataTransfer(); d.items.add(new File(["x"], "lantern-glow-1.1.0.zip")); return d; });
  await page.locator(".k-hero").dispatchEvent("dragover", { dataTransfer: files });
  await page.locator(".k-hero").dispatchEvent("drop", { dataTransfer: files });
  const item = page.locator(".k-toast").filter({ hasText: "Added Lantern Glow" });
  await expect(item).toContainText(SAYS, { timeout: 8000 });
  await expect(page.getByText(SAYS)).toHaveCount(1);
  await item.getByRole("button", { name: "Details" }).click();
  await expect(page.getByTestId("import-outside")).toContainText(SAYS);
  await page.keyboard.press("Escape");
  const row = page.locator("li.k-mod").filter({ has: page.getByText("Lantern Glow", { exact: true }) });
  await expect(row.getByTestId("mod-outside")).toHaveCount(1);
  await expect(row.getByRole("switch")).toBeChecked();
});

test("the catalog's add says it", async ({ page }) => {
  await page.goto("/?outside#/catalog");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.getByRole("list", { name: "Mods" }).getByRole("listitem", { name: "Lantern Glow", exact: true })).toBeVisible({ timeout: 10_000 });
  await nxm(page, `nxm://enshrouded/mods/310/files/1001?key=k&expires=${Math.floor(Date.now() / 1000) + 3600}`);
  await expect(page.locator(".k-toast").filter({ hasText: "Lantern Glow" }).filter({ hasText: SAYS })).toBeVisible({ timeout: 8000 });
});

test("the Deck's Add mods says it", async ({ page }) => {
  await page.goto("/?deck=steamdeck&outside#/deck/add");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.locator('[data-deck-id="file-lantern-glow-1.2.0.zip"]').focus();
  await press(page, "a");
  // stays until closed: the Deck shows such a message as a dialog
  const notice = page.locator('[data-deck-dialog="notice"]');
  await expect(notice).toContainText("Added Lantern Glow", { timeout: 8000 });
  await expect(notice).toContainText(SAYS);
});

test("the Deck's catalog says it", async ({ page }) => {
  await page.goto("/?deck=steamdeck&nexus=premium&outside#/deck/catalog");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.locator('[data-deck-id="cat-310"]').focus();
  await press(page, "a");
  await expect(page.locator('[data-deck-id="mod-add"]')).toBeFocused();
  await press(page, "a");
  const added = page.locator('[data-deck-dialog="catalog-added"]');
  await expect(added.getByTestId("added-outside")).toContainText(SAYS, { timeout: 8000 });
  await expect(added.locator('[data-deck-id="added-undo"]')).toBeVisible();
});

test("the add's details say it, with how to ask for a Kiln version", async ({ page }) => {
  await page.goto("/#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.evaluate(async () => {
    const { detailsAction, leftOutLine, staysIfDetails, summarize } = await import("/src/shell/importResult.tsx");
    const { toast } = await import("/src/ui/Toast.tsx");
    const sum = summarize({ imported: [], existing: [], skipped: [], notes: [], names: {}, outside: ["Wayfarer"] });
    const d = { heading: "Added", summary: sum };
    toast.ok("Added Wayfarer", leftOutLine(sum), { actions: detailsAction(d), ...staysIfDetails(d) });
  });
  const item = page.locator(".k-toast", { hasText: "Added Wayfarer" });
  await expect(item).toContainText("Wayfarer changes the game directly");
  await item.getByRole("button", { name: "Details" }).click();
  const dlg = page.getByRole("dialog", { name: "What was added" });
  await expect(dlg.getByTestId("import-outside")).toContainText("Wayfarer changes the game directly");
  await expect(dlg.getByRole("button", { name: ASK })).toBeVisible();
});

test("Doctor has one line for it, with how to ask for a Kiln version", async ({ page }) => {
  await page.goto("/?outside#/doctor");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.getByText("Wayfarer changes the game outside Kiln")).toBeVisible({ timeout: 10_000 });
  await expect(page.getByRole("button", { name: ASK })).toBeVisible();
});
