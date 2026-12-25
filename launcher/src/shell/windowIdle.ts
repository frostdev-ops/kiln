// (0.2.0-dev.33.31) The window sat untouched for a while: decorative motion stops where it is until the next input
// (AppShell marks the root with data-window-idle; theme/newLook-motion.css pauses the endless loops, shell/Stage.tsx parks
// the fire). An endless loop is a frame drawn many times a second, for as long as the launcher is open and in front.

/** How long without a move, a click, a key or the wheel. */
export const IDLE_MS = 60_000;

const INPUT = ["pointermove", "pointerdown", "keydown", "wheel", "focus"] as const;

/** Calls `change(true)` once nothing was touched for IDLE_MS, and `change(false)` at the next input. One timer, set again
 *  only when it fires: a moving pointer costs a timestamp. */
export function followWindowIdle(change: (idle: boolean) => void, target: EventTarget = window): () => void {
  // (not the wall clock: one that is set back would put the pause off by as much)
  let last = performance.now();
  let idle = false;
  let timer: ReturnType<typeof setTimeout>;
  const check = () => {
    const left = last + IDLE_MS - performance.now();
    if (left > 0) { timer = setTimeout(check, left); return; }
    idle = true;
    change(true);
  };
  const input = () => {
    last = performance.now();
    if (!idle) return;
    idle = false;
    change(false);
    timer = setTimeout(check, IDLE_MS);
  };
  timer = setTimeout(check, IDLE_MS);
  for (const name of INPUT) target.addEventListener(name, input, { capture: true, passive: true });
  return () => {
    clearTimeout(timer);
    for (const name of INPUT) target.removeEventListener(name, input, { capture: true });
  };
}
