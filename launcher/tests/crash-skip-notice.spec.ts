// The Play page's list of mods Kiln's crash guard skips (shell/CrashSkipNotice.tsx), from the mock's `?crashSkipped`.
import { expect, test } from "@playwright/test";

test("names each skipped mod and Try again takes it off the list", async ({ page }) => {
  await page.emulateMedia({ reducedMotion: "reduce" });
  await page.goto("/?mock=1&crashSkipped#/");
  const list = page.getByTestId("crash-skip-notice");
  await expect(list).toBeVisible();
  await expect(page.locator(".k-banner-title", { hasText: "Kiln is skipping 2 mods" })).toBeVisible();
  const first = list.locator("li", { hasText: "Hollow Halls Progression" });
  await expect(first).toHaveAttribute("title", "hollow-halls-progression · greeneye · client");
  // each row says which of the two it was
  await expect(first).toContainText("The game crashed while it was starting.");
  await expect(list.locator("li", { hasText: "find" })).toContainText("Its start was cut off twice");
  await first.getByRole("button", { name: "Try again" }).click();
  await expect(page.getByText("Hollow Halls Progression starts again the next time the game starts.")).toBeVisible();
  await expect(list.locator("li")).toHaveCount(1);
  await expect(page.locator(".k-banner-title", { hasText: "Kiln is skipping 1 mod" })).toBeVisible();
  await list.getByRole("button", { name: "Try again" }).click();
  await expect(list).toHaveCount(0);
});

test("a mod a world needs is named apart, with the world and no Try again", async ({ page }) => {
  await page.emulateMedia({ reducedMotion: "reduce" });
  await page.goto("/?mock=1&crashSkipped#/");
  const kept = page.getByTestId("crash-kept-notice");
  await expect(kept.locator("li")).toHaveCount(1);
  await expect(kept).toContainText("Without it, a world could lose things: 3ad85aea: Big Forge.");
  await expect(kept.getByRole("button")).toHaveCount(0);
});

test("nothing shows while nothing is skipped", async ({ page }) => {
  await page.goto("/?mock=1#/");
  await expect(page.locator(".k-hero-name")).toBeVisible();
  await expect(page.getByTestId("crash-skip-notice")).toHaveCount(0);
  await expect(page.getByTestId("crash-kept-notice")).toHaveCount(0);
});
