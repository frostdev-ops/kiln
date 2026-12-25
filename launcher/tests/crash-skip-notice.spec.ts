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
  await first.getByRole("button", { name: "Try again" }).click();
  await expect(page.getByText("Hollow Halls Progression starts again the next time the game starts.")).toBeVisible();
  await expect(list.locator("li")).toHaveCount(1);
  await expect(page.locator(".k-banner-title", { hasText: "Kiln is skipping 1 mod" })).toBeVisible();
  await list.getByRole("button", { name: "Try again" }).click();
  await expect(list).toHaveCount(0);
});

test("nothing shows while nothing is skipped", async ({ page }) => {
  await page.goto("/?mock=1#/");
  await expect(page.locator(".k-hero-name")).toBeVisible();
  await expect(page.getByTestId("crash-skip-notice")).toHaveCount(0);
});
