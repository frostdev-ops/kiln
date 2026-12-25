// The mods Kiln's crash guard leaves out (`launch_crash_skips`, kiln_manage::crash_skips): the game crashed in their start,
// or their start was cut off twice; each row says which. Unlike ModStartNotice this is not about one start: it stays until
// the player presses Try again or the mod's files change. Below it the mods that would be skipped but are started all the
// same, because a world could lose things of them. On the Play page for a game and on a server's Overview.
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import * as api from "../api/commands";
import type { CrashSkip, LogTarget } from "../api/commands";
import { useT } from "../i18n";
import { Banner, Button, toast } from "../ui";

export const crashSkipsKey = (target: LogTarget) => ["launch_crash_skips", target] as const;

export function CrashSkipNotice({ target }: { target: LogTarget }) {
  const t = useT();
  const qc = useQueryClient();
  // a game's events refetch this (api/hooks.ts); a server has none for it, so it is read again every 10 s
  const skips = useQuery({ queryKey: crashSkipsKey(target), queryFn: () => api.launchCrashSkips(target), retry: false,
    refetchInterval: "server" in target ? 10_000 : false });
  const again = useMutation({
    mutationFn: (s: CrashSkip) => api.launchTryAgain(target, s.side, s.kind, s.id),
    onSuccess: (was, s) => { toast.info(was ? t("crashSkip.nextStart", { mod: s.name }) : t("crashSkip.gone", { mod: s.name })); },
    onError: (e) => { toast.error(e); },
    onSettled: () => qc.invalidateQueries({ queryKey: crashSkipsKey(target) }),
  });
  const rows = (skips.data ?? []).filter((s) => !s.keptBy);
  const kept = (skips.data ?? []).filter((s) => s.keptBy);
  const why = (s: CrashSkip) => (s.why === "cut-off" ? t("crashSkip.cutOff") : t("crashSkip.crashed"));
  return (
    <>
      {rows.length > 0 && (
        <Banner tone="warn" title={t("crashSkip.title", { count: rows.length })}>
          <span>{t("crashSkip.why")}</span>
          <ul className="k-modstart" aria-label={t("crashSkip.label")} data-testid="crash-skip-notice">
            {rows.map((s) => (
              <li key={`${s.side}:${s.kind}:${s.id}`} title={`${s.id} · ${s.kind} · ${s.side}`}>
                <span className="k-modstart-name">{s.name}</span>
                <span className="k-modstart-why">{why(s)}</span>
                <Button size="s" disabled={again.isPending} onClick={() => again.mutate(s)}>{t("crashSkip.tryAgain")}</Button>
              </li>
            ))}
          </ul>
        </Banner>
      )}
      {kept.length > 0 && (
        <Banner tone="warn" title={t("crashSkip.keptTitle", { count: kept.length })}>
          <ul className="k-modstart" aria-label={t("crashSkip.keptTitle", { count: kept.length })} data-testid="crash-kept-notice">
            {kept.map((s) => (
              <li key={`${s.side}:${s.kind}:${s.id}`} title={`${s.id} · ${s.kind} · ${s.side}`}>
                <span className="k-modstart-name">{s.name}</span>
                <span className="k-modstart-why">{why(s)} {t("crashSkip.kept", { world: s.keptBy ?? "" })}</span>
              </li>
            ))}
          </ul>
        </Banner>
      )}
    </>
  );
}
