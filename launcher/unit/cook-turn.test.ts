// A cook asked for while another runs waits in the backend (kiln_manage::cook_turn). The page's part: a Cancel while it
// waits ends the start (the other cook still writes the mods' files), and "Cook again" on a mod whose cook is current
// says so instead of cooking it on one press.
import { afterAll, beforeEach, expect, mock, test } from "bun:test";
import type { Task } from "../src/api/commands";

const invoked: string[] = [];
const installs: Record<string, unknown>[] = [];
let due = false;
// (distribution.test.ts) bun keeps a replaced module for the whole test process: the stand-in answers only while this
// file's tests run, and hands every call to the real mock afterwards
const real = { ...(await import("../src/api/mock")) };
let standIn = true;
afterAll(() => { standIn = false; });
mock.module("../src/api/mock", () => ({
  ...real,
  mockInvoke: async (command: string, args: Record<string, unknown>) => {
    if (!standIn) return real.mockInvoke(command, args);
    invoked.push(command);
    if (command === "cook_plan") return [{ id: "a", name: "A", folder: "f", identity: "i", ...(due ? { reason: "modChanged" } : {}) }];
    if (command === "cook_run") return "t-cook";
    if (command === "boot_snapshot_run") return "t-boot";
    if (command === "runtime_install") { installs.push(args); return "t-install"; }
    if (command === "game_status") return { activeProfile: "p", runtime: { receipt: { side: "client", runtime: { version: "v1" } }, switchBack: { from: "v2", to: "v1" } } };
    if (command === "profile_resolve") return { runtimeParts: ["admin"] };
    return {};
  },
}));
const { cookAgain, cookBeforePlay, bootSnapshotBeforeOnce } = await import("../src/shell/cook");
const { partsFirst, switchBackFirst } = await import("../src/shell/play");
const { isCanceledStart } = await import("../src/shell/sfiWarnings");
const { useTasks } = await import("../src/ui/TaskProgress");
const { useToasts } = await import("../src/ui/Toast");

const ended = (id: string, over: Partial<Task>): Task => ({ id, kind: "cook_run", title: "Cooking mods", state: "done", progress: 1, started: "", finished: "", ...over });
const canceled = (id: string, detail?: unknown) => ended(id, { state: "canceled", error: { code: "canceled", message: "canceled", detail } });
const end = (task: Task) => useTasks.setState({ tasks: { [task.id]: task } });

beforeEach(() => {
  invoked.length = 0;
  installs.length = 0;
  due = false;
  useTasks.setState({ tasks: {}, order: [] });
  useToasts.setState({ items: [] });
});

test("a cancel while the cook waits for another one cancels the start; any other cancel lets it go on", async () => {
  end(canceled("t-cook", { kind: "waiting_for_cook" }));
  expect(isCanceledStart(await cookBeforePlay("g").catch((e: unknown) => e))).toBe(true);
  end(canceled("t-cook"));
  await expect(cookBeforePlay("g")).resolves.toBeNull();
  end(canceled("t-boot", { kind: "waiting_for_cook" }));
  expect(isCanceledStart(await bootSnapshotBeforeOnce("g", "p").catch((e: unknown) => e))).toBe(true);
  expect(useToasts.getState().items).toEqual([]);
});

test("Cook again on a mod whose cook is current says so; Cook anyway cooks it", async () => {
  end(ended("t-cook", { result: { mods: [{ id: "a", name: "A", reason: "asked", ok: true }] } }));
  let read = 0;
  await expect(cookAgain("g", "a", "A", () => void read++)).resolves.toBeNull();
  expect(invoked).toEqual(["cook_plan"]);
  const [notice] = useToasts.getState().items;
  expect(notice.title).toBe("A is already cooked");
  expect(notice.actions?.map((a) => a.label)).toEqual(["Cook anyway"]);
  notice.actions![0].onClick();
  await new Promise((r) => setTimeout(r, 0));
  expect(invoked.filter((c) => c === "cook_run")).toEqual(["cook_run"]);
  expect(read).toBe(1);
});

test("Cook again on a mod that is due cooks it at once", async () => {
  due = true;
  end(ended("t-cook", { result: { mods: [{ id: "a", name: "A", reason: "asked", ok: true }] } }));
  await expect(cookAgain("g", "a", "A")).resolves.toMatchObject({ mods: [{ id: "a", ok: true }] });
  expect(invoked.filter((c) => c === "cook_run")).toEqual(["cook_run"]);
});

// A start that has to add a Kiln part first, or put the launcher's own Kiln back after a test build, waits for a cook
// that runs instead of being refused; a Cancel of that wait ends the start, without a word about a failed install.
test("the install before a start's cook waits for a cook; a cancel of the wait cancels the start quietly", async () => {
  const req = { mode: "profile" as const, profileId: "p" };
  for (const first of [partsFirst, switchBackFirst]) {
    end(canceled("t-install", { kind: "waiting_for_cook" }));
    expect(isCanceledStart(await first("g", req).catch((e: unknown) => e))).toBe(true);
    expect(useToasts.getState().items).toEqual([]);
  }
  expect(installs.map((a) => [a.version, a.options, a.forStart])).toEqual([["v1", { add: ["admin"] }, true], ["v1", {}, true]]);
});

test("the player's own cancel of that install ends the start quietly too; an install that fails says so once", async () => {
  const req = { mode: "profile" as const, profileId: "p" };
  end(canceled("t-install"));
  expect(isCanceledStart(await partsFirst("g", req).catch((e: unknown) => e))).toBe(true);
  expect(useToasts.getState().items).toEqual([]);
  end(ended("t-install", { state: "failed", error: { code: "io", message: "the disk is full" } }));
  expect(isCanceledStart(await partsFirst("g", req).catch((e: unknown) => e))).toBe(true);
  expect(useToasts.getState().items.map((i) => i.title)).toHaveLength(1);
});
