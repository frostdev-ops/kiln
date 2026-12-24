// (0.2.0-dev.33.31) shell/windowIdle.ts: idle after IDLE_MS without input, awake at the next, on one timer.
import { afterEach, beforeEach, expect, test } from "bun:test";
import { followWindowIdle, IDLE_MS } from "../src/shell/windowIdle";

const realSet = globalThis.setTimeout, realClear = globalThis.clearTimeout, realNow = performance.now, realDate = Date.now;
let now = 0, armed: { at: number; fn: () => void; id: number }[] = [], ids = 0, set = 0;

beforeEach(() => {
  now = 0; armed = []; ids = 0; set = 0;
  performance.now = () => now;
  // a clock set back or forward (the time server's word, daylight saving on a dual boot) is no input and no minute
  let wall = 1e12;
  Date.now = () => (wall -= 3_600_000);
  globalThis.setTimeout = ((fn: () => void, ms: number) => { set++; armed.push({ at: now + ms, fn, id: ++ids }); return ids; }) as unknown as typeof setTimeout;
  globalThis.clearTimeout = ((id: number) => { armed = armed.filter((t) => t.id !== id); }) as unknown as typeof clearTimeout;
});
afterEach(() => { performance.now = realNow; Date.now = realDate; globalThis.setTimeout = realSet; globalThis.clearTimeout = realClear; });

/** Runs the timers up to `to`. */
function pass(to: number) {
  for (;;) {
    const due = armed.filter((t) => t.at <= to).sort((a, b) => a.at - b.at)[0];
    if (!due) break;
    armed = armed.filter((t) => t !== due);
    now = due.at;
    due.fn();
  }
  now = to;
}

test("idle after a minute without input, awake at the next one, and a moving pointer sets no timers", () => {
  const target = new EventTarget();
  const seen: [number, boolean][] = [];
  const stop = followWindowIdle((idle) => seen.push([now, idle]), target);
  for (let s = 1; s <= 30; s++) { pass(s * 1000); target.dispatchEvent(new Event("pointermove")); }
  expect(set).toBe(1);
  pass(30_000 + IDLE_MS - 1);
  expect(seen).toEqual([]);
  pass(30_000 + IDLE_MS);
  expect(seen).toEqual([[30_000 + IDLE_MS, true]]);
  pass(600_000);
  expect(armed).toEqual([]);
  target.dispatchEvent(new Event("keydown"));
  expect(seen[1]).toEqual([600_000, false]);
  stop();
  pass(600_000 + IDLE_MS * 2);
  target.dispatchEvent(new Event("keydown"));
  expect(seen).toHaveLength(2);
});
