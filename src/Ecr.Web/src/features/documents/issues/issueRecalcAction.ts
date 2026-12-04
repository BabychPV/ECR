import { useSyncExternalStore } from 'react';

/**
 * ✎ issue-recalc-action: дія «Перерахувати» для пункту Issues «результати застаріли» — ТА САМА, що в рядку дій сторінки
 * (`useSheetActions().recalculate`: право, блокування затвердженого/закритого, підтвердження, задача). Хук дій живе в
 * `DocumentActionBar`, а Issues — у сусідньому `DocumentInspector`, тож рядок дій лише ПУБЛІКУЄ дію сюди, а перелік
 * читає. Другої мутації і другого ендпоінта немає.
 *
 * ⚠ `run` стабільний (читає останній обробник з `latest`), а знімок змінюється лише коли змінилося видиме: інспектор
 * рендериться на кожен рух курсора (C1-02), зайві оновлення йому ні до чого.
 */
export interface IssueRecalcAction {
  readonly loading: boolean;
  readonly running: boolean;
  /** Чому дію зараз не можна виконати (затверджено, закрито); `null` — можна. */
  readonly blockedReason: string | null;
  readonly run: () => void;
}

export interface IssueRecalcSource {
  readonly loading: boolean;
  readonly running: boolean;
  readonly blockedReason: string | null;
  readonly run: () => void;
}

let snapshot: IssueRecalcAction | null = null;
let latest: (() => void) | null = null;
const listeners = new Set<() => void>();

const stableRun = (): void => latest?.();

/** Рядок дій публікує дію аркуша; `null` — ролі її не дано (немає права/гранта) або рядка дій немає. */
export function publishIssueRecalcAction(source: IssueRecalcSource | null): void {
  latest = source === null ? null : source.run;
  const next: IssueRecalcAction | null =
    source === null ? null : { loading: source.loading, running: source.running, blockedReason: source.blockedReason, run: stableRun };
  const same =
    next === snapshot ||
    (next !== null && snapshot !== null && next.loading === snapshot.loading && next.running === snapshot.running && next.blockedReason === snapshot.blockedReason);
  if (same) return;

  snapshot = next;
  for (const listener of listeners) listener();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);

  return () => {
    listeners.delete(listener);
  };
}

/** Дія перерахунку аркуша для Issues; `null` — немає (немає права чи рядок дій не змонтовано). */
export function useIssueRecalcAction(): IssueRecalcAction | null {
  return useSyncExternalStore(subscribe, () => snapshot, () => null);
}
