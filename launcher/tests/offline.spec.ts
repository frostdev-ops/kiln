// The PC loses its network while the launcher is open (Wi-Fi off, a cable out: the web view says "offline"). Every read
// and every action of the page goes to the launcher's own backend, never to the internet from here, so all of it goes on:
// TanStack Query holds its reads and mutations back while the web view is offline unless it is told otherwise (main.tsx).
import { expect, test, type Page } from "@playwright/test";

const calls = (page: Page, cmd: string) =>
  page.evaluate((c) => (window as unknown as { __kilnMock: { calls: () => string[] } }).__kilnMock.calls().filter((x) => x === c).length, cmd);

test("offline, the mod list is read, a mod switches and Play starts the game", async ({ page }) => {
  // the Library answers only after the network is gone
  await page.addInitScript(() => {
    (window as unknown as { __kilnMockPlans: unknown }).__kilnMockPlans = { library_list: [{ gate: "library", error: { code: "io", message: "busy" } }] };
  });
  await page.goto("/#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  const first = page.locator(".k-hero li.k-mod button.k-mod-switch").first();
  await expect(first).toBeDisabled();
  // the web view's own event (not Playwright's setOffline: the test's page also loads its modules over the network, the
  // launcher's come out of its own program file)
  await page.evaluate(() => window.dispatchEvent(new Event("offline")));
  await page.evaluate(() => (window as unknown as { __kilnMock: { openGate: (n: string) => void } }).__kilnMock.openGate("library"));
  // the first read failed: the next one runs although the PC is offline
  await expect(first).toBeEnabled({ timeout: 10_000 });
  const was = await first.getAttribute("aria-checked");
  await first.click();
  await expect(first).toHaveAttribute("aria-checked", was === "true" ? "false" : "true");
  await expect.poll(() => calls(page, "profile_save")).toBeGreaterThan(0);

  await page.locator(".k-door").click();
  await expect.poll(() => calls(page, "launch_play"), { timeout: 10_000 }).toBe(1);
  await expect(page.locator(".k-head-state")).toHaveText(/^(Starting|Running)/, { timeout: 15_000 });
});
