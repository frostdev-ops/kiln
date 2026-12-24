// The wait for a start (shell/play.ts useLaunchMemo) ends when the backend's watcher says the game has gone
// (kiln://game "stopped", which useBackendEvents hands to noteGameStopped), also when the window never drew that game
// as running: it closed at once, and the status that came with "started" already found it gone. The window said
// "Starting", with Play off, for two more minutes. The "stopped" of a run from before Play can come after the press (the
// watcher copies its saves first): it ends nothing.
import { afterEach, expect, test } from "bun:test";
import { beginGameFireHold, GAME_EXIT_GRACE_MS, gameActive, isGameActive, noteGameRunning, noteGameStopped } from "../src/shell/gameActive";
import { rememberLaunch, useLaunchMemo } from "../src/shell/play";

const GAME = "client-steam";
const waits = (game = GAME) => useLaunchMemo.getState().at[game] !== undefined;
/** What Play does (play.ts launch, ModpackOffer's Launch): the hold at the press, then Steam took the start. */
const press = (game = GAME) => {
  const hold = beginGameFireHold(game);
  return { taken: () => { rememberLaunch(game, "profile"); hold.release(); } };
};
const play = (game = GAME) => press(game).taken();
/** The watcher saw the game's process ("started"). */
const started = (game = GAME) => noteGameRunning(game, true, { flush: true });

afterEach(() => {
  useLaunchMemo.setState({ at: {}, mode: {}, since: {}, process: {} });
  gameActive.reset();
});

test("the backend saw the game come and go before any read said it runs: the wait is over", () => {
  play();
  started();
  // the status read for "started" already finds it gone
  noteGameRunning(GAME, false);
  expect(waits()).toBe(true);
  noteGameStopped(GAME);
  expect(waits()).toBe(false);
  expect(useLaunchMemo.getState().mode[GAME]).toBeUndefined();
});

test("a stop with no word of its run before it ends the wait", () => {
  play();
  noteGameStopped(GAME);
  expect(waits()).toBe(false);
});

test("a game heard of before the start's own answer came (started without Steam) ends the wait too", () => {
  const p = press();
  started();
  p.taken();
  noteGameStopped(GAME);
  expect(waits()).toBe(false);
});

test("another game's stop leaves the wait", () => {
  play();
  started("client-other");
  noteGameStopped("client-other");
  expect(waits()).toBe(true);
});

test("the late stop of a run from before Play leaves the wait; this start's own game ends it", () => {
  // started from Steam, closed, Play pressed: the watcher copies the run's saves before it says "stopped"
  started();
  noteGameRunning(GAME, false);
  play();
  noteGameStopped(GAME);
  expect(waits()).toBe(true);
  started();
  noteGameStopped(GAME);
  expect(waits()).toBe(false);
});

test("the launcher's fire stays off after such a late stop, while Steam starts the game (KR-PQ84)", async () => {
  started();
  play();
  noteGameStopped(GAME);
  await Bun.sleep(GAME_EXIT_GRACE_MS + 100);
  expect(isGameActive()).toBe(true);
}, 10_000);

// (33.31) Play waits for a cook that runs already (kiln_manage::cook_turn), minutes maybe, before Steam is asked
test("the late stop that comes while the start still waits for a cook ends nothing, and this start's own game ends the wait", () => {
  started();
  noteGameRunning(GAME, false);
  const p = press();
  noteGameStopped(GAME);
  expect(isGameActive(), "the start's hold keeps the fire off").toBe(true);
  p.taken();
  expect(waits()).toBe(true);
  started();
  noteGameStopped(GAME);
  expect(waits()).toBe(false);
});

test("a game that came and went from Steam while the start waited for a cook leaves the start's own wait", () => {
  const p = press();
  started();
  noteGameStopped(GAME);
  expect(isGameActive()).toBe(true);
  p.taken();
  expect(waits()).toBe(true);
  noteGameStopped(GAME);
  expect(waits()).toBe(false);
});

test("a run whose stop never came does not make the next start's own stop count as late", () => {
  started();
  useLaunchMemo.setState({ since: { [GAME]: 1 } });
  noteGameRunning(GAME, false);
  // the control read it gone; no "stopped" came
  useLaunchMemo.setState({ at: {}, mode: {}, since: {}, process: {} });
  play();
  started();
  noteGameStopped(GAME);
  expect(waits()).toBe(false);
});

test("a run this start's window has read is left to the control, which ends it when it reads the game gone", () => {
  play();
  started();
  useLaunchMemo.setState({ since: { [GAME]: 1 } });
  noteGameStopped(GAME);
  expect(waits()).toBe(true);
});
