import { useMemo } from 'react';
import { useQueries } from '@tanstack/react-query';
import type { DocumentTableDto } from '@/api/types';
import { fetchSubmissionTarget, submissionTargetKey, type MonthColumnStatus, type SubmissionTarget } from '@/features/workflow/api';
import { lockedMonthKey, lockedMonthNumberKey } from './lockedMonths';

/**
 * ✎ integ-required-inputs-submit-gap AC-3: місяці, заблоковані робочим процесом (аркуш за період ПОДАНО чи ЗАТВЕРДЖЕНО) —
 * ключі `lockedMonthKey` / `lockedMonthNumberKey`. Джерело — той самий `GET …/submission-target`, що читає рядок дій і сітка
 * (`monthColumns[].sheetStatus`; ключ кешу спільний). `enabled` — лише річна розкладка (місячних колонок інакше немає);
 * відповіді немає (вантажиться, збій, старіший сервер) — нічого не ховаємо.
 */
export function useLockedMonths(documentId: number, periodKey: number, enabled: boolean, tables: readonly DocumentTableDto[]): ReadonlySet<string> {
  const sheets = useMemo(() => {
    const byKey = new Map<string, { sheetDefId: number; copyId: number | null }>();
    for (const table of tables) {
      const copyId = table.sheetCopyId ?? null;
      byKey.set(`${String(table.sheetDefId)}|${String(copyId)}`, { sheetDefId: table.sheetDefId, copyId });
    }

    return [...byKey.values()];
  }, [tables]);

  const targets = useQueries({
    queries: sheets.map(({ sheetDefId, copyId }) => ({
      queryKey: submissionTargetKey(documentId, sheetDefId, periodKey, copyId),
      // ✎ perf-live-doc96: усі аркуші одного такту — ОДИН пакетний запит (`fetchSubmissionTarget`), тож фонова черга (≤ 2
      // запити, login-docopen-speed) тут більше не потрібна: вона розтягувала 20 запитів у ~2,8 с хвоста.
      queryFn: () => fetchSubmissionTarget(documentId, sheetDefId, periodKey, copyId),
      enabled,
      retry: false,
    })),
    combine: dataOfResults,
  });

  return useMemo(() => lockedMonthsOf(targets), [targets]);
}

/** Дані запитів (`useQueries.combine`): модульна функція — стабільне посилання. */
function dataOfResults(results: readonly { readonly data?: SubmissionTarget | undefined }[]): (SubmissionTarget | null)[] {
  return results.map((result) => result.data ?? null);
}

/** Подано чи затверджено — місяць заблоковано робочим процесом (чернетка й відхилене — ні: там попередження повертаються). */
export function isLockedByWorkflow(status: string): boolean {
  return status === 'Submitted' || status === 'Approved';
}

/** Ключі заблокованих місяців за відповідями `submission-target` (відповідь без переліку пропускається). */
export function lockedMonthsOf(targets: readonly (Pick<SubmissionTarget, 'monthColumns'> | null)[]): ReadonlySet<string> {
  const locked = new Set<string>();
  for (const target of targets) {
    const months: readonly MonthColumnStatus[] = Array.isArray(target?.monthColumns) ? target.monthColumns : [];
    for (const month of months) {
      if (!isLockedByWorkflow(month.sheetStatus)) continue;
      locked.add(lockedMonthKey(month.tableDefId, month.periodKey));
      locked.add(lockedMonthNumberKey(month.tableDefId, month.monthNumber));
    }
  }

  return locked;
}
