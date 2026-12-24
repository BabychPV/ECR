import { useEffect, useState, type JSX } from 'react';
import { Link, useInRouterContext } from 'react-router-dom';
import { notifications } from '@mantine/notifications';
import { Anchor, Stack, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import type { CalculationResultDto, RegistryDefDto } from '@/api/types';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import './calcResults.css';
import { useCalculationIssues } from '@/features/calculationIssues/useCalculationIssues';
import { UnmatchedRowsBannerSelector } from '@/features/documents/unmatchedRowsModel';
import { resultsHref } from '@/features/calcResults/DocumentResultsLinks';
import { calculationResults, changedRegistriesWithoutNumbers } from './api';
import { RecalculateHintId, calculationResultsKey } from './calculationResultsKey';

/** Memory of the "block collapsed/expanded" choice (global, like `ecr.tableNavigator.hidden`): `1` collapsed, `0` expanded. */
export const ResultsCollapsedKey = 'ecr.calcResults.collapsed';
export const ResultsBodyId = 'ecr-calc-results-body';

function readCollapsed(): boolean | null {
  try {
    const value = window.localStorage.getItem(ResultsCollapsedKey);
    return value === '1' ? true : value === '0' ? false : null;
  } catch {
    return null;
  }
}

function writeCollapsed(collapsed: boolean): void {
  try {
    window.localStorage.setItem(ResultsCollapsedKey, collapsed ? '1' : '0');
  } catch {
    // Storage unavailable — the choice is simply not remembered.
  }
}

/** An outline chevron (no icon library in the chunk). */
function Chevron({ path }: { readonly path: string }): JSX.Element {
  return (
    <svg width={14} height={14} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={1.75} strokeLinecap="round" strokeLinejoin="round" aria-hidden="true" focusable="false">
      <path d={path} />
    </svg>
  );
}

/**
 * Codes of the registries changed after the run (RT-25), without repeats and in order.
 *
 * ⚠ The server puts the same list into every row (freshness is per document, not per number), so
 * without consolidation the banner would repeat each registry as many times as there are numbers in the panel.
 */
export function changedRegistriesOf(list: readonly CalculationResultDto[]): string[] {
  return [...new Set(list.flatMap((result) => result.changedRegistries ?? []))].sort();
}

/**
 * Registry name for the staleness banner: the name in the user's language from the registry catalogue, and the code is
 * only a fallback (the catalogue is still loading, unavailable without the permission, or the registry is not there).
 */
export function registryDisplayName(code: string, registries: readonly RegistryDefDto[] | undefined): string {
  const name = localized(registries?.find((registry) => registry.code === code)?.nameL10n);
  return name === '' ? code : name;
}

/**
 * State of the document's methodology numbers for this period under the sheets: how many there are, whether they are stale, which rows the calculation did not pick up —
 * and the link to the "Calculation results — all months" overview.
 *
 * ⛔ A separate panel, not a column in the grid, and this is `D-69`: a methodology result **does not** go into `doc.CellValue`.
 *
 * ✎ 12.11 (coordinator's live walkthrough): here used to be a list of the month's numbers with a BARE table instance identifier
 * (56724…) in the "Table" column and the numbers of all sheets mixed together. The "all months" overview (`/documents/:id/results`) shows
 * the same numbers with sheet and table names, grouped by table, with this document's month among the twelve — so the duplicate list
 * was removed. What remains is what the overview does not provide here, next to the grid: the counter, the staleness banner with registry names (RT-25),
 * rows without calculation with a link to the banner above the grid.
 *
 * ⚠ The state is by the numbers of the CURRENT run, not the latest by time.
 */
export function CalculationResultsPanel({
  documentId,
  periodKey,
}: {
  readonly documentId: number;
  readonly periodKey: number;
}): JSX.Element {
  // ✎ ui-sheet-bottom (human decision 28.10): the block is ALWAYS collapsed by default, even when there are numbers;
  // the person's explicit choice is remembered.
  const [choice, setChoice] = useState<boolean | null>(readCollapsed);
  const collapsed = choice ?? true;
  // The counter in the heading — only after the first expansion (coordinator's decision): in the collapsed state the heading
  // has no number (even if the data is already in the cache, e.g. after a recalculation or an import).
  const [opened, setOpened] = useState(!collapsed);

  // ⛔ F-02 (fourth UX round): the key is UNDER the prefix `['document', id, period]`. It is exactly what a completed
  // recalculation (`SheetActions`) and every workflow change invalidate.
  //
  // ✎ ui-sheet-bottom: the query is LAZY — only after expansion. On Land there are up to 174 thousand results per (document,
  // period), and loading them when opening the document just for a counter is not acceptable; no prefetch.
  const results = useQuery({
    queryKey: calculationResultsKey(documentId, periodKey),
    queryFn: () => calculationResults(documentId, periodKey),
    enabled: !collapsed,
  });
  const count = results.data?.length;

  // A month calculated only by template formulas has no numbers to carry the codes: they are asked for separately, and only then.
  const ofFormulas = useQuery({
    queryKey: [...calculationResultsKey(documentId, periodKey), 'changed-registries'],
    queryFn: () => changedRegistriesWithoutNumbers(documentId, periodKey),
    enabled: !collapsed && count === 0,
    retry: false,
  });
  const changedCodes = count === 0 ? (ofFormulas.data ?? []) : changedRegistriesOf(results.data ?? []);

  // The truth about staleness is on the server: as soon as fresh numbers arrive, the import toast hint
  // ("Recalculate") loses its meaning and is dismissed, rather than hanging until reload.
  const fresh =
    results.data !== undefined &&
    !results.data.some((r) => r.isStale) &&
    changedCodes.length === 0 &&
    (count !== 0 || ofFormulas.isSuccess);
  useEffect(() => {
    if (fresh) notifications.hide(RecalculateHintId);
  }, [fresh]);

  // ⚠ The registry catalogue — only when the banner has someone to name, and under the shared list key
  // (the grid and the document header already read it), so as not to multiply requests. A refusal (no
  // `Registry.View`) is not a panel error: the banner will show the code.
  const registries = useQuery({
    queryKey: queryKeys.registries.list(),
    queryFn: () => apiFetch<RegistryDefDto[]>('/api/v1/registries'),
    enabled: changedCodes.length > 0,
    retry: false,
  });

  // ✎ 10.11 (doc 95, "Calculation results · none" with no reason): rows that the calculation did not pick up (no rule or
  // rejected by the category rule) — the same request and key as the banner above the grid (`useUnmatchedRows`), so
  // there is no second call. A row is counted once, no matter how many methodologies rejected it.
  const issues = useCalculationIssues(documentId, periodKey, null);
  const notCalculated = new Set(
    (issues.data?.items ?? [])
      .filter((issue) => (issue.sheetCopyId ?? null) === null)
      .map((issue) => `${issue.tableCode}\u001f${issue.rowKey}`),
  ).size;

  // The year overview with this document's month (`?month=`). ⚠ Outside the router (isolated panel tests) — a plain link.
  const href = resultsHref(documentId, periodKey, true);
  const inRouter = useInRouterContext();
  const linkTitle = t('calcResults.allMonthsHint', { year: Math.floor(periodKey / 100) });

  /*
    ⛔ F-05 / RT-25: the inputs or a registry read by the methodology changed after the run — the numbers no longer
    match the data. Without the registry name a person would look for a change in the document that is not there.
    ✎ DOCUX L4 (BUG-14): "results are stale" is said by ONE place — the calculation state chip in the status row. Here — only
    what the chip does not know: which registry changed (a quiet row, not a second yellow banner).
  */
  const staleNote = (results.data?.some((result) => result.isStale) === true || changedCodes.length > 0) && (
    <Stack gap="xs" data-results-stale="">
      {changedCodes.map((code) => (
        <Text key={code} size="sm" c="dimmed" data-results-stale-registry={code}>
          {`ⓘ ${t('calculation.staleRegistry', { name: registryDisplayName(code, registries.data) })}`}
        </Text>
      ))}
    </Stack>
  );

  return (
    <Stack gap="xs">
      <button
        type="button"
        className="ecr-results-toggle"
        aria-expanded={!collapsed}
        aria-controls={ResultsBodyId}
        data-testid="calc-results-toggle"
        onClick={() => {
          writeCollapsed(!collapsed);
          setChoice(!collapsed);
          if (collapsed) setOpened(true);
        }}
      >
        <Chevron path={collapsed ? 'M9 6l6 6-6 6' : 'M6 9l6 6 6-6'} />
        <Text component="span" fw={600}>
          {t('documents.calculationResults')}
        </Text>
        {opened && count !== undefined && (
          <Text component="span" size="sm" c="dimmed" data-testid="calc-results-count">
            {`· ${count === 0 ? t('documents.calculationResultsNone') : String(count)}`}
          </Text>
        )}
        {notCalculated > 0 && (
          <Text component="span" size="sm" c="dimmed" data-testid="calc-results-not-calculated-count">
            {`· ${t('documents.calculationResultsNotCalculated', { count: String(notCalculated) })}`}
          </Text>
        )}
      </button>

      {!collapsed && notCalculated > 0 && (
        <Text size="sm" data-testid="calc-results-not-calculated">
          {t('documents.calculationResultsNotCalculatedHint', { count: String(notCalculated) })}{' '}
          <Anchor
            component="button"
            type="button"
            size="sm"
            data-testid="calc-results-not-calculated-link"
            onClick={() => {
              // The "rows not included in the calculation" banner above the grid: there each row is a jump to the cell that needs filling in.
              const banner = document.querySelector<HTMLElement>(UnmatchedRowsBannerSelector);
              banner?.scrollIntoView({ block: 'nearest' });
              banner?.querySelector<HTMLButtonElement>('[aria-controls]')?.focus();
            }}
          >
            {t('documents.calculationResultsNotCalculatedShow')}
          </Anchor>
        </Text>
      )}

      <div id={ResultsBodyId} hidden={collapsed} aria-busy={!collapsed && results.isPending ? true : undefined}>
      {!collapsed && count === 0 && staleNote}
      {!collapsed && (
      <AsyncBoundary<CalculationResultDto[]>
        isPending={results.isPending}
        error={results.error}
        data={results.data}
        isEmpty={(list) => list.length === 0}
        emptyTitle={t('documents.noCalculationResults')}
        emptyHint={t('documents.noCalculationResultsHint')}
        skeleton="table"
        onRetry={() => void results.refetch()}
      >
        {() => (
          <Stack gap="xs">
            {staleNote}

            <Text size="sm">
              {inRouter ? (
                <Anchor component={Link} to={href} size="sm" title={linkTitle} data-testid="calc-results-open-year">
                  {t('calcResults.allMonths')}
                </Anchor>
              ) : (
                <Anchor href={href} size="sm" title={linkTitle} data-testid="calc-results-open-year">
                  {t('calcResults.allMonths')}
                </Anchor>
              )}
            </Text>
          </Stack>
        )}
      </AsyncBoundary>
      )}
      </div>
    </Stack>
  );
}
